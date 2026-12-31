#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;
using YTray.Models;
using YTray.Native;

namespace YTray.Core
{
    /// <summary>
    /// Central observable state + process lifecycle manager (mirrors macOS InstanceStore).
    /// </summary>
    public partial class InstanceStore : INotifyPropertyChanged, IDisposable
    {
        public string ApplicationDirectory { get; }
        private SystemControl.SystemControlController? _systemControl;
        private SystemControl.ControlGateway? _controlGateway;
        public SystemControl.SystemControlController SystemControl => _systemControl ??= new SystemControl.SystemControlController(ApplicationDirectory) { ShowControlBanner = Settings.ShowControlBanner };
        public void StartControlGateway()
        {
            if (_controlGateway != null) return;
            var gateway = new SystemControl.ControlGateway(SystemControl);
            try { gateway.Start(); _controlGateway = gateway; } catch { gateway.Dispose(); throw; }
        }
        public async Task SetComputerControlEnabledAsync(bool enabled)
        {
            if (enabled) {
                StartControlGateway();
                Settings.ComputerControlEnabled = true; SaveSettings();
                try { await SystemControl.EnableAsync(); }
                catch { Settings.ComputerControlEnabled = SystemControl.IsEnabled; SaveSettings(); throw; }
            } else { Settings.ComputerControlEnabled = false; SaveSettings(); SystemControl.Stop(); }
            Settings.ComputerControlEnabled = SystemControl.IsEnabled;
            SaveSettings();
        }
        public async Task RestoreComputerControlAsync()
        {
            if (!Settings.ComputerControlEnabled) return;
            StartControlGateway();
            await SystemControl.EnableAsync();
        }
        public async Task RepairComputerControlAsync()
        {
            if (!SystemControl.IsElevated) { await Task.Run(() => YTray.Core.SystemControl.ControlElevation.RequestRepair()); return; }
            await SystemControl.RepairAsync();
        }
        private readonly DispatcherTimer _timer;
        private DateTime _nextEngineDiscovery;
        private bool _refreshingEngineTargets;
        private readonly HashSet<Guid> _engineSwitches = new HashSet<Guid>();
        private readonly DispatcherTimer _persistenceTimer;
        private readonly McpServer _mcpServer;
        private BrowserUse.BrowserUseServer? _browserUse;
        private readonly BrowserUse.BrowserUseEnrollment _browserUseEnrollment;
        private readonly ControlAccessStore _browserUseAccess;
        private readonly Dictionary<Guid, BrowserLauncher.LaunchResult> _launches =
            new Dictionary<Guid, BrowserLauncher.LaunchResult>();
        private readonly Dictionary<Guid, BrowserWindowTaskbarController> _taskbarControllers =
            new Dictionary<Guid, BrowserWindowTaskbarController>();
        private readonly Dictionary<Guid, YakitLaunchApproval> _yakitLaunchApprovals =
            new Dictionary<Guid, YakitLaunchApproval>();
        private readonly HashSet<Guid> _thumbnailInFlight = new HashSet<Guid>();
        private Dictionary<Guid, DateTime> _lastThumbnailAttempt = new Dictionary<Guid, DateTime>();
        private bool _pageRefreshInFlight;
        private bool _stateDirty;
        private bool _disposed;
        private static readonly TimeSpan ThumbnailRefreshInterval = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan PageRefreshInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan YakitLaunchApprovalLifetime = TimeSpan.FromMinutes(2);
        // Private persistence compatibility only. Keep this exact historical directory name so
        // installations made before the YTray rebrand can migrate their local data once.
        private const string LegacyDirectoryName = "Instance" + "Dock";

        // Observable collections
        public ObservableCollection<BrowserEnvironment> BrowserEnvironments { get; } = new ObservableCollection<BrowserEnvironment>();
        public ObservableCollection<BrowserRuntime> Runtimes { get; } = new ObservableCollection<BrowserRuntime>();
        public ObservableCollection<BrowserPlugin> Plugins { get; } = new ObservableCollection<BrowserPlugin>();
        internal void ToggleIdentityTag(BrowserInstance instance, string label)
        {
            instance.Tags ??= new List<string>();
            if (!instance.Tags.Remove(label)) instance.Tags.Add(label);
            RecordActivity(instance, "更新标签");
            Save(nameof(Instances));
        }

        internal void SetNextPlugin(BrowserInstance instance, Guid pluginId, bool enabled)
        {
            if (instance.Mode == LaunchMode.Isolated || !Plugins.Any(x => x.Id == pluginId && (!enabled || x.Enabled))) return;
            var ids = new HashSet<Guid>(instance.NextPluginIDs ?? instance.PluginIDs);
            if (enabled) ids.Add(pluginId);
            else ids.Remove(pluginId);
            instance.NextPluginIDs = ids.SetEquals(instance.PluginIDs) ? null : ids.ToList();
            RecordActivity(instance, "更改插件配置");
            Save(nameof(Instances));
        }

        internal bool SetNextFlags(BrowserInstance instance, string flags)
        {
            if (instance.Mode == LaunchMode.Isolated || flags.Split('\n').Select(x => x.Trim())
                .Any(x => x.Length > 0 && !BrowserLauncher.IsValidCustomFlag(x))) return false;
            var next = flags == (instance.SettingsSnapshot?.AdditionalFlags ?? "") ? null : flags;
            if (instance.NextFlags == next) return true;
            instance.NextFlags = next;
            RecordActivity(instance, "更新附加参数");
            Save(nameof(Instances));
            return true;
        }

