#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using YTray.Models;
using YTray.Native;

namespace YTray.Core
{
    public partial class InstanceStore
    {
        public bool Launch(LaunchMode mode, LaunchSettings? customSettings = null, List<Guid>? customPluginIDs = null,
            BrowserInstance? restoring = null, bool? launchUsesProxy = null, string? identityName = null, List<string>? tags = null)
            => LaunchCore(mode, customSettings, customPluginIDs, restoring, launchUsesProxy, browserUse: false, identityName: identityName, tags: tags);

        private bool LaunchCore(LaunchMode mode, LaunchSettings? customSettings, List<Guid>? customPluginIDs,
            BrowserInstance? restoring, bool? launchUsesProxy, bool browserUse, string? identityName = null, List<string>? tags = null)
        {
            if (IsLaunching) return false;
            LaunchWasCancelled = false;
            var token = Guid.NewGuid();
            LaunchToken = token;
            LaunchingMode = mode;
            LaunchingUsesProxy = launchUsesProxy;
            RestoringInstanceID = restoring?.Id;
            LaunchMessage = "正在准备浏览器…";
            LaunchPhase = BrowserLaunchPhase.Preparing;
            ErrorMessage = null;
            OnPropertyChanged(nameof(LaunchPhase));

            // A launch owns an isolated settings value. Never let BrowserLauncher or restore
            // mutations alias the live application settings or a historical snapshot.
            var configuration = (customSettings ?? Settings).Clone();
            if (mode == LaunchMode.Isolated)
                configuration = new LaunchSettings(configuration.DefaultRuntimeID ?? Settings.DefaultRuntimeID)
                {
                    ColorizeBrowserInstances = configuration.ColorizeBrowserInstances,
                    ProfileRootPath = configuration.ProfileRootPath,
                    EngineTarget = configuration.EngineTarget?.Clone(),
                };
            if (restoring != null)
            {
                configuration.DefaultRuntimeID = restoring.RuntimeID;
                configuration.HomeURL = restoring.StartURL;
                configuration.DockBadge = restoring.DockBadge ?? "";
            }

            if (configuration.Environment != null)
            {
                try
                {
                    if (restoring == null && configuration.Environment.RandomizeOnLaunch)
                        configuration.Environment = BrowserEnvironmentSettings.Randomized(configuration.Environment);
                    BrowserEnvironmentSettings.Validate(configuration.Environment);
                    if (restoring == null) ApplyEnvironment(configuration);
                }
                catch (Exception error)
                {
                    FinishLaunchFailure(error, token);
                    return false;
                }
                LaunchingUsesProxy = !string.IsNullOrWhiteSpace(configuration.ProxyServer);
            }
            var runtimeID = configuration.DefaultRuntimeID ?? Runtimes.FirstOrDefault()?.Id;
            if (runtimeID == null || !Runtimes.Any(r => r.Id == runtimeID))
            {
                FinishLaunchFailure(new YTrayException(YTrayError.NoRuntime, ""), token);
                return false;
            }
            var runtime = Runtimes.First(r => r.Id == runtimeID);
            var selectedIDs = customPluginIDs ?? configuration.DefaultPluginIDs;
            var selectedPlugins = Plugins.Where(p => selectedIDs.Contains(p.Id) && p.Enabled).ToList();
            DiagnosticLog.Info("instance.launch",
                $"requested runtime={runtime.DisplayTitle}; version={runtime.VersionLabel}; mode={mode}; " +
                $"proxy={!string.IsNullOrWhiteSpace(configuration.ProxyServer)}; plugins={selectedPlugins.Count}; restoring={restoring != null}");

            try
            {
                var target = browserUse ? new BrowserEngineTarget { Mode = "none" }
                    : configuration.EngineTarget ?? (restoring == null ? DefaultBrowserEngine : null);
                var engines = target?.Mode == "engine"
                    ? BrowserEngineDiscovery.FindForTargetsAsync(new[] { target }).GetAwaiter().GetResult()
                    : Array.Empty<BrowserEngineTarget>();
                configuration.EngineTarget = BrowserEngineDiscovery.ResolveForLaunch(target, engines);
                var requestedBadge = (restoring?.DockBadge ?? configuration.DockBadge ?? "").Trim();
                var badge = string.IsNullOrEmpty(requestedBadge) ? NextAvailableDockBadge() : DockBadgeLabel.Normalize(requestedBadge);
                if (badge == null)
                    throw new YTrayException(YTrayError.LaunchFailed, "所有身份角标均已分配，请先移除不再使用的身份记录。");
                if (Instances.Any(i => i.DockBadge == badge && (restoring == null || i.Status == InstanceStatus.Running)))
                    throw new YTrayException(YTrayError.LaunchFailed, $"角标 {badge} 已被其他身份使用");

                var result = BrowserLauncher.Launch(runtime, mode, configuration, selectedPlugins,
                    ApplicationDirectory, Instances.Count + 1, badge, restoring,
                    configuredPlugins: Plugins.ToList(), profileRoot: ResolveProfileRoot(configuration),
                    browserUseEnrollment: IssueBrowserUseEnrollment, startInBackground: browserUse);
                if (_launches.TryGetValue(result.Instance.Id, out var previousLaunch))
                {
                    _launches.Remove(result.Instance.Id);
                    previousLaunch.Dispose();
                }
                _launches[result.Instance.Id] = result;
                ReleaseTaskbarController(result.Instance.Id);
                var taskbarController = result.TakeTaskbarController();
                if (taskbarController != null)
                    _taskbarControllers[result.Instance.Id] = taskbarController;
                result.Process.EnableRaisingEvents = true;
                result.Process.Exited += (s, e) =>
                {
                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher == null || dispatcher.HasShutdownStarted) return;
                    dispatcher.BeginInvoke(new Action(() =>
                        CrashGuard.Observe(RecoverTransferredProcessAsync(result), "browser-process-transfer")),
                        DispatcherPriority.Background);
                };

                if (restoring != null)
                {
                    var old = Instances.FirstOrDefault(i => i.Id == restoring.Id);
                    if (old != null) Instances.Remove(old);
                }
                if (restoring == null && !string.IsNullOrWhiteSpace(identityName))
                    result.Instance.Name = identityName!.Trim();
                result.Instance.Tags = restoring?.Tags?.ToList() ?? tags ?? new List<string>();
                Instances.Insert(0, result.Instance);
                if (!browserUse) RememberYakitLaunch(result.Instance.Id);
                Save(nameof(Instances));
                LaunchingInstanceID = result.Instance.Id;
                LaunchMessage = $"正在启动 {runtime.DisplayTitle}…";
                LaunchPhase = BrowserLaunchPhase.Waiting;
                OnPropertyChanged(nameof(LaunchPhase));
                DiagnosticLog.Info("instance.launch",
                    $"process created; instance={result.Instance.Id}; pid={result.Instance.ProcessID}; debugPort={result.Instance.DebugPort}");

                CrashGuard.Observe(WaitForBrowserAsync(result, token, runtime, configuration, selectedPlugins, restoring, browserUse), "wait-for-browser");
                return true;
            }
            catch (Exception ex)
            {
                FinishLaunchFailure(ex, token);
                return false;
            }
        }

