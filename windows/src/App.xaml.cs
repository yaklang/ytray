#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using YTray.Core;
using YTray.Models;

namespace YTray
{
    public partial class App : Application
    {
        private readonly bool _initializeServices;
        public App() : this(true) { }
        // The WPF test host uses the production resources without tray/startup/update services.
        internal App(bool initializeServices)
        {
            _initializeServices = initializeServices;
            // Enter before InitializeComponent loads WPF themes, creates services or
            // touches user state. The same small EXE also hosts the private worker.
            if (initializeServices && Array.IndexOf(Environment.GetCommandLineArgs(), "--native-control-worker") >= 0)
                Environment.Exit(Core.SystemControl.NativeControlWorker.Run());
            if (initializeServices && Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() == Core.BrowserUse.BrowserUseNativeHost.AllowedOrigin)
                Environment.Exit(Core.BrowserUse.BrowserUseNativeHost.Run());
        }
        private InstanceStore? _store;
        private TrayApp? _tray;
        private LaunchAtLoginManager? _launchAtLogin;
        private NativeControlServer? _nativeControl;
        private Core.SystemControl.ControlElevation? _controlElevation;
        private TrayInstance? _trayInstance;
        private Core.BrowserUse.BrowserUseNativeHost? _engineHost;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (!_initializeServices) return;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // Install diagnostics before argument parsing and store construction so even an early
            // startup failure is logged in the correct build's data directory.
            CrashGuard.Install(this, StatePersistence.DefaultApplicationDirectory);

            var args = Environment.GetCommandLineArgs();
            var repairControl = false;
            try { repairControl = Core.SystemControl.ControlElevation.CompleteHandoff(e.Args); }
            catch (Exception error)
            {
                ThemeManager.SetPreference(AppThemePreference.System);
                Views.WorkspaceDialog.Alert(null, error.Message, "修复控制权限", false);
                Shutdown(1);
                return;
            }
            string? designCaptureDirectory = null;
            bool captureSitePreviewOnly = false;
            bool startupLaunch = false;
            bool openSystemControl = false;
            bool openWidget = false;
            bool openMcp = false;
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--preview-system-control" || args[i] == "--capture-control-review") && i + 1 < args.Length)
                {
                    CrashGuard.Observe(Core.SystemControl.ControlReviewCapture.RunAsync(args[i + 1], args[i] == "--preview-system-control"), "control-review");
                    return;
                }
                if ((args[i] == "--capture-widget-review" || args[i] == "--preview-widget") && i + 1 < args.Length)
                {
                    var preview = args[i] == "--preview-widget";
                    CrashGuard.Observe(RunWidgetReviewAsync(args[i + 1], preview), "widget-review");
                    return;
                }
                if (args[i] == "--smoke-identities" && i + 2 < args.Length)
                {
                    var executable = args[i + 1];
                    var output = args[i + 2];
                    try
                    {
                        Task.Run(() => IdentitySmokeService.RunAsync(executable, output)).GetAwaiter().GetResult();
                        Environment.Exit(0);
                    }
                    catch (Exception ex)
                    {
                        Directory.CreateDirectory(output);
                        File.WriteAllText(Path.Combine(output, "smoke-error.txt"), ex.ToString());
                        Environment.Exit(1);
                    }
                    return;
                }
                if (args[i] == "--verify-standalone" && i + 1 < args.Length)
                {
                    VerifyStandalone(args[++i]);
                    Environment.Exit(0);
                    return;
                }
                if (args[i] == "--capture-design-review" && i + 1 < args.Length)
                {
                    designCaptureDirectory = args[++i];
                    continue;
                }
                if (args[i] == "--capture-site-preview" && i + 1 < args.Length)
                {
                    designCaptureDirectory = args[++i];
                    captureSitePreviewOnly = true;
                    continue;
                }
                if (args[i] == "--startup")
                {
                    startupLaunch = true;
                    continue;
                }
                if (args[i] == "--system-control") { openSystemControl = true; continue; }
                if (args[i] == "--widget") { openWidget = true; continue; }
                if (args[i] == "--mcp") { openMcp = true; continue; }
                if (args[i] == "--smoke-browser" && i + 1 < args.Length)
                {
                    // Do not synchronously block the WPF synchronization context around awaits.
                    Task.Run(() => SmokeBrowser.RunAsync(args[i + 1])).GetAwaiter().GetResult();
                    Environment.Exit(0);
                    return;
                }
                if (args[i] == "--probe-aumid" && i + 1 < args.Length)
                {
                    AumidProbe.Run(args[i + 1]);
                    Environment.Exit(0);
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(designCaptureDirectory))
            {
                _store = captureSitePreviewOnly ? new InstanceStore()
                    : DesignCaptureService.CreateReviewStore(Path.Combine(Path.GetFullPath(designCaptureDirectory!), "fixture-state"));
                ThemeManager.Initialize(AppThemePreference.Light);
                CrashGuard.Observe(RunDesignCaptureAsync(designCaptureDirectory!, captureSitePreviewOnly), "design-capture");
                return;
            }