        internal bool SetNextNetwork(BrowserInstance instance, bool proxy, Guid? presetId = null)
        {
            if (instance.Mode == LaunchMode.Isolated || (instance.SettingsSnapshot?.Environment is BrowserEnvironment environment
                && environment.Network != BrowserEnvironmentNetwork.LaunchChoice)) return false;
            var saved = instance.SettingsSnapshot;
            var usesProxy = !string.IsNullOrWhiteSpace(saved?.ProxyServer);
            Guid? next = null;
            if (!proxy && usesProxy) next = Guid.Empty;
            if (proxy && (presetId.HasValue || !usesProxy))
            {
                var id = presetId ?? Settings.DefaultProxyId;
                var preset = Settings.RecentProxyPresets.FirstOrDefault(x => x.Id == id);
                if (preset == null) return false;
                try { HTTPProxyAddress.Split(preset.Server); }
                catch (YTrayException error) { Report(error); return false; }
                if (saved?.ProxyPresetId != preset.Id || saved.ProxyServer != preset.Server || saved.ProxyUsername != preset.Username)
                    next = preset.Id;
            }
            if (instance.NextProxyId == next) return true;
            instance.NextProxyId = next;
            RecordActivity(instance, next == null ? "取消网络变更" : proxy ? "下次启动 · HTTP 代理" : "下次启动 · 直连", ActivityCategory.Network);
            Save(nameof(Instances));
            return true;
        }

        public ObservableCollection<BrowserInstance> Instances { get; } = new ObservableCollection<BrowserInstance>();
        public LaunchSettings Settings { get; private set; } = new LaunchSettings();
        public List<MirrorVersion> AvailableVersions { get; private set; } = new List<MirrorVersion>();

        // Launch / activity UI state
        public bool IsInstalling { get; private set; }
        public bool IsInstallingExtension { get; private set; }
        public string ActivityMessage { get; private set; } = "";
        public int InstallProgressPercent { get; private set; }
        public long InstallBytesReceived { get; private set; }
        public long? InstallBytesTotal { get; private set; }
        public string? ErrorMessage { get; private set; }
        public Func<ExtensionLaunchPrompt, bool>? ConfirmLaunchWithoutPlugins { get; set; }
        internal Func<string, bool>? ConfirmExtensionEnabled { get; set; }
        public bool IsConfirmingLaunch { get; private set; }
        public bool LaunchWasCancelled { get; private set; }
        public ExtensionManifest? ExtensionManifest { get; private set; }
        public string ExtensionStatusMessage { get; private set; } = "";
        public int ExtensionInstallPercent { get; private set; }
        public BrowserPlugin? ManagedExtension => Plugins.FirstOrDefault(p =>
            p.Name == ExtensionInstaller.ExtensionName
            && (p.Path ?? "").StartsWith(ExtensionInstaller.PluginsRoot(ApplicationDirectory),
                StringComparison.OrdinalIgnoreCase));
        public BrowserLaunchPhase LaunchPhase { get; private set; } = BrowserLaunchPhase.Idle;
        public string LaunchMessage { get; private set; } = "";
        public LaunchMode? LaunchingMode { get; private set; }
        public bool? LaunchingUsesProxy { get; private set; }
        public Guid? LaunchingInstanceID { get; private set; }
        public Guid? RestoringInstanceID { get; private set; }
        public ProxyCheckPhase ProxyCheckPhase { get; private set; } = ProxyCheckPhase.Idle;
        public string ProxyCheckMessage { get; private set; } = "";
        private readonly Dictionary<Guid, ProxyCheckReport> _proxyReports = new();
        private readonly Dictionary<Guid, object> _activeProbes = new();
        private readonly Uri[]? _probeTargets;
        public ProxyCheckReport? ProxyCheckReport => ReportFor(Settings.DefaultProxy);
        public Guid? LaunchToken { get; private set; }
        public bool IsMcpAvailable { get; private set; }
        public bool IsMcpAutoStartEnabled => Settings.McpAutoStart;
        public string McpStatusMessage { get; private set; } = "等待 MCP 服务启动";

        public bool IsLaunching => LaunchPhase == BrowserLaunchPhase.Preparing || LaunchPhase == BrowserLaunchPhase.Waiting;

        internal void SetMcpStatus(bool available, string message)
        {
            IsMcpAvailable = available;
            McpStatusMessage = message;
            OnPropertyChanged(nameof(IsMcpAvailable));
            OnPropertyChanged(nameof(McpStatusMessage));
        }

        public bool StartMcpService() => _mcpServer.Start();

        public void StopMcpService() => _mcpServer.Stop();

        internal string? BrowserUseConfiguration => _browserUse?.ConfigurationJSON;
        internal BrowserUse.BrowserUseServer? BrowserWorkflow => _browserUse;
        internal string BrowserUseEndpoint => "http://127.0.0.1:" + BrowserUse.BrowserUseServer.Port + "/browser/mcp";

        internal void SetBrowserUseEnabled(bool enabled)
        {
            if (enabled)
            {
                StartBrowserUse(restore: Settings.BrowserUseEnabled);
                Settings.BrowserUseEnabled = true;
            }
            else
            {
                _browserUse?.Dispose();
                _browserUse = null;
                Settings.BrowserUseEnabled = false;
            }
            SaveSettings();
            OnPropertyChanged(nameof(BrowserUseConfiguration));
            if (!enabled) _browserUseAccess.Clear();
        }

        internal void RestoreBrowserUse()
        {
            if (!Settings.BrowserUseEnabled) return;
            try { StartBrowserUse(restore: true); }
            catch (Exception error) { DiagnosticLog.Error("browser-use.restore", error); }
            OnPropertyChanged(nameof(BrowserUseConfiguration));
        }