        internal BrowserInstance LaunchForBrowserUse(Guid? runtimeId, Uri url, bool useProxy, Guid? environmentId = null)
        {
            if (IsLaunching)
                throw new BrowserUse.BrowserUseException("instance_busy", "YTray is already starting a browser instance.");
            var environment = environmentId == null ? null : BrowserEnvironments.FirstOrDefault(item => item.Id == environmentId)
                ?? throw new BrowserUse.BrowserUseException("environment_not_found", "Choose an environment from browser_list_environments.");
            if (runtimeId.HasValue && environment?.RuntimeId is Guid configuredRuntime && configuredRuntime != runtimeId.Value)
                throw new BrowserUse.BrowserUseException("environment_runtime_conflict", "The selected environment uses another browser runtime.");
            runtimeId = runtimeId ?? environment?.RuntimeId ?? DefaultRuntime?.Id;
            if (!Runtimes.Any(runtime => runtime.Id == runtimeId))
                throw new BrowserUse.BrowserUseException("runtime_not_found", "Choose a runtime from browser_list_runtimes.");
            var plugin = ManagedExtension;
            if (plugin?.Enabled != true
                || "chrome-extension://" + ExtensionInstaller.ChromiumExtensionId(plugin) + "/" != BrowserUse.BrowserUseNativeHost.AllowedOrigin)
                throw new BrowserUse.BrowserUseException("extension_unavailable", "Enable the bundled YTray browser extension before starting a Browser Use instance.");

            var configuration = QuickLaunchConfiguration(useProxy && (environment == null || environment.Network == BrowserEnvironmentNetwork.LaunchChoice));
            if (configuration == null)
                throw new BrowserUse.BrowserUseException("invalid_proxy", ErrorMessage ?? "The configured proxy is invalid.");
            configuration.Environment = environment?.Clone();
            configuration.DefaultRuntimeID = runtimeId;
            configuration.HomeURL = "chrome://newtab/";
            configuration.DockBadge = "";
            configuration.AdditionalFlags = BrowserLauncher.BrowserUseFlags(configuration.AdditionalFlags);
            if (!configuration.DefaultPluginIDs.Contains(plugin.Id)) configuration.DefaultPluginIDs.Add(plugin.Id);
            if (!LaunchCore(LaunchMode.Quick, configuration, null, null, useProxy, browserUse: true)
                || LaunchingInstanceID is not Guid instanceId)
                throw new BrowserUse.BrowserUseException("launch_failed", ErrorMessage ?? "YTray could not start the browser instance.");
            var instance = Instances.First(item => item.Id == instanceId);
            // History should record the requested start page, even though the profile first opens
            // the extension bootstrap and receives the real URL on its authenticated connection.
            instance.StartURL = url.AbsoluteUri;
            if (instance.SettingsSnapshot != null) instance.SettingsSnapshot.HomeURL = instance.StartURL;
            Save(nameof(Instances));
            return instance;
        }

