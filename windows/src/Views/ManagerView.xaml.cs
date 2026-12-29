#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YTray.Core;
using YTray.Models;
using YTray.Native;
using YTray.Views.Pages;

namespace YTray.Views
{
    public partial class ManagerView : Window
    {
        private readonly InstanceStore _store;
        private readonly LaunchAtLoginManager _launchAtLogin;
        private readonly AppUpdateService _updater = AppUpdateService.Shared;
        private readonly Dictionary<string, Page> _pageCache = new Dictionary<string, Page>();
        private readonly DispatcherTimer _sessionExpiry = new DispatcherTimer();
        private bool _loaded;
        private bool _sidebarRefreshScheduled;
        private bool _updateRefreshScheduled;
        private string? _lastError;
        private readonly TimedFeedback _feedback = new();

        public ManagerView(InstanceStore store, LaunchAtLoginManager launchAtLogin)
        {
            InitializeComponent();
            WindowChromeHelper.Attach(this);
            _store = store;
            _sessionExpiry.Tick += (_, __) => RefreshSessionStatus();
            _launchAtLogin = launchAtLogin;
            Loaded += OnLoaded;
            Closed += OnClosed;
            LoginSwitch.DataContext = _launchAtLogin;
            LoginSwitch.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new System.Windows.Data.Binding("IsEnabled") { Mode = System.Windows.Data.BindingMode.OneWay });
            StateChanged += (_, __) =>
            {
                bool zoomed = WindowState == WindowState.Maximized;
                MaximizeIcon.Data = Geometry.Parse(zoomed ? "M2,0 V2 H0 M4,6 V4 H6" : "M0,3 V0 H3 M3,6 H6 V3");
                MaximizeButton.ToolTip = zoomed ? "还原" : "放大";
                AutomationProperties.SetName(MaximizeButton, (string)MaximizeButton.ToolTip);
            };
            WorkspaceLayout.Observe(this, layout =>
            {
                ProxyButton.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
                Resources["NavGroupMargin"] = layout.Short ? new Thickness(20, 9, 14, 5) : new Thickness(20, 16, 14, 6);
            });
            PreviewKeyDown += HandleKeys;
            CreateView.Closed += (_, __) => CloseSheet();
            CreateView.Launched += (_, __) => ShowIdentities();
            CreateView.ConfigureBrowser += (_, __) => NavigateTo("runtimes");
            Results.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) is ListBoxItem item)
                    ExecuteChoice(item.Content as Choice);
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var control = _store.SystemControl;
            var handle = new WindowInteropHelper(this).Handle;
            control.RegisterManagerWindow(handle);
            Closed += (_, _) => control.UnregisterManagerWindow(handle);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_loaded)
            {
                _loaded = true;
                if (NavList.SelectedItem == null) NavInstances.IsSelected = true;
                else ShowPage((ListBoxItem)NavList.SelectedItem);
                _store.PropertyChanged += OnStorePropertyChanged;
                _store.Instances.CollectionChanged += InstancesChanged;
                _store.SystemControl.PropertyChanged += OnStorePropertyChanged;
                _updater.PropertyChanged += OnUpdaterPropertyChanged;
            }
            RefreshStatusBar();
            RefreshUpdateControls();
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            _sessionExpiry.Stop();
            _store.Instances.CollectionChanged -= InstancesChanged;
            _store.PropertyChanged -= OnStorePropertyChanged;
            _store.SystemControl.PropertyChanged -= OnStorePropertyChanged;
            _updater.PropertyChanged -= OnUpdaterPropertyChanged;
            SettingsFrame.Content = null;
            ContentFrame.Content = null;
            _pageCache.Clear();
        }

        private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(InstanceStore.Activities)) {
                if (IsLoaded) RefreshSessionStatus();
                return;
            }
            if (!IsLoaded) return;
            if (_sidebarRefreshScheduled) return;
            _sidebarRefreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _sidebarRefreshScheduled = false;
                if (IsLoaded)
                {
                    RefreshStatusBar();
                    RefreshUpdateControls();
                }
            }), DispatcherPriority.Background);
        }

        private void OnUpdaterPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_updateRefreshScheduled || Dispatcher.HasShutdownStarted) return;
            _updateRefreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _updateRefreshScheduled = false;
                if (IsLoaded) RefreshUpdateControls();
            }), DispatcherPriority.Background);
        }

        private void RefreshUpdateControls()
        {
            if (VersionButton == null) return;
            var appAvailable = _updater.IsUpdateAvailable;
            var extensionUpdate = _store.AvailableExtensionUpdate;
            var extensionAvailable = extensionUpdate != null;
            var available = appAvailable || extensionAvailable;
            var version = appAvailable ? _updater.AvailableVersion! : _updater.CurrentVersion;
            VersionButtonText.Text = "v" + version;
            VersionButton.Tag = available ? "Available" : "Current";
            VersionUpdateDot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            VersionButton.ToolTip = appAvailable
                ? $"发现 YTray 新版本 v{version}，当前版本 v{_updater.CurrentVersion}"
                : extensionAvailable ? "Yakit Browser Agent 有可用更新"
                : $"YTray v{_updater.CurrentVersion} · 查看版本与更新";
            AutomationProperties.SetName(VersionButton, available
                ? "YTray 有可用更新"
                : $"YTray 当前版本 v{_updater.CurrentVersion}");

            UpdatePopupTitle.Text = "YTray v" + version;
            UpdatePopupBadge.Visibility = appAvailable ? Visibility.Visible : Visibility.Collapsed;
            UpdatePopupStatus.Text = _updater.StatusText;
            UpdatePopupStatus.SetResourceReference(ForegroundProperty,
                _updater.Phase == AppUpdatePhase.Failed ? "DangerBrush" : "TextSecondaryBrush");
            UpdatePopupNotes.Text = !string.IsNullOrWhiteSpace(_updater.ReleaseNotesText)
                ? _updater.ReleaseNotesText
                : _updater.IsBusy ? "正在获取版本说明…" : "检查更新后可查看当前版本说明。";
            UpdatePopupLastCheck.Text = _updater.LastCheck.HasValue
                ? "上次检查：" + _updater.LastCheck.Value.ToString("g") : "尚未检查更新";
            UpdateReleaseNotesButton.Visibility = string.IsNullOrWhiteSpace(_updater.ReleaseNotesUrl)
                ? Visibility.Collapsed : Visibility.Visible;
            UpdateDownloadButton.IsEnabled = _updater.Enabled;
            UpdateActionButton.Content = appAvailable ? "立即更新" : _updater.ActionLabel;
            UpdateActionButton.IsEnabled = _updater.Enabled && !_updater.IsBusy;
            UpdateAutoCheck.IsChecked = _store.Settings.CheckForAppUpdates;

            var installed = _store.ManagedExtension;
            var bundled = ExtensionInstaller.BundledExtension;
            var canInstallBundled = ExtensionInstaller.ShouldInstallBundledVersion(bundled?.Version, installed?.Version);
            var targetVersion = extensionUpdate?.Version ?? (canInstallBundled ? bundled?.Version : installed?.Version);
            var showsBundled = bundled != null && targetVersion == bundled.Version;
            ExtensionPopupTitle.Text = string.IsNullOrWhiteSpace(targetVersion)
                ? "Yakit Browser Agent"
                : "Yakit Browser Agent v" + targetVersion;
            ExtensionPopupBadge.Visibility = extensionAvailable ? Visibility.Visible : Visibility.Collapsed;
            ExtensionPopupVersion.Text = installed == null
                ? "当前未安装"
                : "当前版本：v" + installed.Version;

            var release = extensionUpdate ?? _store.ExtensionManifest?.Versions.FirstOrDefault(candidate =>
                candidate.Version == targetVersion);
            var notes = (showsBundled ? bundled?.Notes : null) ?? release?.Notes;
            var numberedNotes = string.Join("\n", (notes ?? Enumerable.Empty<string>())
                .Where(note => !string.IsNullOrWhiteSpace(note))
                .Select((note, index) => $"{index + 1}. {note.Trim()}"));
            if (numberedNotes.Length > 0)
                ExtensionPopupNotes.Text = numberedNotes;
            else if (showsBundled)
                ExtensionPopupNotes.Text = $"当前安装包内置 Yakit Browser Agent v{targetVersion}。";
            else if (release != null)
            {
                var published = DateTime.TryParse(release.PublishedAt, out var date)
                    ? date.ToLocalTime().ToString("yyyy/M/d HH:mm") : release.PublishedAt;
                var commit = string.IsNullOrWhiteSpace(release.Commit) ? "-"
                    : release.Commit.Substring(0, Math.Min(10, release.Commit.Length));
                ExtensionPopupNotes.Text = $"发布时间：{published}\n构建：{commit}";
            }
            else if (installed != null)
                ExtensionPopupNotes.Text = "当前版本暂无更新说明。";
            else
                ExtensionPopupNotes.Text = _store.ExtensionManifest == null
                    ? "打开更新通知后会同时检查浏览器插件版本。"
                    : "当前更新清单中没有可用的企业版扩展包。";

            var extensionBusy = _store.IsInstallingExtension;
            var showBundledStatus = showsBundled && !canInstallBundled && !extensionBusy;
            var canCheckExtension = _store.ExtensionManifest == null;
            ExtensionBundledLabel.Visibility = showBundledStatus ? Visibility.Visible : Visibility.Collapsed;
            ExtensionActionButton.Visibility = showBundledStatus ? Visibility.Collapsed : Visibility.Visible;
            if (extensionBusy) ExtensionActionButton.Content = $"更新中 {_store.ExtensionInstallPercent}%";
            else if (extensionAvailable) ExtensionActionButton.Content = installed == null ? "立即下载" : "立即更新";
            else if (canInstallBundled) ExtensionActionButton.Content = "安装内置版";
            else if (canCheckExtension) ExtensionActionButton.Content = "检查更新";
            else ExtensionActionButton.Content = installed == null ? "暂无可用版本" : "已是最新";
            ExtensionActionButton.IsEnabled = !extensionBusy && (canCheckExtension || canInstallBundled || extensionAvailable);
            ExtensionPopupProgress.Visibility = extensionBusy ? Visibility.Visible : Visibility.Collapsed;
            ExtensionPopupProgress.Value = _store.ExtensionInstallPercent;
            ExtensionPopupStatus.Text = !string.IsNullOrWhiteSpace(_store.ExtensionStatusMessage)
                ? _store.ExtensionStatusMessage
                : showsBundled ? "随 YTray 安装包提供"
                : _store.ExtensionManifest == null ? "尚未检查更新"
                : "更新清单：" + _store.ExtensionManifest.UpdatedAt;
        }

        private void InstancesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
            OnStorePropertyChanged(sender, new PropertyChangedEventArgs(nameof(InstanceStore.Instances)));

        private void RefreshSessionStatus()
        {
            _sessionExpiry.Stop();
            var actions = _store.RecentBrowserActions();
            var sessions = actions.GroupBy(a => a.ClientId).ToList();
            SessionBadge.Visibility = sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            NavMcpDot.Visibility = sessions.Count == 0 && _store.IsMcpAvailable ? Visibility.Visible : Visibility.Collapsed;
            if (sessions.Count == 0) return;
            McpCount.Text = $"{sessions.Count} 个会话";
            var deadline = sessions.Min(group => group.Max(a => a.Timestamp)).AddMinutes(1);
            _sessionExpiry.Interval = TimeSpan.FromMilliseconds(Math.Max(100, (deadline - DateTime.Now).TotalMilliseconds));
            _sessionExpiry.Start();
        }

        private void RefreshStatusBar()
        {
            var count = _store.RunningInstances.Count;
            StatusEnvironment.Text = $"{count} 个运行中";
            InstancesCount.Text = _store.Instances.Count.ToString();
            RunningCount.Text = count.ToString();
            SleepingCount.Text = (_store.Instances.Count - count).ToString();
            RefreshSessionStatus();
            NavSystemDot.Visibility = _store.SystemControl.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            var proxy = _store.Settings.PresetProxyServer;
            StatusProxy.Text = string.IsNullOrWhiteSpace(proxy) ? "未设代理" : proxy.Replace("http://", "").Replace("https://", "");
            NewButton.IsEnabled = !_store.IsLaunching;
            NewTitle.Text = _store.IsLaunching ? "正在启动…" : "新建身份";
            if (_lastError != _store.ErrorMessage)
            {
                _lastError = _store.ErrorMessage;
                if (!string.IsNullOrEmpty(_lastError)) Notify(_lastError!);
            }
        }

        private void Notify(string message) =>
            _feedback.Show(Notice, NoticeText, message, 4600);

        private void DismissNotice_Click(object sender, RoutedEventArgs e) => _feedback.Hide();

        private void VersionButton_Click(object sender, RoutedEventArgs e) => OpenUpdates();

        internal async void OpenUpdates()
        {
            if (UpdatePopup.IsOpen) return;
            UpdatePopup.IsOpen = true;
            RefreshUpdateControls();
            await System.Threading.Tasks.Task.WhenAll(
                _updater.CheckAsync(), _store.RefreshExtensionManifestAsync());
            RefreshUpdateControls();
        }

        private async void UpdateAction_Click(object sender, RoutedEventArgs e)
        {
            if (_updater.IsBusy) return;
            if (_updater.IsUpdateAvailable)
            {
                UpdatePopup.IsOpen = false;
                _updater.InstallUpdate();
            }
            else await _updater.CheckAsync();
        }

        private void DownloadUpdate_Click(object sender, RoutedEventArgs e) => _updater.OpenDownloads();

        private void OpenReleaseNotes_Click(object sender, RoutedEventArgs e) => _updater.OpenReleaseNotes();

        private void UpdateAutoCheck_Click(object sender, RoutedEventArgs e)
        {
            _store.Settings.CheckForAppUpdates = UpdateAutoCheck.IsChecked == true;
            _store.SaveSettings();
        }

        private async void ExtensionAction_Click(object sender, RoutedEventArgs e)
        {
            if (_store.IsInstallingExtension) return;
            if (_store.ExtensionManifest == null && !ExtensionInstaller.ShouldInstallBundledVersion(
                    ExtensionInstaller.BundledExtension?.Version, _store.ManagedExtension?.Version))
            {
                await _store.RefreshExtensionManifestAsync();
                if (!_store.IsExtensionUpdateAvailable) return;
            }
            await _store.InstallExtensionAsync();
        }

        private void Nav_Selected(object sender, RoutedEventArgs e)
        {
            if (_loaded && sender is ListBoxItem item) ShowPage(item);
        }

        private void ShowPage(ListBoxItem item)
        {
            var tag = (string)item.Tag;
            ToolbarTitle.Text = tag switch
            {
                "launch" or "plugins" or "environments" => "资源库",
                "mcp" or "system" or "activity" => "自动化",
                _ => AutomationProperties.GetName(item)
            };
            var key = tag is "running" or "sleeping" or "production" or "testing" ? "instances" : tag;
            if (!_pageCache.TryGetValue(key, out var page))
            {
                page = key switch
                {
                    "runtimes" => new RuntimePage(_store),
                    "environments" => new BrowserEnvironmentPage(_store),
                    "launch" => new ProxyLaunchPage(_store),
                    "plugins" => new PluginsPage(_store),
                    "mcp" => new McpPage(_store),
                    "system" => new SystemControlPage(_store),
                    "activity" => new ActivityPage(_store),
                    _ => new InstancesPage(_store)
                };
                _pageCache[key] = page;
            }
            if (page is ActivityPage activity) activity.Filter(null);
            if (page is InstancesPage identities) identities.SetFilter(tag);
            if (ContentFrame.Content != page) ContentFrame.Content = page;
        }

        public void NavigateTo(string tag)
        {
            if (!CloseSheet()) return;
            if (tag == "settings")
            {
                SettingsFrame.Content = new SettingsPage(_store, _launchAtLogin);
                ShowSheet(SettingsSheet);
                return;
            }
            var item = NavList.Items.OfType<ListBoxItem>().FirstOrDefault(i =>
                string.Equals(i.Tag as string, tag, StringComparison.OrdinalIgnoreCase)) ?? NavInstances;
            item.IsSelected = true;
        }

        internal void ShowActivity(BrowserInstance instance)
        {
            NavigateTo("activity");
            if (_pageCache.TryGetValue("activity", out var page) && page is ActivityPage activity) activity.Filter(instance);
        }

        private void ShowIdentities()
        {
            NavigateTo("instances");
            if (_pageCache.TryGetValue("instances", out var page) && page is InstancesPage identities)
                identities.SelectIdentity(_store.LaunchingInstanceID);
        }

        private void Login_Click(object sender, RoutedEventArgs e)
        {
            var enable = LoginSwitch.IsChecked == true;
            if (!enable) LoginSwitch.IsChecked = _launchAtLogin.IsEnabled;
            if (enable || WorkspaceDialog.ConfirmDisableStartup(this))
            {
                if (!_launchAtLogin.SetEnabled(enable)) Notify(_launchAtLogin.ErrorMessage ?? "开机启动设置失败");
            }
            LoginSwitch.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, _launchAtLogin.IsEnabled);
        }

        private IInputElement? _previousFocus;

        internal void ShowTools(McpService? service, Newtonsoft.Json.Linq.JArray[]? groups = null)
        {
            if (!CloseSheet()) return;
            var catalog = new ToolCatalogView(groups ?? ToolCatalogView.GetTools(_store), service);
            ToolsSheet.Child = catalog;
            ShowSheet(ToolsSheet);
            catalog.ToolSearch.Focus();
        }

        internal bool ShowConfirmation(Window dialog)
        {
            var visibility = Overlay.Visibility;
            var background = Scrim.Background;
            var layer = Panel.GetZIndex(Scrim);
            try
            {
                Overlay.Visibility = Visibility.Visible;
                Scrim.Background = (Brush)FindResource("WorkspaceScrim");
                Panel.SetZIndex(Scrim, 1);
                return dialog.ShowDialog() == true;
            }
            finally
            {
                Panel.SetZIndex(Scrim, layer);
                Scrim.Background = background;
                Overlay.Visibility = visibility;
            }
        }

        private void ShowSheet(Border sheet)
        {
            _previousFocus = Keyboard.FocusedElement;
            Overlay.Visibility = sheet.Visibility = Visibility.Visible;
            ContentFrame.IsEnabled = NavList.IsEnabled = false;
            Scrim.Background = sheet == CreateSheet ? Brushes.Transparent : (Brush)FindResource("WorkspaceScrim");
            sheet.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }

        internal bool CloseSheet()
        {
            if (Overlay.Visibility != Visibility.Visible) return true;
            if (SettingsFrame.Content is SettingsPage settings && !settings.Commit()) return false;
            UpdatePopup.IsOpen = false;
            SettingsFrame.Content = null;
            ToolsSheet.Child = null;
            ToolsSheet.Visibility = Commands.Visibility = CreateSheet.Visibility = SettingsSheet.Visibility = Overlay.Visibility = Visibility.Collapsed;
            ContentFrame.IsEnabled = NavList.IsEnabled = true;
            if (_previousFocus?.Focus() != true) SearchButton.Focus();
            _previousFocus = null;
            return true;
        }

        private void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => CloseSheet();
        private void Running_Click(object sender, RoutedEventArgs e) => NavigateTo("running");
        private void Proxy_Click(object sender, RoutedEventArgs e) => NavigateTo("launch");
        private void Search_Click(object sender, RoutedEventArgs e) => OpenCommands();
        private void New_Click(object sender, RoutedEventArgs e) => OpenNew();
        internal void OpenNew(bool fromTemplate = false)
        {
            if (_store.IsLaunching || !CloseSheet()) return;
            CreateView.Prepare(_store);
            ShowSheet(CreateSheet);
            CreateView.FocusInput(fromTemplate);
        }

        private void NewMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = (Button)sender };
            void Add(string title, Action action)
            {
                var entry = new MenuItem { Header = title };
                entry.Click += (_, __) => action();
                menu.Items.Add(entry);
            }
            Add("以直连启动", () => LaunchNow(false));
            Add("以预设代理启动", () => LaunchNow(true));
            Add("从模板新建…", () => OpenNew(true));
            Add("高级向导…", Wizard);
            menu.IsOpen = true;
        }

        private void Wizard()
        {
            if (new CustomLaunchWizard(_store) { Owner = this }.ShowDialog() == true) ShowIdentities();
        }

        private void LaunchNow(bool proxy)
        {
            if (_store.LaunchConfigured(proxy)) ShowIdentities();
        }

        private sealed class Choice
        {
            public string Name { get; }
            public string Hint { get; }
            public Brush Fill { get; }
            public Brush Ink { get; }
            public string Symbol { get; }
            public Action Run { get; }

            public Choice(string name, string hint, Action action, string? badge = null)
            {
                Name = name;
                Hint = hint;
                Run = action;
                Symbol = badge ?? "→";
                Fill = badge == null ? Brushes.Transparent : BrowserIdentityColor.Brush(badge);
                Ink = badge == null ? (Brush)Application.Current.FindResource("TextSecondaryBrush") : BrowserIdentityColor.Brush(badge, true);
            }
        }

        internal void OpenCommands()
        {
            if (!CloseSheet()) return;
            ShowSheet(Commands);
            Query.Clear();
            RefreshCommands();
            Query.Focus();
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) => RefreshCommands();

        private void RefreshCommands()
        {
            var query = Query.Text.Trim();
            bool Match(string? value) => value?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            var items = new List<Choice>();
            foreach (var instance in _store.Instances.OrderByDescending(i => i.Status == InstanceStatus.Running))
            {
                if (!Match(instance.Name) && !Match(instance.LastPageTitle) && !Match(instance.LastPageURL)
                    && !Match(instance.StartURL) && !Match(instance.DockBadge) && !Match(instance.RuntimeName) && instance.Tags?.Any(Match) != true) continue;
                items.Add(new Choice(instance.Name, instance.Status == InstanceStatus.Running ? "聚焦窗口" : "启动身份", () =>
                {
                    var current = _store.Instances.FirstOrDefault(i => i.Id == instance.Id);
                    if (current == null) return;
                    if (current.Status == InstanceStatus.Running) _store.Focus(current);
                    else _store.RestoreHistory(current);
                }, instance.DockBadge));
            }
            void Add(string name, string hint, Action action)
            {
                if (Match(name)) items.Add(new Choice(name, hint, action));
            }
            Add("新建身份", "Ctrl N", () => OpenNew());
            Add("以直连启动", "新身份", () => LaunchNow(false));
            Add("以预设代理启动", "新身份", () => LaunchNow(true));
            Add("高级向导", "自定义启动", Wizard);
            if (_store.Instances.Any(x => x.Status == InstanceStatus.Running))
                Add("停止全部运行中的身份", "需要确认", () =>
                {
                    var running = _store.Instances.Where(x => x.Status == InstanceStatus.Running).ToList();
                    if (running.Count == 0 || !WorkspaceDialog.Confirm(this, $"停止 {running.Count} 个运行中的身份？未保存的页面内容可能丢失。",
                        "全部停止", "全部停止")) return;
                    foreach (var instance in running) _store.Stop(instance);
                });
            foreach (var preset in _store.Settings.RecentProxyPresets)
                Add("切换预设代理 · " + (string.IsNullOrWhiteSpace(preset.Remark) ? preset.Server : preset.Remark), "网络", () => _store.SelectProxyPreset(preset));
            Add("复制运行中的 MCP 配置", "自动化", CopyMcp);
            Add("打开诊断日志", "诊断", () => StatusLogs_Click(this, new RoutedEventArgs()));
            Add("设置", "Ctrl ,", () => NavigateTo("settings"));
            foreach (var link in NavList.Items.OfType<ListBoxItem>().Where(i => i.Tag != null))
                Add(AutomationProperties.GetName(link), "前往", () => NavigateTo((string)link.Tag));
            Results.ItemsSource = items;
            Results.SelectedIndex = items.Count == 0 ? -1 : 0;
        }

        private async void CopyMcp()
        {
            var copied = await McpClipboard.TryCopyAsync(this, () => McpConfiguration.Combine(_store.IsMcpAvailable,
                _store.SystemControl.ConfigurationJSON, _store.BrowserUseConfiguration).Configuration);
            Notify(copied == true ? "已复制 MCP 配置" : copied == false ? McpClipboard.FailureMessage : "暂无运行中的 MCP 服务");
        }

        private void ExecuteChoice(Choice? choice)
        {
            if (choice != null && CloseSheet()) choice.Run();
        }

        private void HandleKeys(object sender, KeyEventArgs e)
        {
            if (Overlay.IsVisible)
            {
                if (e.Key == Key.Escape) e.Handled = CloseSheet();
                else if (Commands.IsVisible)
                {
                    if (e.Key == Key.Enter) ExecuteChoice(Results.SelectedItem as Choice);
                    else if ((e.Key == Key.Up || e.Key == Key.Down) && Results.Items.Count > 0)
                    {
                        var count = Results.Items.Count;
                        Results.SelectedIndex = (Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + count) % count;
                        Results.ScrollIntoView(Results.SelectedItem);
                    }
                    else return;
                    e.Handled = true;
                }
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            switch (e.Key)
            {
                case Key.K: OpenCommands(); break;
                case Key.N: OpenNew(); break;
                case Key.OemComma: NavigateTo("settings"); break;
                case Key.D0: NavActivity.IsSelected = true; break;
                case >= Key.D1 and <= Key.D9:
                    if (!SelectShortcut(e.Key - Key.D1)) return;
                    break;
                default: return;
            }
            e.Handled = true;
        }

        internal bool SelectShortcut(int index)
        {
            var item = NavList.Items.OfType<ListBoxItem>()
                .Where(i => i.Tag is string key && key != "production" && key != "testing" && i.Visibility == Visibility.Visible)
                .ElementAtOrDefault(index);
            if (item == null) return false;
            item.IsSelected = true;
            return true;
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Maximize_Click(object sender, RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void StatusSettings_Click(object sender, RoutedEventArgs e) => NavigateTo("settings");

        internal void StatusLogs_Click(object sender, RoutedEventArgs e)
        {
            if (DiagnosticLog.TryOpen(out var openedPath, out var error))
            {
                if (sender is Button button) button.ToolTip = "已打开\n" + openedPath;
                return;
            }
            WorkspaceDialog.Alert(null, error ?? "无法打开诊断日志。",
                "YTray 诊断日志");
        }
    }
}