        private void StartBrowserUse(bool restore)
        {
            if (_browserUse != null) return;
            using var process = Process.GetCurrentProcess();
            var executable = process.MainModule?.FileName ?? throw new InvalidOperationException("无法定位 YTray 程序");
            _browserUse = new BrowserUse.BrowserUseServer(Path.Combine(ApplicationDirectory, "BrowserUse"), executable,
                accessToken: _browserUseAccess.Open(restore), enrollment: _browserUseEnrollment, store: this);
        }

        private string? IssueBrowserUseEnrollment(Guid instanceId)
        {
            try { return _browserUseEnrollment.Issue(instanceId); }
            catch (Exception error) { DiagnosticLog.Error("browser-use.enrollment", error); return null; }
        }

        public void SetMcpAutoStart(bool enabled)
        {
            if (Settings.McpAutoStart == enabled) return;
            Settings.McpAutoStart = enabled;
            SaveSettings();
            OnPropertyChanged(nameof(IsMcpAutoStartEnabled));
        }

        public void SetAutoConnectYakit(bool enabled)
        {
            if (Settings.AutoConnectYakit == enabled) return;
            Settings.AutoConnectYakit = enabled;
            if (!enabled) _yakitLaunchApprovals.Clear();
            SaveSettings();
        }

        internal void RememberYakitLaunch(Guid instanceID, DateTime? now = null)
        {
            if (!Settings.AutoConnectYakit) return;
            _yakitLaunchApprovals[instanceID] = new YakitLaunchApproval
            {
                ExpiresAt = (now ?? DateTime.UtcNow) + YakitLaunchApprovalLifetime,
            };
        }

        internal bool TryClaimYakitLaunch(Guid instanceID, string requestID, out string reason,
            DateTime? now = null)
        {
            reason = "";
            if (!Settings.AutoConnectYakit)
            {
                reason = "disabled";
                return false;
            }
            if (!_yakitLaunchApprovals.TryGetValue(instanceID, out var approval))
            {
                reason = "not_found";
                return false;
            }
            if ((now ?? DateTime.UtcNow) > approval.ExpiresAt)
            {
                _yakitLaunchApprovals.Remove(instanceID);
                reason = "expired";
                return false;
            }
            if (!Instances.Any(instance => instance.Id == instanceID && instance.Status == InstanceStatus.Running))
            {
                _yakitLaunchApprovals.Remove(instanceID);
                reason = "not_running";
                return false;
            }
            if (approval.RequestID == null)
            {
                approval.RequestID = requestID;
                return true;
            }
            if (approval.RequestID == requestID) return true;
            reason = "already_claimed";
            return false;
        }

        private sealed class YakitLaunchApproval
        {
            internal DateTime ExpiresAt { get; set; }
            internal string? RequestID { get; set; }
        }

        public List<BrowserInstance> RunningInstances => Instances.Where(i => i.Status == InstanceStatus.Running).ToList();
        public List<BrowserInstance> HistoryInstances => Instances.Where(i => i.Status != InstanceStatus.Running).ToList();
        public List<BrowserRuntime> SystemRuntimes => Runtimes.Where(r => r.IsSystemEnvironment).OrderBy(r => r.DisplayTitle).ToList();
        public BrowserRuntime? DefaultRuntime =>
            Runtimes.FirstOrDefault(r => r.Id == Settings.DefaultRuntimeID)
            ?? SystemRuntimes.FirstOrDefault()
            ?? Runtimes.FirstOrDefault();

        public InstanceStore(string? applicationDirectory = null, bool discoverSystemBrowsers = true,
            bool runMaintenance = true, IEnumerable<Uri>? probeTargets = null)
        {
            _probeTargets = probeTargets?.ToArray();
            var usesDefaultApplicationDirectory = applicationDirectory == null;
            ApplicationDirectory = applicationDirectory ?? StatePersistence.DefaultApplicationDirectory;
            _mcpServer = new McpServer(this);
            _browserUseEnrollment = new BrowserUse.BrowserUseEnrollment(ApplicationDirectory);
            _browserUseAccess = new ControlAccessStore(ApplicationDirectory, "BrowserUse",
                corruptMessage: "浏览器控制配置已损坏，请关闭后重新开启。");
            // Best-effort migration from the private pre-rebrand persistence directory to YTray.
            if (usesDefaultApplicationDirectory && !YTrayBuildInfo.IsDevelopment) MigrateLegacyDirectoryIfNeeded();
            try { Directory.CreateDirectory(ApplicationDirectory); } catch { }

            Load();
            if (usesDefaultApplicationDirectory) InstallBundledExtensionIfNeeded();
            if (discoverSystemBrowsers) RefreshSystemBrowsers();
            RefreshProcessStates();

            _timer = new DispatcherTimer(DispatcherPriority.Background);
            _timer.Interval = PageRefreshInterval;
            _timer.Tick += OnMaintenanceTick;
            _persistenceTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromMilliseconds(450),
            };
            _persistenceTimer.Tick += OnPersistenceTick;
            if (runMaintenance) _timer.Start();
            DiagnosticLog.Info("store.ready",
                $"state loaded; runtimes={Runtimes.Count}; plugins={Plugins.Count}; instances={Instances.Count}");
        }