        public bool LaunchConfigured(bool usePresetProxy, ProxyPreset? proxy = null, BrowserEnvironment? environment = null, BrowserEngineTarget? engineTarget = null)
        {
            LaunchWasCancelled = false;
            var cfg = QuickLaunchConfiguration(usePresetProxy && (environment == null || environment.Network == BrowserEnvironmentNetwork.LaunchChoice), proxy);
            if (cfg == null) return false;
            cfg.Environment = environment?.Clone();
            cfg.EngineTarget = engineTarget?.Clone();
            return Launch(LaunchMode.Quick, cfg, launchUsesProxy: usePresetProxy);
        }

        public LaunchSettings? QuickLaunchConfiguration(bool usePresetProxy, ProxyPreset? proxy = null)
        {
            var cfg = new LaunchSettings
            {
                DefaultRuntimeID = Settings.DefaultRuntimeID,
                HomeURL = Settings.HomeURL,
                DebugPort = Settings.DebugPort,
                RestrictWebRTC = Settings.RestrictWebRTC,
                DisableNotifications = Settings.DisableNotifications,
                IgnoreCertificateErrors = Settings.IgnoreCertificateErrors,
                UseTestType = Settings.UseTestType,
                ColorizeBrowserInstances = Settings.ColorizeBrowserInstances,
                AdditionalFlags = Settings.AdditionalFlags,
                ProfileRootPath = Settings.ProfileRootPath,
                DefaultPluginIDs = Settings.DefaultPluginIDs.ToList(),
                DockBadge = Settings.DockBadge,
            };
            if (usePresetProxy)
            {
                try { ApplyProxy(cfg, proxy ?? Settings.DefaultProxy); }
                catch (Exception error) { Report(error); return null; }
            }
            else ApplyProxy(cfg, null);
            return cfg;
        }

        internal bool IsBrowserEnvironmentConnected(BrowserInstance instance) =>
            instance.SettingsSnapshot?.Environment?.RequiresPageEmulation != true
            || (_launches.TryGetValue(instance.Id, out var launch) && launch.EnvironmentConnected);

