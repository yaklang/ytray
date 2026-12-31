#nullable enable
using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using YTray.Core;
using YTray.Views;
using YTray.Native;

namespace YTray
{
    /// <summary>System tray integration and the single shared popover instance.</summary>
    public class TrayApp : IDisposable
    {
        private readonly InstanceStore _store;
        private readonly LaunchAtLoginManager _launchAtLogin;
        private readonly AppUpdateService _updater = AppUpdateService.Shared;
        private readonly System.Windows.Forms.NotifyIcon _notify;
        private Icon? _trayIcon;
        private WidgetView? _widget;
        private ManagerView? _manager;
        private bool _managerShowInProgress;
        private readonly EdgeDock _edgeDock;
        private System.Windows.Forms.ContextMenuStrip? _menu;
        private bool _statusRefreshScheduled;
        private bool _controlEnabledInMenu;
        private bool _launchAtLoginRefreshScheduled;
        private bool _updateRefreshScheduled;

        public TrayApp(InstanceStore store, LaunchAtLoginManager launchAtLogin)
        {
            _store = store;
            _launchAtLogin = launchAtLogin;
            _store.PropertyChanged += OnStorePropertyChanged;
            _store.SystemControl.PropertyChanged += OnControlChanged;
            _store.SystemControl.TraceDetailsRequested += ShowControlTrace;
            _launchAtLogin.PropertyChanged += OnLaunchAtLoginChanged;
            _updater.PropertyChanged += OnUpdaterPropertyChanged;

            _trayIcon = LoadTrayIcon();
            _notify = new System.Windows.Forms.NotifyIcon
            {
                Icon = _trayIcon,
                Visible = true,
                Text = "YTray · 左键打开主界面 · 右键打开菜单",
            };
            _notify.MouseClick += OnNotifyMouseClick;
            _notify.BalloonTipClicked += OnUpdateBalloonClicked;
            // Subscribe only after NotifyIcon is fully constructed. A Windows theme event can
            // arrive at any time; the handler must never observe a partially initialized owner.
            ThemeManager.ThemeChanged += OnThemeChanged;

            _edgeDock = new EdgeDock(_store, ShowWidgetBesideEdge);
            BuildMenu();
            UpdateStatusTitle();
            if (_store.Settings.EdgeDockEnabled) _edgeDock.ShowDock(remember: false);
            _updater.AutomaticChecks = () => _store.Settings.CheckForAppUpdates;
            _updater.AutomaticCheckCompanion = () => _store.RefreshExtensionManifestAsync();
            _updater.CanInstall = () => !_store.IsLaunching && !_store.IsInstalling && !_store.IsInstallingExtension
                && !ComponentDispatcher.IsThreadModal;
            _updater.Start();
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            var replacement = LoadTrayIcon();
            var previous = _trayIcon;
            _trayIcon = replacement;
            _notify.Icon = replacement;
            previous?.Dispose();
        }

        private void ShowControlTrace(string callId)
        {
            _widget?.HideWidget();
            ControlTraceWindow.ShowFor(_store.SystemControl, callId: callId);
        }