            var target = repairControl || openSystemControl ? TrayOpenTarget.ComputerControl :
                openWidget ? TrayOpenTarget.Widget : openMcp ? TrayOpenTarget.Mcp : TrayOpenTarget.Manager;
            _trayInstance = new TrayInstance();
            if (!_trayInstance.IsPrimary)
            {
                if (!startupLaunch || target != TrayOpenTarget.Manager) _trayInstance.RequestOpen(target);
                Shutdown();
                return;
            }

            _store = new InstanceStore();
            try
            {
                var executable = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
                _engineHost = new Core.BrowserUse.BrowserUseNativeHost(_store.ApplicationDirectory, executable,
                    Core.BrowserUse.BrowserUseServer.Port, BrowserEngineNative.HostName);
                _engineHost.Register();
            }
            catch (Exception error) { DiagnosticLog.Error("browser-engine.host.register", error); }
            _controlElevation = new Core.SystemControl.ControlElevation(Dispatcher, () => Shutdown());
            _store.ConfirmLaunchWithoutPlugins = Views.ExtensionLaunchDialog.Confirm;
            _store.ConfirmExtensionEnabled = reason => Views.WorkspaceDialog.Confirm(null, reason + "\n\n处理完成后点“重新验证”，点“取消”返回原有的启动选项。YTray 不会更改浏览器权限。",
                "恢复会话时需要检查扩展", "重新验证");
            AppUpdateService.Shared.ConfirmPortableInstall = () => Views.WorkspaceDialog.Confirm(null,
                "当前为便携版。更新将安装到本机应用目录，保留实例和配置。原便携目录不会删除。", "更新 YTray？", "安装更新");
            _nativeControl = new NativeControlServer(_store, () => Views.WorkspaceDialog.Confirm(null,
                "开启后，已授权的客户端可以读取窗口、截图并操作当前桌面。", "允许 Memfit 启用电脑控制？", "允许开启"));
            _nativeControl.Start();
            var initialTheme = _store.Settings.ThemePreference;
            // Non-persistent rendering override used by visual smoke tests and support diagnostics.
            foreach (var arg in e.Args)
            {
                if (string.Equals(arg, "--theme-preview=dark", StringComparison.OrdinalIgnoreCase))
                    initialTheme = AppThemePreference.Dark;
                else if (string.Equals(arg, "--theme-preview=light", StringComparison.OrdinalIgnoreCase))
                    initialTheme = AppThemePreference.Light;
            }
            var previewTheme = Environment.GetEnvironmentVariable("YTRAY_CAPTURE_THEME");
            if (string.Equals(previewTheme, "dark", StringComparison.OrdinalIgnoreCase))
                initialTheme = AppThemePreference.Dark;
            else if (string.Equals(previewTheme, "light", StringComparison.OrdinalIgnoreCase))
                initialTheme = AppThemePreference.Light;
            ThemeManager.Initialize(initialTheme);
            _launchAtLogin = new LaunchAtLoginManager();
            _tray = new TrayApp(_store, _launchAtLogin);
            _trayInstance.Listen(Dispatcher, ShowTrayTarget);
            var firstLaunchOutcome = YTrayBuildInfo.IsDevelopment
                ? FirstLaunchAtLoginOutcome.None
                : _launchAtLogin.EnableOnFirstLaunchIfNeeded(_store.Settings, _store.SaveSettings);
            if (firstLaunchOutcome == FirstLaunchAtLoginOutcome.Enabled)
            {
                Views.WorkspaceDialog.Alert(null, "已默认开启开机启动。以后登录 Windows 时，YTray 会自动进入系统托盘；不会自动打开浏览器。你可以在“设置 → 通用”中随时管理。",
                    "YTray 开机启动", false);
            }
            else if (firstLaunchOutcome == FirstLaunchAtLoginOutcome.Failed)
            {
                Views.WorkspaceDialog.Alert(null, "暂时无法自动开启开机启动。这个问题不影响其他功能；你可以稍后在 YTray 的“设置 → 通用”中重试。\n\n" +
                    (_launchAtLogin.ErrorMessage ?? ""),
                    "YTray 开机启动");
            }
            // A login launch stays in the tray. A normal launch opens the manager immediately.
            if (!startupLaunch || target != TrayOpenTarget.Manager) ShowTrayTarget(target);
            CrashGuard.Observe(repairControl ? RepairControlAndRestoreAsync() : _store.RestoreComputerControlAsync(), "computer-control-startup");
            _store.RestoreBrowserUse();
            if (_store.Settings.McpAutoStart) _store.StartMcpService();
            else _store.SetMcpStatus(false, "自动启动已关闭，可在 MCP 页面手动启动");
        }