        public async Task<JObject> ReadBrowserEnvironmentAsync(BrowserInstance instance)
        {
            if (!RunningInstances.Any(candidate => ReferenceEquals(candidate, instance)) || instance.IsStopping
                || !IsExpectedInstanceProcess(instance) || TcpListenerProcess.FindOwnerProcessId(instance.DebugPort) != instance.ProcessID)
                throw new InvalidOperationException("浏览器实例已关闭或连接已变化。");
            var values = await ScreenshotService.ReadEnvironmentAsync(instance.DebugPort);
            if (instance.IsStopping || !RunningInstances.Any(candidate => ReferenceEquals(candidate, instance)))
                throw new InvalidOperationException("读回期间浏览器实例已关闭。");
            values["proxy"] = string.IsNullOrEmpty(instance.SettingsSnapshot?.ProxyServer) ? "直连" : instance.SettingsSnapshot!.ProxyServer;
            values["environment_connected"] = IsBrowserEnvironmentConnected(instance);
            return values;
        }

        public void SaveBrowserEnvironment(BrowserEnvironment environment)
        {
            var value = environment.Clone();
            value.Name = value.Name.Trim();
            BrowserEnvironmentSettings.Validate(value);
            if (value.RuntimeId.HasValue && !Runtimes.Any(runtime => runtime.Id == value.RuntimeId))
                throw new InvalidOperationException("请选择已安装的浏览器。");
            if (value.Network == BrowserEnvironmentNetwork.SavedProxy && !Settings.RecentProxyPresets.Any(proxy => proxy.Id == value.ProxyPresetId))
                throw new InvalidOperationException("请选择已保存的代理。");
            var existing = BrowserEnvironments.FirstOrDefault(item => item.Id == value.Id);
            if (existing != null) BrowserEnvironments[BrowserEnvironments.IndexOf(existing)] = value;
            else BrowserEnvironments.Add(value);
            Save(nameof(BrowserEnvironments));
        }

        public void RemoveBrowserEnvironment(Guid id)
        {
            var saved = BrowserEnvironments.FirstOrDefault(item => item.Id == id);
            if (saved == null) return;
            BrowserEnvironments.Remove(saved);
            Save(nameof(BrowserEnvironments));
        }

        internal string? EnvironmentNetworkDescription(BrowserEnvironment? environment)
        {
            if (environment?.Network == BrowserEnvironmentNetwork.Direct) return "直连";
            if (environment?.Network != BrowserEnvironmentNetwork.SavedProxy) return null;
            var proxy = Settings.RecentProxyPresets.FirstOrDefault(item => item.Id == environment.ProxyPresetId);
            return proxy == null ? "保存的代理已不存在"
                : string.IsNullOrWhiteSpace(proxy.Remark) ? proxy.Server : proxy.Remark + " · " + proxy.Server;
        }

        internal static void ApplyProxy(LaunchSettings launch, ProxyPreset? proxy)
        {
            launch.ProxyPresetId = proxy?.Id;
            launch.ProxyServer = proxy == null ? "" : HTTPProxyAddress.Normalize(proxy.Server);
            launch.ProxyUsername = proxy?.Username ?? "";
            launch.ProxyPassword = proxy?.Password ?? "";
        }

        private void ApplyEnvironment(LaunchSettings launch)
        {
            var environment = launch.Environment!;
            if (environment.RuntimeId.HasValue) launch.DefaultRuntimeID = environment.RuntimeId;
            if (environment.Network == BrowserEnvironmentNetwork.Direct) ApplyProxy(launch, null);
            if (environment.Network == BrowserEnvironmentNetwork.SavedProxy)
            {
                var proxy = Settings.RecentProxyPresets.FirstOrDefault(item => item.Id == environment.ProxyPresetId)
                    ?? throw new InvalidOperationException("模板的代理已不存在，请重新选择代理。");
                ApplyProxy(launch, proxy);
            }
        }