        private void OnMaintenanceTick(object? sender, EventArgs e)
        {
            if (_disposed) return;
            RefreshProcessStates();
            CrashGuard.Observe(RefreshRunningPageTitlesAsync(), "refresh-page-state");
            ScheduleAutomaticThumbnailRefresh();
            if (!_refreshingEngineTargets && DateTime.UtcNow >= _nextEngineDiscovery)
            {
                _nextEngineDiscovery = DateTime.UtcNow.AddSeconds(5);
                CrashGuard.Observe(RefreshBrowserEngineTargetsAsync(), "refresh-engine-targets");
            }
        }

        private void OnPersistenceTick(object? sender, EventArgs e)
        {
            if (!_stateWriter.IsCompleted) return;
            _persistenceTimer.Stop();
            PersistPendingState(background: true);
        }

        private void MigrateLegacyDirectoryIfNeeded()
        {
            try
            {
                var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LegacyDirectoryName);
                if (Directory.Exists(legacy) && !Directory.Exists(ApplicationDirectory))
                    Directory.Move(legacy, ApplicationDirectory);
            }
            catch { }
        }

        private bool InstallBundledExtensionIfNeeded(bool force = false)
        {
            var previous = ManagedExtension;
            if (!ExtensionInstaller.TryGetBundledVersion(out var bundledVersion)
                || !ExtensionInstaller.ShouldInstallBundledVersion(
                    bundledVersion, previous?.Version, allowSameVersion: force))
                return false;
            try
            {
                if (!ExtensionInstaller.TryInstallBundled(ApplicationDirectory, out var directory,
                        out var version, ignoreOptOut: force, replaceExisting: force)) return false;
                RegisterManagedExtension(directory, previous?.Id, previous?.Enabled ?? true);
                ExtensionInstaller.ClearManagedExtensionRemoved(ApplicationDirectory);
                ExtensionInstaller.CleanupOldVersions(ApplicationDirectory, version);
                ExtensionStatusMessage = previous == null
                    ? $"已准备内置 Yakit 插件 {version}"
                    : ExtensionInstaller.CompareVersions(version, previous.Version) > 0
                        ? $"已从内置包升级 Yakit 插件 {previous.Version} → {version}"
                        : $"已重新准备内置 Yakit 插件 {version}";
                DiagnosticLog.Info("extension.bundled", ExtensionStatusMessage);
                return true;
            }
            catch (Exception ex)
            {
                CrashGuard.Record("bundled-extension", ex);
                return false;
            }
        }

        public void RefreshSystemBrowsers()
        {
            var discovered = SystemBrowserDiscovery.Discover();
            var discoveredPaths = discovered.Select(d => d.ExecutablePath).ToHashSet();
            // Remove system runtimes that no longer exist.
            var toRemove = Runtimes.Where(r => r.Source == RuntimeSource.System && !discoveredPaths.Contains(r.ExecutablePath)).ToList();
            foreach (var r in toRemove)
                Runtimes.Remove(r);
            // Upsert discovered.
            foreach (var rt in discovered) Upsert(rt, persist: false);
            if (Settings.DefaultRuntimeID == null || !Runtimes.Any(r => r.Id == Settings.DefaultRuntimeID))
                Settings.DefaultRuntimeID = SystemRuntimes.FirstOrDefault()?.Id ?? Runtimes.FirstOrDefault()?.Id;
            Save(nameof(Runtimes));
        }

        public BrowserRuntime? AddLocalRuntime(string selectedPath)
        {
            var runtime = SystemBrowserDiscovery.Inspect(selectedPath);
            if (runtime == null)
            {
                Report(new YTrayException(YTrayError.InvalidExecutable, selectedPath));
                return null;
            }
            return Upsert(runtime);
        }

        public BrowserRuntime Upsert(BrowserRuntime runtime, bool persist = true)
        {
            var existing = Runtimes.FirstOrDefault(r => r.ExecutablePath == runtime.ExecutablePath);
            if (existing != null)
            {
                runtime.Id = existing.Id;
                runtime.CreatedAt = existing.CreatedAt;
                var idx = Runtimes.IndexOf(existing);
                Runtimes[idx] = runtime;
            }
            else
            {
                Runtimes.Add(runtime);
            }
            if (Settings.DefaultRuntimeID == null) Settings.DefaultRuntimeID = runtime.Id;
            if (persist) Save(nameof(Runtimes));
            return runtime;
        }

        public bool RemoveRuntime(BrowserRuntime runtime)
        {
            if (RunningInstances.Any(i => i.RuntimeID == runtime.Id))
            {
                Report(new YTrayException(YTrayError.LaunchFailed, "该运行时仍有实例正在运行"));
                return false;
            }
            var r = Runtimes.FirstOrDefault(x => x.Id == runtime.Id);
            if (r == null) return false;
            Runtimes.Remove(r);
            if (Settings.DefaultRuntimeID == runtime.Id) Settings.DefaultRuntimeID = Runtimes.FirstOrDefault()?.Id;
            Save(nameof(Runtimes));
            return true;
        }

        public bool UninstallRuntime(BrowserRuntime runtime)
        {
            if (runtime == null || runtime.Source != RuntimeSource.Managed) return false;
            if (RunningInstances.Any(i => i.RuntimeID == runtime.Id))
            {
                Report(new InvalidOperationException("该浏览器仍有实例正在运行，请先停止实例"));
                return false;
            }
            try
            {
                var runtimesRoot = Path.GetFullPath(Path.Combine(ApplicationDirectory, "Runtimes"))
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var installation = Path.GetFullPath(Path.Combine(
                    ApplicationDirectory, "Runtimes", runtime.Version, RuntimeInstaller.Platform));
                var executable = Path.GetFullPath(runtime.ExecutablePath);
                if (!installation.StartsWith(runtimesRoot, StringComparison.OrdinalIgnoreCase)
                    || !executable.StartsWith(installation.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("浏览器不在 YTray 管理的安装目录中");

                if (Directory.Exists(installation)) Directory.Delete(installation, true);
                var versionDirectory = Directory.GetParent(installation)?.FullName;
                if (versionDirectory != null && Directory.Exists(versionDirectory)
                    && !Directory.EnumerateFileSystemEntries(versionDirectory).Any())
                    Directory.Delete(versionDirectory);
                if (!RemoveRuntime(runtime)) return false;
                DiagnosticLog.Info("runtime.uninstall", $"uninstalled Chrome for Testing {runtime.Version}");
                return true;
            }
            catch (Exception ex)
            {
                Report(new InvalidOperationException("卸载 Chrome for Testing 失败：" + ex.Message, ex));
                return false;
            }
        }

        public void SelectDefaultRuntime(BrowserRuntime runtime)
        {
            if (runtime == null) return;
            if (!Runtimes.Any(r => r.Id == runtime.Id)) return;
            Settings.DefaultRuntimeID = runtime.Id;
            Save(nameof(Settings));
            DiagnosticLog.Info("runtime.default",
                $"selected {runtime.DisplayTitle}; version={runtime.VersionLabel}; source={runtime.Source}");
        }

        public BrowserRuntime? RuntimeFor(BrowserInstance? instance) =>
            instance == null ? null : Runtimes.FirstOrDefault(r => r.Id == instance.RuntimeID);

        public void Stop(BrowserInstance? instance) =>
            CrashGuard.Observe(StopAsync(instance), "stop-browser");

        public async Task<bool> StopAsync(BrowserInstance? instance)
        {
            var current = Instances.FirstOrDefault(x => x.Id == instance?.Id);
            if (current == null || current.Status != InstanceStatus.Running || current.IsStopping) return false;

            current.IsStopping = true;
            if (_launches.TryGetValue(current.Id, out var pendingLaunch)) pendingLaunch.CancelInitialization();
            ErrorMessage = null;
            OnPropertyChanged(nameof(Instances));
            try
            {
                // Preserve the last visible state when CDP responds promptly, but never make the
                // stop button wait indefinitely for a screenshot or page-title request.
                var preserveTask = Task.WhenAll(
                    CaptureAndStoreThumbnailAsync(current),
                    RefreshPageTitleAsync(current));
                await Task.WhenAny(preserveTask, Task.Delay(900));
                // The preservation workflow may legitimately outlive the 900ms interaction
                // budget, but its eventual fault must still be observed.
                CrashGuard.Observe(preserveTask, "preserve-before-stop");

                Process? process = null;
                var ownsTemporaryProcess = false;
                if (_launches.TryGetValue(current.Id, out var launch) && IsProcessUsable(launch.Process))
                    process = launch.Process;
                else if (current.ProcessID > 0 && IsExpectedInstanceProcess(current))
                {
                    try
                    {
                        process = System.Diagnostics.Process.GetProcessById(current.ProcessID);
                        ownsTemporaryProcess = true;
                    }
                    catch { process = null; }
                }

                var gracefulCloseRequested = false;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var browser = new BrowserDevTools();
                    await browser.ConnectAsync(current.DebugPort, timeout.Token);
                    gracefulCloseRequested = true;
                    await browser.SendAsync("Browser.close", new JObject(), timeout.Token);
                }
                catch { /* Browser.close commonly closes its own CDP socket before replying. */ }

                for (var attempt = 0; gracefulCloseRequested && attempt < 30
                    && current.ProcessID > 0 && IsExpectedInstanceProcess(current); attempt++)
                    await Task.Delay(100);

                try
                {
                    if (process != null && IsProcessUsable(process)) process.Kill();
                }
                finally
                {
                    if (ownsTemporaryProcess) process?.Dispose();
                }

                // Exited may dispose the tracked Process while this operation is awaiting. Polling
                // by PID avoids using a process wrapper with a competing lifetime.
                for (var attempt = 0; attempt < 14 && current.ProcessID > 0 && IsExpectedInstanceProcess(current); attempt++)
                    await Task.Delay(100);

                if (current.ProcessID > 0 && IsExpectedInstanceProcess(current))
                    throw new YTrayException(YTrayError.LaunchFailed, "浏览器进程没有响应停止请求");

                MarkStopped(current.Id);
                DiagnosticLog.Info("instance.stop", $"stopped instance={current.Id}; pid={current.ProcessID}");
                return true;
            }
            catch (Exception ex)
            {
                Report(ex);
                return false;
            }
            finally
            {
                current.IsStopping = false;
                OnPropertyChanged(nameof(Instances));
            }
        }

        private static bool IsProcessUsable(Process? process)
        {
            if (process == null) return false;
            try { return !process.HasExited; }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        public void RemoveHistory(BrowserInstance instance)
        {
            if (instance == null) return;
            if (instance.Status == InstanceStatus.Running) return;
            var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
            if (i != null) Instances.Remove(i);
            BrowserProcessIcon.Remove(instance.Id, ApplicationDirectory);
            InstanceThumbnailStorage.RemoveThumbnail(instance, ApplicationDirectory);
            Save(nameof(Instances));
        }

        public void RemoveAllHistory()
        {
            var history = HistoryInstances;
            foreach (var i in history)
            {
                BrowserProcessIcon.Remove(i.Id, ApplicationDirectory);
                InstanceThumbnailStorage.RemoveThumbnail(i, ApplicationDirectory);
            }
            foreach (var i in history.ToList()) Instances.Remove(i);
            Save(nameof(Instances));
        }

        public void RenameHistory(BrowserInstance instance, string? name)
        {
            if (instance == null) return;
            var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
            if (i == null || i.Status == InstanceStatus.Running) return;
            var v = name?.Trim();
            if (v == null || v.Length == 0) return;
            if (i.Name == v) return;
            i.Name = v;
            RecordActivity(i, "修改名称");
            Save(nameof(Instances));
        }

        public async Task<string?> CaptureAsync(BrowserInstance? instance, string? targetId = null)
        {
            var current = Instances.FirstOrDefault(x => x.Id == instance?.Id);
            if (current == null || current.Status != InstanceStatus.Running || current.IsCapturing || current.IsStopping)
                return null;

            current.IsCapturing = true;
            current.PreviewError = null;
            ErrorMessage = null;
            OnPropertyChanged(nameof(Instances));
            try
            {
                var pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), YTrayBuildInfo.ApplicationName);
                Directory.CreateDirectory(pictures);
                var port = targetId == null ? current.DebugPort : ResolveBrowserUseDebugPort(current.Id);
                var output = await ScreenshotService.CaptureAsync(port, current.Id, pictures, targetId);
                var i = Instances.FirstOrDefault(x => x.Id == current.Id);
                if (i != null)
                {
                    i.LastScreenshotPath = output;
                    if (targetId == null)
                    {
                        i.ThumbnailPath = output;
                        i.ThumbnailUpdatedAt = DateTime.Now;
                    }
                    i.PreviewError = null;
                }
                RecordActivity(current, "保存截图", ActivityCategory.Screenshot);
                Save(nameof(Instances));
                DiagnosticLog.Info("instance.capture", $"captured instance={current.Id}; output={output}");
                return output;
            }
            catch (Exception ex)
            {
                current.PreviewError = "页面预览暂不可用";
                Report(ex);
                return null;
            }
            finally
            {
                current.IsCapturing = false;
                OnPropertyChanged(nameof(Instances));
            }
        }

        public void RevealProfile(BrowserInstance instance)
        {
            try
            {
                if (instance == null || string.IsNullOrWhiteSpace(instance.ProfilePath)
                    || !Directory.Exists(instance.ProfilePath)) return;
                System.Diagnostics.Process.Start(new ProcessStartInfo("explorer.exe", instance.ProfilePath) { UseShellExecute = true });
            }
            catch { }
        }

        public void Focus(BrowserInstance instance)
        {
            try
            {
                if (instance == null || instance.ProcessID <= 0 || !IsExpectedInstanceProcess(instance)) return;
                var p = System.Diagnostics.Process.GetProcessById(instance.ProcessID);
                using (p)
                {
                    var hwnd = YTray.Native.WindowEnum.FindFirstVisibleWindow(p.Id);
                    if (hwnd != IntPtr.Zero)
                    {
                        YTray.Native.Win32.ShowWindowAsync(hwnd, YTray.Native.Win32.SW_RESTORE);
                        YTray.Native.Win32.SetForegroundWindow(hwnd);
                    }
                }
            }
            catch { }
        }

        internal IntPtr ResolveBrowserUseWindow(Guid instanceId)
        {
            var instance = RunningInstances.FirstOrDefault(item => item.Id == instanceId && !item.IsStopping);
            return instance != null && IsExpectedInstanceProcess(instance)
                ? WindowEnum.FindSingleVisibleBrowserWindow(instance.ProcessID) : IntPtr.Zero;
        }

        internal int ResolveBrowserUseDebugPort(Guid instanceId)
        {
            var instance = RunningInstances.FirstOrDefault(item => item.Id == instanceId && !item.IsStopping);
            if (instance == null || !IsExpectedInstanceProcess(instance)
                || TcpListenerProcess.FindOwnerProcessId(instance.DebugPort) != instance.ProcessID)
                throw new BrowserUse.BrowserUseException("preview_unavailable", "当前浏览器实例的预览连接已断开。");
            return instance.DebugPort;
        }

        public void SaveSettings() => Save(nameof(Settings));

        public BrowserEngineTarget DefaultBrowserEngine => Settings.EngineTarget?.Clone()
            ?? new BrowserEngineTarget { Mode = Settings.AutoConnectYakit ? "auto" : "none" };

        internal void SetDefaultBrowserEngine(BrowserEngineTarget target)
        {
            Settings.EngineTarget = target.Clone();
            Save(nameof(Settings));
            OnPropertyChanged(nameof(DefaultBrowserEngine));
        }

        internal bool CanManageBrowserEngine(BrowserInstance instance) => RunningInstances.Contains(instance) && !instance.IsStopping
            && instance.PluginIDs?.Any(id => id == ManagedExtension?.Id) == true;

        internal async Task<JObject> BrowserEngineConnectionAsync(BrowserInstance instance, BrowserEngineTarget? target = null)
        {
            if (!CanManageBrowserEngine(instance) || !IsExpectedInstanceProcess(instance)
                || TcpListenerProcess.FindOwnerProcessId(instance.DebugPort) != instance.ProcessID)
                throw new InvalidOperationException("找不到该实例的 YTray 浏览器插件。");
            var extensionId = ExtensionInstaller.ChromiumExtensionId(ManagedExtension!)
                ?? throw new InvalidOperationException("无法验证 YTray 浏览器插件。");
            if (target != null && !_engineSwitches.Add(instance.Id))
                throw new InvalidOperationException("正在更新这个实例的引擎连接，请稍后再试。");
            var processId = instance.ProcessID;
            try
            {
                var result = await BrowserEngineControl.CallAsync(instance.DebugPort, extensionId, instance.Id, target);
                if (!CanManageBrowserEngine(instance) || instance.ProcessID != processId)
                    throw new InvalidOperationException("浏览器实例连接已变化。");
                if (target != null)
                {
                    instance.SettingsSnapshot ??= new LaunchSettings(instance.RuntimeID);
                    instance.SettingsSnapshot.EngineTarget = target.Clone();
                    Save(nameof(Instances));
                }
                return result;
            }
            finally { if (target != null) _engineSwitches.Remove(instance.Id); }
        }

        // Rediscovery verifies the app and stable engine identity before the plugin
        // learns the replacement process ID. A nearby engine can never take over.
        internal async Task RefreshBrowserEngineTargetsAsync()
        {
            if (_refreshingEngineTargets || _disposed) return;
            var instances = RunningInstances.Where(instance => instance.SettingsSnapshot?.EngineTarget?.Mode == "engine"
                && CanManageBrowserEngine(instance)).ToArray();
            if (instances.Length == 0) return;
            _refreshingEngineTargets = true;
            try
            {
                var entries = instances.Select(instance => (Instance: instance, Target: instance.SettingsSnapshot!.EngineTarget!)).ToArray();
                var online = await BrowserEngineDiscovery.FindForTargetsAsync(entries.Select(entry => entry.Target));
                foreach (var (instance, selected) in entries)
                {
                    if (_disposed || _engineSwitches.Contains(instance.Id) || !ReferenceEquals(instance.SettingsSnapshot?.EngineTarget, selected)) continue;
                    var current = BrowserEngineDiscovery.ResolveRemembered(selected, online);
                    if (current == null || (current.EngineInstanceId == selected.EngineInstanceId
                        && current.Endpoint == selected.Endpoint && current.PipeName == selected.PipeName && current.FrontendId == selected.FrontendId)) continue;
                    try { await BrowserEngineConnectionAsync(instance, current); }
                    catch (Exception error) { DiagnosticLog.Error("browser.engine.reconnect", error); }
                }
            }
            finally { _refreshingEngineTargets = false; }
        }

        public string DefaultProfileRoot => Path.GetFullPath(Path.Combine(ApplicationDirectory, "Profiles"));

        public string ResolveProfileRoot(LaunchSettings? settings = null)
        {
            var configured = (settings ?? Settings).ProfileRootPath?.Trim();
            return string.IsNullOrWhiteSpace(configured) ? DefaultProfileRoot : Path.GetFullPath(configured!);
        }

        public bool TryPrepareProfileRoot(string? selectedPath, out string normalizedPath, out string error)
        {
            normalizedPath = "";
            error = "";
            string probe = "";
            try
            {
                var root = string.IsNullOrWhiteSpace(selectedPath)
                    ? DefaultProfileRoot
                    : Path.GetFullPath(selectedPath!.Trim());
                Directory.CreateDirectory(root);
                probe = Path.Combine(root, ".ytray-write-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
                normalizedPath = string.Equals(root.TrimEnd(Path.DirectorySeparatorChar),
                    DefaultProfileRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : root;
                return true;
            }
            catch (Exception ex)
            {
                try { if (!string.IsNullOrEmpty(probe) && Directory.Exists(probe)) Directory.Delete(probe); } catch { }
                error = "无法使用该数据目录：" + ex.Message;
                return false;
            }
        }

        public bool SetProfileRoot(string? selectedPath, out string error)
        {
            if (!TryPrepareProfileRoot(selectedPath, out var normalizedPath, out error)) return false;
            Settings.ProfileRootPath = normalizedPath;
            Save(nameof(Settings));
            return true;
        }

        public void SetThemePreference(AppThemePreference preference)
        {
            if (!Enum.IsDefined(typeof(AppThemePreference), preference))
                preference = AppThemePreference.System;
            Settings.ThemePreference = preference;
            ThemeManager.SetPreference(preference);
            Save(nameof(Settings));
        }

        internal string? NextAvailableDockBadge()
        {
            var used = new HashSet<string>(Instances
                .Where(i => !string.IsNullOrEmpty(i.DockBadge))
                .Select(i => i.DockBadge!));
            for (int ordinal = 1; ordinal <= 702; ordinal++)
            {
                var candidate = DockBadgeLabel.DefaultLabel(ordinal);
                if (!used.Contains(candidate)) return candidate;
            }
            return null;
        }

        private void RefreshProcessStates()
        {
            var changed = false;
            foreach (var i in Instances.ToList())
            {
                if (i.Status != InstanceStatus.Running) continue;
                if (i.ProcessID <= 0 || !IsExpectedInstanceProcess(i))
                {
                    i.Status = InstanceStatus.Stopped;
                    RecordActivity(i, "进入休眠", ActivityCategory.Sleep, ActivitySource.System);
                    _yakitLaunchApprovals.Remove(i.Id);
                    ReleaseTaskbarController(i.Id);
                    BrowserProcessIcon.Remove(i.Id, ApplicationDirectory);
                    ProxyAuthenticationExtension.Remove(i.Id, ApplicationDirectory);
                    changed = true;
                }
            }
            if (changed) Save(nameof(Instances));
        }

        private bool IsExpectedInstanceProcess(BrowserInstance instance)
        {
            if (instance == null || instance.ProcessID <= 0) return false;
            if (_launches.TryGetValue(instance.Id, out var owned))
            {
                if (owned.Process.Id == instance.ProcessID && IsProcessUsable(owned.Process)) return true;
            }

            if (IsExpectedProcess(instance, instance.ProcessID)) return true;
            return TryAdoptDebugPortProcess(instance);
        }

        private bool IsExpectedProcess(BrowserInstance instance, int processID)
        {
            var expectedExecutable = RuntimeFor(instance)?.ExecutablePath;
            if (processID <= 0 || string.IsNullOrWhiteSpace(expectedExecutable) || !File.Exists(expectedExecutable)) return false;
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(processID))
                {
                    if (process.HasExited) return false;
                    var actualExecutable = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(actualExecutable)
                        || !string.Equals(Path.GetFullPath(actualExecutable), Path.GetFullPath(expectedExecutable),
                            StringComparison.OrdinalIgnoreCase)) return false;

                    // StartedAt is recorded immediately after Process.Start. A reused PID points to
                    // a different process generation and must never be focused or terminated.
                    return Math.Abs((process.StartTime - instance.StartedAt).TotalSeconds) <= 10;
                }
            }
            catch { return false; }
        }

        private bool TryAdoptDebugPortProcess(BrowserInstance instance)
        {
            var processID = TcpListenerProcess.FindOwnerProcessId(instance.DebugPort);
            if (processID <= 0 || processID == instance.ProcessID || !IsExpectedProcess(instance, processID)) return false;
            var previousProcessID = instance.ProcessID;
            instance.ProcessID = processID;
            ReleaseTaskbarController(instance.Id);
            Save(nameof(Instances));
            DiagnosticLog.Info("instance.process-transfer",
                $"adopted browser process; instance={instance.Id}; oldPid={previousProcessID}; pid={processID}; debugPort={instance.DebugPort}");
            return true;
        }

        private async Task RecoverTransferredProcessAsync(BrowserLauncher.LaunchResult launch)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                if (!_launches.TryGetValue(launch.Instance.Id, out var current) || !ReferenceEquals(current, launch)) return;
                if (TryAdoptDebugPortProcess(launch.Instance)) return;
                await Task.Delay(100);
            }
            if (_launches.TryGetValue(launch.Instance.Id, out var pending) && ReferenceEquals(pending, launch))
                MarkStopped(launch.Instance.Id);
        }

        private void MarkStopped(Guid id)
        {
            _yakitLaunchApprovals.Remove(id);
            if (_launches.TryGetValue(id, out var launch))
            {
                _launches.Remove(id);
                launch.Dispose();
            }
            ReleaseTaskbarController(id);
            BrowserProcessIcon.Remove(id, ApplicationDirectory);
            ProxyAuthenticationExtension.Remove(id, ApplicationDirectory);
            if (LaunchingInstanceID == id && IsLaunching && LaunchToken is Guid token)
                FinishLaunchFailure(new YTrayException(YTrayError.LaunchFailed, "浏览器进程在完成启动前退出"), token);
            var i = Instances.FirstOrDefault(x => x.Id == id);
            if (i != null)
            {
                var wasRunning = i.Status == InstanceStatus.Running;
                i.Status = InstanceStatus.Stopped;
                if (wasRunning) RecordActivity(i, "进入休眠", ActivityCategory.Sleep, ActivitySource.System);
                Save(nameof(Instances));
                if (wasRunning)
                    DiagnosticLog.Info("instance.exit", $"browser exited; instance={i.Id}; pid={i.ProcessID}");
            }
        }

        private void ReleaseTaskbarController(Guid id)
        {
            if (!_taskbarControllers.TryGetValue(id, out var controller)) return;
            _taskbarControllers.Remove(id);
            try { controller.Dispose(); } catch { }
        }

        internal static int MigrateAssociatedInstanceRuntimeIdentity(BrowserRuntime runtime,
            BrowserKind previousKind, IEnumerable<BrowserInstance> instances)
        {
            if (runtime == null || instances == null || runtime.Kind == previousKind) return 0;
            var migrated = 0;
            foreach (var instance in instances.Where(item => item != null && item.RuntimeID == runtime.Id))
            {
                if (instance.RuntimeKind != null && instance.RuntimeKind != previousKind) continue;
                instance.RuntimeKind = runtime.Kind;
                instance.RuntimeName = runtime.DisplayTitle;
                migrated++;
            }
            return migrated;
        }

        private void Report(Exception ex)
        {
            DiagnosticLog.Error("store.error", ex);
            ErrorMessage = ex is YTrayException ye ? ((Exception)ye).Message : ex.Message;
            OnPropertyChanged(nameof(ErrorMessage));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public void Dispose()
        {
            if (_disposed) return;
            _systemControl?.Dispose();
            _controlGateway?.Dispose();
            _mcpServer.Dispose();
            _browserUse?.Dispose();
            _timer?.Stop();
            _persistenceTimer?.Stop();
            PersistPendingState();
            _disposed = true;
            foreach (var launch in _launches.Values.ToList())
            {
                try { launch.Dispose(); } catch { }
            }
            _launches.Clear();
            foreach (var controller in _taskbarControllers.Values.ToList())
            {
                try { controller.Dispose(); } catch { }
            }
            _taskbarControllers.Clear();
            _thumbnailInFlight.Clear();
            _lastThumbnailAttempt.Clear();
            PropertyChanged = null;
        }
    }

    public static class InstanceThumbnailStorage
    {
        public static string ThumbnailURL(Guid instanceId, string applicationDirectory) =>
            Path.Combine(applicationDirectory, "Thumbnails", instanceId + ".jpg");

        public static void RemoveThumbnail(BrowserInstance instance, string applicationDirectory)
        {
            try { var p = ThumbnailURL(instance.Id, applicationDirectory); if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }
}