        private void ShowTrayTarget(TrayOpenTarget target)
        {
            if (target == TrayOpenTarget.Widget) _tray?.ShowWidget();
            else _tray?.ShowManager(target == TrayOpenTarget.ComputerControl ? "system" : target == TrayOpenTarget.Mcp ? "mcp" : null);
        }

        private async Task RepairControlAndRestoreAsync()
        {
            await _store!.RepairComputerControlAsync();
            await _store.RestoreComputerControlAsync();
        }

        private static void VerifyStandalone(string markerPath)
        {
            // Verify the application resources and the embedded JSON dependency.
            if (Current.TryFindResource("YTrayButton") == null)
                throw new InvalidOperationException("WPF resources were not loaded.");
            if (string.IsNullOrWhiteSpace(markerPath))
                throw new ArgumentException("A standalone verification marker path is required.", nameof(markerPath));

            var fullPath = Path.GetFullPath(markerPath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory!);
            var extractionRoot = Path.Combine(directory ?? Path.GetTempPath(),
                "bundled-extension-smoke-" + Guid.NewGuid().ToString("N"));
            string bundledVersion;
            string bundledName;
            try
            {
                if (!ExtensionInstaller.TryInstallBundled(extractionRoot, out var extensionDirectory,
                        out bundledVersion, ignoreOptOut: true))
                    throw new InvalidOperationException("The bundled browser extension is missing.");
                var manifestPath = Path.Combine(extensionDirectory, "manifest.json");
                var manifest = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(manifestPath));
                bundledName = manifest?.Name ?? "";
                if (!string.Equals(bundledName, ExtensionInstaller.ExtensionName, StringComparison.Ordinal))
                    throw new InvalidOperationException("The bundled browser extension manifest is invalid.");
            }
            finally
            {
                try { if (Directory.Exists(extractionRoot)) Directory.Delete(extractionRoot, true); } catch { }
            }
            NativeAppUpdater.EnsureLoaded();
            if (typeof(App).Assembly.GetManifestResourceNames().Any(name => name.IndexOf("CuaDriver", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new InvalidOperationException("Unexpected external computer-control runtime in the release.");
            var payload = JsonConvert.SerializeObject(new
            {
                application = "YTray",
                applicationDirectory = StatePersistence.DefaultApplicationDirectory,
                updateEngineSha256 = NativeAppUpdater.EngineHash,
                version = YTrayBuildInfo.Version,
                framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                runtimeMajor = Environment.Version.Major,
                runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
                controlBackend = "windows-native",
                jsonAssembly = typeof(JsonConvert).Assembly.GetName().Name,
                bundledExtensionVersion = bundledVersion,
                bundledExtensionName = bundledName,
            });
            File.WriteAllText(fullPath, payload);
        }

        private async Task RunWidgetReviewAsync(string outputDirectory, bool preview)
        {
            try
            {
                await WidgetReviewCapture.RunAsync(outputDirectory, preview);
                if (!preview) Shutdown();
            }
            catch (Exception ex)
            {
                Directory.CreateDirectory(outputDirectory);
                File.WriteAllText(Path.Combine(outputDirectory, "capture-error.txt"), ex.ToString());
                Shutdown(1);
            }
        }

        private async Task RunDesignCaptureAsync(string outputDirectory, bool sitePreviewOnly)
        {
            var exitCode = 0;
            try
            {
                var store = _store ?? throw new InvalidOperationException("Instance store is not initialized.");
                await DesignCaptureService.CaptureAsync(store, outputDirectory, sitePreviewOnly);
            }
            catch (Exception ex)
            {
                exitCode = 1;
                try
                {
                    Directory.CreateDirectory(outputDirectory);
                    File.WriteAllText(Path.Combine(outputDirectory, "capture-error.txt"), ex.ToString());
                }
                catch { }
            }
            finally
            {
                Shutdown(exitCode);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            DiagnosticLog.Info("app.exit", $"application exiting; code={e.ApplicationExitCode}");
            _nativeControl?.Dispose();
            _engineHost?.Dispose();
            _controlElevation?.Dispose();
            _tray?.Dispose();
            _launchAtLogin = null;
            _store?.Dispose();
            ThemeManager.Shutdown();
            _trayInstance?.Dispose();
            base.OnExit(e);
        }
    }
}