        public void RestoreHistory(BrowserInstance instance, BrowserEngineTarget? engineTarget = null)
        {
            if (instance == null) return;
            if (instance.Status == InstanceStatus.Running) return;
            var cfg = instance.SettingsSnapshot?.Clone() ?? new LaunchSettings(instance.RuntimeID)
            {
                HomeURL = instance.StartURL,
                DockBadge = instance.DockBadge ?? "",
            };
            if (instance.NextProxyId is Guid next)
            {
                var proxy = next == Guid.Empty ? null : Settings.RecentProxyPresets.FirstOrDefault(x => x.Id == next);
                if (next != Guid.Empty && proxy == null)
                {
                    Report(new YTrayException(YTrayError.InvalidProxy, "所选代理已移除，请重新选择网络"));
                    return;
                }
                try { ApplyProxy(cfg, proxy); }
                catch (Exception error) { Report(error); return; }
            }
            else
            {
                try { cfg.ProxyPassword = ProxyPasswordFor(cfg); }
                catch (YTrayException error) { Report(error); return; }
            }
            cfg.DefaultRuntimeID = instance.RuntimeID;
            cfg.HomeURL = instance.StartURL;
            cfg.DockBadge = instance.DockBadge ?? "";
            if (engineTarget != null) cfg.EngineTarget = engineTarget.Clone();
            if (instance.NextFlags != null) cfg.AdditionalFlags = instance.NextFlags;
            var restoredPluginIDs = instance.NextPluginIDs ?? instance.PluginIDs ?? cfg.DefaultPluginIDs;
            Launch(instance.Mode, cfg, restoredPluginIDs, instance,
                launchUsesProxy: !string.IsNullOrEmpty(cfg.ProxyServer?.Trim()));
        }

        internal bool IsCurrentLaunch(BrowserLauncher.LaunchResult launch, Guid token) => !_disposed
            && LaunchToken == token && !launch.Instance.IsStopping && launch.Instance.Status == InstanceStatus.Running
            && _launches.TryGetValue(launch.Instance.Id, out var current) && ReferenceEquals(current, launch);