        private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(InstanceStore.Activities)) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || _statusRefreshScheduled) return;
            _statusRefreshScheduled = true;
            dispatcher.BeginInvoke(new Action(() =>
            {
                _statusRefreshScheduled = false;
                UpdateStatusTitle();
            }), DispatcherPriority.Background);
        }

        private void OnLaunchAtLoginChanged(object? sender, PropertyChangedEventArgs e)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || _launchAtLoginRefreshScheduled) return;
            _launchAtLoginRefreshScheduled = true;
            dispatcher.BeginInvoke(new Action(() =>
            {
                _launchAtLoginRefreshScheduled = false;
                BuildMenu();
            }), DispatcherPriority.Background);
        }

        private void OnUpdaterPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AppUpdateService.Phase)
                && e.PropertyName != nameof(AppUpdateService.AvailableVersion)
                && e.PropertyName != nameof(AppUpdateService.IsUpdateAvailable)) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || _updateRefreshScheduled) return;
            _updateRefreshScheduled = true;
            dispatcher.BeginInvoke(new Action(() =>
            {
                _updateRefreshScheduled = false;
                BuildMenu();
            }), DispatcherPriority.Background);
        }

        private void BuildMenu()
        {
            _notify.ContextMenuStrip = null;
            _menu?.Dispose();
            _controlEnabledInMenu = _store.SystemControl.IsEnabled;
            _menu = CreateMenu(_controlEnabledInMenu, _launchAtLogin.IsEnabled, _updater);
            _menu.ItemClicked += MenuClicked;
            _notify.ContextMenuStrip = _menu;
        }

        private enum TrayCommand { Direct, Proxy, Widget, Manager, System, ToggleControl, Login, Updates, Dock, Quit }

        internal static System.Windows.Forms.ContextMenuStrip CreateMenu(bool controlEnabled, bool loginEnabled, AppUpdateService updater)
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();
            void Add(TrayCommand command, string title) => menu.Items.Add(title).Tag = command;
            Add(TrayCommand.Direct, "无代理启动");
            Add(TrayCommand.Proxy, "使用代理启动");
            Add(TrayCommand.Widget, "显示小组件");
            Add(TrayCommand.Manager, "全部管理");
            Add(TrayCommand.System, "电脑控制…");
            Add(TrayCommand.ToggleControl, controlEnabled ? "关闭电脑控制" : "授权开启电脑控制");
            Add(TrayCommand.Login, loginEnabled ? "关闭开机启动…" : "开启开机启动");
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            Add(TrayCommand.Updates, updater.IsUpdateAvailable ? $"安装 YTray v{updater.AvailableVersion}…" : "检查 YTray 更新…");
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            Add(TrayCommand.Dock, "显示边缘小组件");
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            Add(TrayCommand.Quit, "退出 YTray");
            return menu;
        }

        private async void MenuClicked(object? sender, System.Windows.Forms.ToolStripItemClickedEventArgs e)
        {
            try
            {
                switch (e.ClickedItem.Tag)
                {
                    case TrayCommand.Direct: LaunchFromTray(false); break;
                    case TrayCommand.Proxy: LaunchFromTray(true); break;
                    case TrayCommand.Widget: ShowWidget(); break;
                    case TrayCommand.Manager: ShowManager(); break;
                    case TrayCommand.System: ShowManager("system"); break;
                    case TrayCommand.ToggleControl: await _store.SetComputerControlEnabledAsync(!_store.SystemControl.IsEnabled); break;
                    case TrayCommand.Login: ToggleLaunchAtLogin(); break;
                    case TrayCommand.Updates: OpenUpdatePage(); break;
                    case TrayCommand.Dock: _edgeDock.ShowDock(); break;
                    case TrayCommand.Quit: Application.Current.Shutdown(); break;
                }
            }
            catch (Exception error) { _notify.ShowBalloonTip(5000, "YTray", error.Message, System.Windows.Forms.ToolTipIcon.Info); }
        }

        private void LaunchFromTray(bool usePresetProxy)
        {
            if (_store.LaunchConfigured(usePresetProxy) || _store.LaunchWasCancelled) return;
            _notify.ShowBalloonTip(
                7000,
                "无法启动实例",
                _store.ErrorMessage ?? "无法启动浏览器，请检查当前配置。",
                System.Windows.Forms.ToolTipIcon.Warning);
        }

        private void UpdateStatusTitle()
        {
            var count = _store.RunningInstances.Count;
            _notify.Text = $"{YTrayBuildInfo.ApplicationName} · {count} 个实例 · {_store.SystemControl.StatusText}";
        }

        private void OnControlChanged(object? sender, PropertyChangedEventArgs e)
        {
            UpdateStatusTitle();
            if (_controlEnabledInMenu != _store.SystemControl.IsEnabled)
                Application.Current.Dispatcher.BeginInvoke(new Action(BuildMenu), DispatcherPriority.Background);
        }

        private void OnNotifyMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
        {
            // Keep right-click exclusively for the native tray menu. A regular left-click is
            // the shortest path back to the manager after its window has been closed.
            if (e.Button != System.Windows.Forms.MouseButtons.Left) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return;
            if (dispatcher.CheckAccess())
                ShowManager();
            else
                dispatcher.BeginInvoke(new Action(() => ShowManager()), DispatcherPriority.Send);
        }

        private WidgetView EnsureWidget()
        {
            if (_widget != null) return _widget;
            _widget = new WidgetView(_store, _launchAtLogin);
            _widget.OpenManagerRequested += ShowManager;
            return _widget;
        }

        public void ShowWidget()
        {
            var widget = EnsureWidget();
            ShowWidgetCore(widget, () => widget.PositionNearCursor());
        }

        private void ShowWidgetBesideEdge(EdgeDock edge, bool onLeft)
        {
            var widget = EnsureWidget();
            ShowWidgetCore(widget, () => widget.PositionBeside(edge, onLeft));
        }

        private static void ShowWidgetCore(WidgetView widget, Action position)
        {
            widget.PrepareToShow();
            if (!widget.IsVisible) widget.Show();
            widget.RefreshAndMeasure();
            position();
            widget.CancelPendingDismiss();
            widget.Activate();
            widget.PlayEntrance();
        }

        public void ShowManager(string? section = null)
        {
            if (_managerShowInProgress) return;
            _managerShowInProgress = true;
            try
            {
                _widget?.HideWidget();
                if (_manager == null)
                {
                    _manager = new ManagerView(_store, _launchAtLogin);
                    _manager.Closed += OnManagerClosed;
                }
                if (!_manager.IsVisible) _manager.Show();
                if (!string.IsNullOrWhiteSpace(section)) _manager.NavigateTo(section!);
                if (_manager.WindowState == WindowState.Minimized) _manager.WindowState = WindowState.Normal;
                _manager.Activate();
                _manager.Focus();

                // Activate() alone is not reliable when the window is restored from a tray event.
                // The tray click is foreground user input, so Windows permits this foreground handoff.
                var handle = new WindowInteropHelper(_manager).Handle;
                if (handle != IntPtr.Zero) Win32.SetForegroundWindow(handle);
            }
            finally { _managerShowInProgress = false; }
        }

        private void OpenUpdatePage()
        {
            ShowManager();
            _manager?.OpenUpdates();
        }

        private void OnUpdateBalloonClicked(object? sender, EventArgs e) => OpenUpdatePage();

        private void ToggleLaunchAtLogin()
        {
            if (_launchAtLogin.IsEnabled)
            {
                if (!WorkspaceDialog.ConfirmDisableStartup()) return;
            }
            if (!_launchAtLogin.SetEnabled(!_launchAtLogin.IsEnabled))
                WorkspaceDialog.Alert(null, _launchAtLogin.ErrorMessage ?? "设置失败。", "YTray");
        }

        private void OnManagerClosed(object? sender, EventArgs e)
        {
            if (sender is ManagerView manager) manager.Closed -= OnManagerClosed;
            _manager = null;
        }

        private static Icon LoadTrayIcon()
        {
            var resourceName = ThemeManager.IsDark
                ? "ytray-tray-on-dark.ico"
                : "ytray-tray-on-light.ico";
            var uri = new Uri($"pack://application:,,,/Assets/Icons/{resourceName}", UriKind.Absolute);
            var resource = Application.GetResourceStream(uri);
            if (resource == null)
                throw new FileNotFoundException("找不到系统托盘图标资源", resourceName);
            using (resource.Stream)
            using (var borrowed = new Icon(resource.Stream))
            {
                // Clone before disposing the pack resource stream: System.Drawing.Icon otherwise
                // keeps a lazy reference to the stream and can fail when Explorer repaints it.
                return (Icon)borrowed.Clone();
            }
        }

        public void Dispose()
        {
            _store.SystemControl.PropertyChanged -= OnControlChanged;
            _store.SystemControl.TraceDetailsRequested -= ShowControlTrace;
            _store.PropertyChanged -= OnStorePropertyChanged;
            _launchAtLogin.PropertyChanged -= OnLaunchAtLoginChanged;
            _updater.PropertyChanged -= OnUpdaterPropertyChanged;
            _updater.Dispose();
            ThemeManager.ThemeChanged -= OnThemeChanged;
            _widget?.Close();
            _manager?.Close();
            _edgeDock?.Close();
            _notify.MouseClick -= OnNotifyMouseClick;
            _notify.BalloonTipClicked -= OnUpdateBalloonClicked;
            _notify.Visible = false;
            _notify.ContextMenuStrip = null;
            _notify.Dispose();
            _menu?.Dispose();
            _menu = null;
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
    }
}