        private async Task WaitForBrowserAsync(BrowserLauncher.LaunchResult launch, Guid token,
            BrowserRuntime runtime, LaunchSettings configuration, List<BrowserPlugin> plugins, BrowserInstance? restoring, bool browserUse)
        {
            var instance = launch.Instance;
            var ready = await ScreenshotService.WaitUntilReadyAsync(instance.DebugPort);
            if (!IsCurrentLaunch(launch, token)) return;
            if (!ready)
            {
                var stillRunning = instance.ProcessID > 0 && IsExpectedInstanceProcess(instance);
                var detail = stillRunning
                    ? "浏览器进程已经创建，但调试端口未在 15 秒内就绪"
                    : runtime?.Source == RuntimeSource.Managed
                        ? $"Chrome for Testing {runtime.VersionLabel} 启动后异常退出；安装文件可能不完整，请在“浏览器”页重新安装此版本"
                        : "浏览器进程在完成启动前退出";
                FinishLaunchFailure(new YTrayException(YTrayError.LaunchFailed, detail), token);
                return;
            }

            if (configuration.Environment?.RequiresPageEmulation == true)
            {
                try
                {
                    var owner = TcpListenerProcess.FindOwnerProcessId(instance.DebugPort);
                    if (!IsExpectedInstanceProcess(instance) || (owner != instance.ProcessID && !TryAdoptDebugPortProcess(instance)))
                        throw new YTrayException(YTrayError.LaunchFailed, "浏览器调试端口与启动实例不匹配");
                    if (!browserUse) await launch.InitializeEnvironmentAsync();
                }
                catch (Exception error)
                {
                    if (IsCurrentLaunch(launch, token))
                    {
                        // The browser still has only its startup blank tab at this point.
                        var failure = new YTrayException(YTrayError.LaunchFailed, "无法应用浏览器环境：" + error.Message);
                        await DiscardIncompleteLaunchAsync(launch, configuration, restoring);
                        FinishLaunchFailure(failure, token);
                    }
                    return;
                }
                if (!IsCurrentLaunch(launch, token)) return;
            }

            if (launch.ExtensionPaths.Count > 0)
            {
                LaunchMessage = "正在验证并加载插件…";
                OnPropertyChanged(nameof(LaunchPhase));
                try
                {
                    try { await launch.InitializeExtensionsAsync(); }
                    catch (ExtensionLoadingException disabled) when ((disabled.Disabled || disabled.RequiresReload) && !browserUse && restoring != null
                        && runtime.Kind == BrowserKind.ChromeForTesting && ConfirmExtensionEnabled != null)
                    {
                        // Keep the original profile open while the user handles a disabled
                        // extension. Never enable it on their behalf or retry in a loop.
                        if (!IsCurrentLaunch(launch, token)) return;
                        try
                        {
                            await CreateBrowserStartupTabAsync(launch, token, "chrome://extensions/", background: false);
                            if (!IsCurrentLaunch(launch, token)) return;
                            IsConfirmingLaunch = true;
                            if (!ConfirmExtensionEnabled(disabled.Message)) throw;
                        }
                        catch (ExtensionLoadingException) { throw; }
                        catch (Exception failure) { throw new ExtensionLoadingException("无法打开扩展管理页", failure); }
                        finally { IsConfirmingLaunch = false; }
                        if (!IsCurrentLaunch(launch, token)) return;
                        await launch.InitializeExtensionsAsync();
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (ExtensionLoadingException ex)
                {
                    await RecoverExtensionLaunchAsync(launch, token, runtime, configuration, plugins, restoring, ex, browserUse);
                    return;
                }
                if (!IsCurrentLaunch(launch, token)) return;
            }

            if (browserUse && launch.DeferredStartupURL is string bootstrap)
            {
                try
                {
                    Task OpenBootstrap() => CreateBrowserStartupTabAsync(launch, token, bootstrap, background: true);
                    if (configuration.Environment?.RequiresPageEmulation == true)
                        await launch.InitializeEnvironmentAsync(OpenBootstrap);
                    else
                        await OpenBootstrap();
                }
                catch (Exception error)
                {
                    if (IsCurrentLaunch(launch, token))
                    {
                        await DiscardIncompleteLaunchAsync(launch, configuration, restoring);
                        FinishLaunchFailure(error, token);
                    }
                    return;
                }
                if (!IsCurrentLaunch(launch, token)) return;
            }

            // The staged controller normally installs the custom AUMID/ICO before the window becomes
            // visible. Keep the former post-launch path only as a fallback when WinEvent/DWM staging
            // is unavailable on this machine.
            var taskbarReady = false;
            if (_taskbarControllers.TryGetValue(instance.Id, out var taskbarController))
            {
                try { taskbarReady = await taskbarController.WaitForInitialWindowAsync(TimeSpan.FromSeconds(3)); }
                catch { taskbarReady = false; }
                if (!IsCurrentLaunch(launch, token)) return;
                if (!taskbarReady) ReleaseTaskbarController(instance.Id);
            }

            if (!taskbarReady)
            {
                try
                {
                    var aumid = await AumidResolver.ResolveAsync(instance.ProcessID, instance.ProfilePath,
                        instance.RuntimeKind ?? BrowserKind.Chrome, TimeSpan.FromSeconds(5));
                    if (!IsCurrentLaunch(launch, token)) return;
                    var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
                    if (i != null)
                    {
                        var appliedAumid = string.IsNullOrEmpty(i.AppUserModelId)
                            ? aumid
                            : i.AppUserModelId!;
                        i.AppUserModelId = appliedAumid;
                        await BrowserProcessIcon.ApplyToProcessWindowAsync(i.Id, i.ProcessID, ApplicationDirectory,
                            appliedAumid, launch.InitializationCancellation);
                        if (!IsCurrentLaunch(launch, token)) return;
                        Save(nameof(Instances));
                    }
                }
                catch { /* live taskbar metadata remains best-effort on the fallback path */ }
            }

            if (!IsCurrentLaunch(launch, token)) return;
            var usesProxyAuth = !string.IsNullOrEmpty(instance.SettingsSnapshot?.ProxyUsername)
                || !string.IsNullOrEmpty(instance.SettingsSnapshot?.ProxyPassword);
            var restoreURL = instance.LastPageURL?.Trim();
            var navigationTarget = launch.DeferredStartupURL ?? (RestoringInstanceID == instance.Id
                ? (!string.IsNullOrEmpty(restoreURL) ? restoreURL : instance.StartURL)
                : (usesProxyAuth ? instance.StartURL : null));

            if (!browserUse && !string.IsNullOrEmpty(navigationTarget))
            {
                try
                {
                    if (usesProxyAuth) await Task.Delay(900);
                    if (!IsCurrentLaunch(launch, token)) return;
                    if (configuration.Environment != null || (restoring != null && ScreenshotService.IsBrowserUseBootstrap(navigationTarget, instance.Id)))
                    {
                        // A restored foreground tab can contain unsaved edits. Never
                        // use it to navigate to a disposable extension bootstrap.
                        await CreateBrowserStartupTabAsync(launch, token, navigationTarget!, background: false);
                    }
                    else await ScreenshotService.NavigateAsync(instance.DebugPort, navigationTarget!);
                }
                catch (Exception ex)
                {
                    if (IsCurrentLaunch(launch, token)) FinishLaunchFailure(ex, token);
                    return;
                }
            }

            // Populate the compact widget immediately; the periodic poll keeps it current later.
            if (!IsCurrentLaunch(launch, token)) return;
            await RefreshPageTitleAsync(instance);
            if (!IsCurrentLaunch(launch, token)) return;

            LaunchMessage = $"{instance.RuntimeName} 已启动";
            LaunchPhase = BrowserLaunchPhase.Succeeded;
            RecordActivity(instance, RestoringInstanceID.HasValue ? "恢复身份" : "启动身份", ActivityCategory.Launch);
            SaveDeferred(nameof(LaunchPhase));
            DiagnosticLog.Info("instance.ready",
                $"instance ready; instance={instance.Id}; pid={instance.ProcessID}; debugPort={instance.DebugPort}");
            LaunchingMode = null;
            LaunchingUsesProxy = null;
            LaunchingInstanceID = null;
            RestoringInstanceID = null;
            OnPropertyChanged(nameof(LaunchPhase));
            ScheduleAutomaticThumbnailRefresh(instance.Id);
            await Task.Delay(1200);
            if (!IsCurrentLaunch(launch, token) || LaunchPhase != BrowserLaunchPhase.Succeeded) return;
            LaunchMessage = "";
            LaunchPhase = BrowserLaunchPhase.Idle;
            LaunchToken = null;
            OnPropertyChanged(nameof(LaunchPhase));
        }

        private async Task CreateBrowserStartupTabAsync(BrowserLauncher.LaunchResult launch, Guid token, string url, bool background)
        {
            var instance = launch.Instance;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(launch.InitializationCancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var browser = new BrowserDevTools();
            var owner = TcpListenerProcess.FindOwnerProcessId(instance.DebugPort);
            if (!IsExpectedInstanceProcess(instance) || (owner != instance.ProcessID && !TryAdoptDebugPortProcess(instance)))
                throw new YTrayException(YTrayError.LaunchFailed, "浏览器调试端口与启动实例不匹配");
            await browser.ConnectAsync(instance.DebugPort, timeout.Token);
            if (!IsCurrentLaunch(launch, token)) return;
            var options = new JObject { ["url"] = url };
            if (background)
            {
                options["newWindow"] = true;
                options["background"] = true;
                options["focus"] = false;
            }
            var result = await browser.SendAsync("Target.createTarget", options, timeout.Token);
            if (string.IsNullOrEmpty((string?)result["targetId"]))
                throw new YTrayException(YTrayError.LaunchFailed, "浏览器未创建插件启动页");
        }

        private async Task RecoverExtensionLaunchAsync(BrowserLauncher.LaunchResult launch, Guid token,
            BrowserRuntime runtime, LaunchSettings configuration, List<BrowserPlugin> plugins,
            BrowserInstance? restoring, ExtensionLoadingException failure, bool browserUse)
        {
            if (LaunchToken != token) return;
            DiagnosticLog.Error("extension.load", failure);
            var mode = launch.Instance.Mode;
            var usesProxy = LaunchingUsesProxy;
            if (!await DiscardIncompleteLaunchAsync(launch, configuration, restoring))
            {
                FinishLaunchFailure(new YTrayException(YTrayError.LaunchFailed, "插件加载失败，且未能关闭未完成的浏览器实例"), token);
                return;
            }
            if (browserUse)
            {
                FinishLaunchFailure(failure, token);
                return;
            }
            var prompt = new ExtensionLaunchPrompt(runtime, configuration, plugins.Count, failure.Message);
            bool proceed = false;
            try
            {
                IsConfirmingLaunch = true;
                if (ConfirmLaunchWithoutPlugins != null) proceed = ConfirmLaunchWithoutPlugins(prompt);
                else { FinishLaunchFailure(failure, token); return; }
            }
            catch (Exception ex) { FinishLaunchFailure(ex, token); return; }
            finally { IsConfirmingLaunch = false; }
            LaunchWasCancelled = !proceed;
            LaunchPhase = BrowserLaunchPhase.Idle;
            LaunchMessage = "";
            LaunchingMode = null;
            LaunchingUsesProxy = null;
            RestoringInstanceID = null;
            LaunchToken = null;
            OnPropertyChanged(nameof(LaunchPhase));
            if (!proceed) return;
            if (!prompt.CanSkipPlugins)
            {
                Report(new YTrayException(YTrayError.LaunchFailed, "代理认证插件未就绪，无法跳过认证继续启动"));
                return;
            }
            var retry = configuration.Clone();
            retry.DefaultPluginIDs.Clear();
            // Restored profiles can already contain plugins, including a partial successful load.
            retry.AdditionalFlags = (retry.AdditionalFlags ?? "") + "\n--disable-extensions";
            Launch(mode, retry, new List<Guid>(), restoring, usesProxy, launch.Instance.Name);
        }

        private async Task<bool> DiscardIncompleteLaunchAsync(BrowserLauncher.LaunchResult launch,
            LaunchSettings configuration, BrowserInstance? restoring)
        {
            // Keep the launch gate held while closing the incomplete process and asking the user.
            LaunchingInstanceID = null;
            var stopped = await StopAsync(launch.Instance);
            if (!stopped) return false;
            Instances.Remove(launch.Instance);
            _yakitLaunchApprovals.Remove(launch.Instance.Id);
            if (restoring != null) Instances.Insert(0, restoring);
            else
            {
                // Only remove the new profile owned by this failed launch, never a restored profile.
                var root = ResolveProfileRoot(configuration).TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var profile = Path.GetFullPath(launch.Instance.ProfilePath);
                if (profile.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(profile) == launch.Instance.Id.ToString())
                {
                    try { if (Directory.Exists(profile)) Directory.Delete(profile, true); }
                    catch (Exception ex) { CrashGuard.Record("failed-profile-cleanup", ex); }
                }
            }
            Save(nameof(Instances));
            return true;
        }

        private void FinishLaunchFailure(Exception ex, Guid token)
        {
            if (LaunchToken != token) return;
            var failedInstanceID = LaunchingInstanceID;
            LaunchPhase = BrowserLaunchPhase.Idle;
            LaunchMessage = "";
            LaunchingMode = null;
            LaunchingUsesProxy = null;
            LaunchingInstanceID = null;
            RestoringInstanceID = null;
            LaunchToken = null;
            if (failedInstanceID is Guid id)
            {
                var failed = Instances.FirstOrDefault(instance => instance.Id == id);
                if (failed != null && (failed.ProcessID <= 0 || !IsExpectedInstanceProcess(failed)))
                    MarkStopped(id);
            }
            OnPropertyChanged(nameof(LaunchPhase));
            Report(ex);
        }
    }
}
