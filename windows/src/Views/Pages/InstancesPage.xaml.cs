#nullable enable
using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using YTray.Core;
using YTray.Models;

namespace YTray.Views.Pages
{
    public partial class InstancesPage : Page
    {
        private readonly InstanceStore _store;
        private bool _subscribed;
        private bool _refreshScheduled;
        private bool _activityRefreshScheduled;
        private readonly TimedFeedback _feedback = new();
        private string? _signature;
        private bool _pushed;
        private string? _tagFilter;
        private DateTime _lastPageRead;
        private int _tabsRequest;
        private int _exitRequest;
        private BrowserInstancePresentation? _selected;
        private string _filter = "instances";
        private readonly FormUpdate _selection = new();
        private WorkspaceLayout _layout;
        private readonly DispatcherTimer _detailTimer;
        private bool _selectedRunning;
        private bool _readingEngine;
        private bool _changingEngine;
        private bool _hasActiveEngineTask;

        public InstancesPage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            _detailTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _detailTimer.Tick += async (_, __) =>
            {
                if (Window.GetWindow(this)?.IsActive != true || !IsEnabled) return;
                var active = new System.Collections.Generic.HashSet<Guid>(_store.RecentBrowserActions().Select(a => a.InstanceId));
                foreach (var row in Identities.Items.Cast<BrowserInstancePresentation>().Where(r => r.IsRunning))
                {
                    row.RefreshTime();
                    row.RecentMcp = active.Contains(row.Instance.Id);
                }
                if (_selected == null || !Inspector.IsVisible) return;
                UpdateTimeAndAgent(_selected);
                if (PagesTab.IsChecked == true) await RefreshPagesAsync(_selected);
                else if (OverviewTab.IsChecked == true && _selected.IsRunning)
                {
                    _store.RefreshVisiblePreview(_selected.Instance);
                    if (DateTime.Now - _lastPageRead >= TimeSpan.FromSeconds(10)) await RefreshPagesAsync(_selected);
                }
                else if (ArgumentsTab.IsChecked == true) await RefreshEngineStatusAsync();
            };
            WorkspaceLayout.Observe(Inspector, layout =>
            {
                var compact = layout.CompactHeader;
                IsolationHint.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                Grid.SetColumnSpan(IdentityTitle, compact ? 2 : 1);
                Grid.SetRow(StateChips, compact ? 1 : 0);
                Grid.SetColumn(StateChips, compact ? 0 : 1);
                Grid.SetColumnSpan(StateChips, compact ? 2 : 1);
                StateChips.Margin = compact ? new Thickness(0,3,0,0) : new Thickness(8,0,0,0);
                FocusText.Visibility = layout.IconsOnly ? Visibility.Collapsed : Visibility.Visible;
            });
            WorkspaceLayout.Observe(this, layout => { _layout = layout; LayoutPanes(); RefreshPreview(); });
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            Refresh();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_subscribed)
            {
                _store.PropertyChanged += OnStorePropertyChanged;
                InstanceThumbnailImageSource.ImageLoaded += OnThumbnailImageLoaded;
                _subscribed = true;
            }
            Refresh();
            RefreshActivity();
            if (_selected != null) UpdateTab();
            _detailTimer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _detailTimer.Stop();
            if (!_subscribed) return;
            _store.PropertyChanged -= OnStorePropertyChanged;
            InstanceThumbnailImageSource.ImageLoaded -= OnThumbnailImageLoaded;
            _subscribed = false;
        }

        private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(InstanceStore.Activities))
            {
                ScheduleRefresh();
                return;
            }
            if (_activityRefreshScheduled || !IsLoaded) return;
            _activityRefreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _activityRefreshScheduled = false;
                if (IsLoaded) RefreshActivity();
            }), DispatcherPriority.Background);
        }

        private void RefreshActivity()
        {
            var active = new System.Collections.Generic.HashSet<Guid>(_store.RecentBrowserActions().Select(x => x.InstanceId));
            foreach (var row in Identities.Items.Cast<BrowserInstancePresentation>())
                row.RecentMcp = active.Contains(row.Instance.Id);
            if (_selected == null) return;
            UpdateRecentActivity(_selected.Instance);
            UpdateTimeAndAgent(_selected);
        }

        private void UpdateRecentActivity(BrowserInstance instance)
        {
            RecentActivity.ItemsSource = _store.Activities.Where(a => a.InstanceId == instance.Id).Take(2).ToList();
            ActivityPlaceholder.Visibility = RecentActivity.HasItems ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnThumbnailImageLoaded(object? sender, EventArgs e)
        {
            if (IsLoaded) RefreshPreview();
        }

        private void RefreshPreview()
        {
            if (_selected == null || !Inspector.IsVisible || OverviewTab.IsChecked != true) return;
            var instance = _selected.Instance;
            var image = InstanceThumbnailImageSource.FromFile(instance.ThumbnailPath);
            DetailThumbnail.Source = image;
            DetailPreviewEmpty.Visibility = image == null && _selected.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            RestoreOverlay.Visibility = _selected.IsRunning ? Visibility.Collapsed : Visibility.Visible;
            RestoreOverlay.IsEnabled = RestoreDetailButton.IsEnabled;
            DetailThumbnail.Opacity = _selected.IsRunning ? 1 : 0.55;
            UpdateTimeAndAgent(_selected);
            DetailPreviewMessage.Text = !_selected.IsRunning ? "暂无保存的画面"
                : instance.PreviewError ?? (InstanceThumbnailImageSource.IsLoading(instance.ThumbnailPath)
                    ? "正在加载页面预览…" : "等待页面预览");
        }

        private static string Age(DateTime timestamp)
        {
            var elapsed = DateTime.Now - timestamp;
            if (elapsed.TotalSeconds < 1) return "刚刚";
            if (elapsed.TotalMinutes < 1) return $"{(int)elapsed.TotalSeconds} 秒前";
            if (elapsed.TotalHours < 1) return $"{(int)elapsed.TotalMinutes} 分钟前";
            if (elapsed.TotalDays < 1) return $"{(int)elapsed.TotalHours} 小时前";
            return timestamp.ToString("MM-dd HH:mm");
        }

        private void UpdateTimeAndAgent(BrowserInstancePresentation row)
        {
            var instance = row.Instance;
            var updated = instance.ThumbnailUpdatedAt;
            PreviewTime.Text = updated.HasValue && DetailThumbnail.Source != null ? Age(updated.Value) + "更新" : "";
            FreshDot.Visibility = row.IsRunning && PreviewTime.Text.Length > 0 && updated > DateTime.Now.AddSeconds(-10)
                ? Visibility.Visible : Visibility.Collapsed;
            ProcessLabel.Text = row.IsRunning ? $"PID {row.ProcessID} · {row.Duration}" : row.StateTitle;
            var action = _store.RecentBrowserActions().FirstOrDefault(a => a.InstanceId == instance.Id);
            AgentBanner.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
            if (action == null) return;
            AgentTitle.Text = action.ClientName + " 最近通过 MCP 操作了此身份";
            AgentDetail.Text = $"最近动作  {action.Action} · {Age(action.Timestamp)} · 已执行 {action.Step} 步";
        }

        private void ScheduleRefresh()
        {
            if (_refreshScheduled || !IsLoaded) return;
            _refreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _refreshScheduled = false;
                if (IsLoaded) Refresh();
            }), DispatcherPriority.Background);
        }

        internal void SetFilter(string filter)
        {
            if (_filter != filter) SearchBox.Clear();
            _filter = filter;
            _tagFilter = filter switch { "production" => "生产", "testing" => "测试", _ => null };
            UpdateFilterIcon();
            _pushed = false;
            _signature = null;
            Refresh();
        }

        internal void SelectIdentity(Guid? id)
        {
            SearchBox.Clear();
            _signature = null;
            Refresh();
            var item = Identities.Items.Cast<BrowserInstancePresentation>().FirstOrDefault(row => row.Instance.Id == id);
            if (item == null) return;
            Identities.SelectedItem = item;
            Identities.ScrollIntoView(item);
            PushDetail();
        }

        private void LayoutPanes()
        {
            var small = _layout.SinglePane;
            var listOnly = small && (!_pushed || _selected == null);
            ListPane.Visibility = small && !listOnly ? Visibility.Collapsed : Visibility.Visible;
            ListWidth.Width = listOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(small ? 0 : _layout.Wide ? 340 : 300);
            Grid.SetColumnSpan(ListPane, listOnly ? 2 : 1);
            Inspector.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
            BackButton.Visibility = small ? Visibility.Visible : Visibility.Collapsed;
            var stacked = !small && !_layout.Wide;
            MetadataWidth.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(Metadata, stacked ? 0 : 1);
            Grid.SetRow(Metadata, stacked ? 1 : 0);
            Metadata.Margin = stacked ? new Thickness(0,12,0,0) : new Thickness(12,0,0,0);
        }

        private void Refresh()
        {
            var signature = InstanceSignature(_store.Instances);
            if (_signature == signature)
            {
                if (_selected != null) RestoreDetailButton.IsEnabled = !_store.IsLaunching;
                RefreshPreview();
                return;
            }
            _signature = signature;
            var query = SearchBox.Text.Trim();
            bool Match(string? s) => s?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            var rows = _store.Instances
                .Where(i => _filter switch
                {
                    "running" => i.Status == InstanceStatus.Running,
                    "sleeping" => i.Status != InstanceStatus.Running,
                    _ => true
                })
                .Where(i => _tagFilter == null || i.Tags?.Contains(_tagFilter) == true)
                .Where(i => Match(i.Name) || Match(i.LastPageTitle) || Match(i.LastPageURL) || Match(i.StartURL) || Match(i.DockBadge) || Match(i.RuntimeName) || i.Tags?.Any(Match) == true)
                .OrderByDescending(i => i.Status == InstanceStatus.Running)
                .Select(i => new BrowserInstancePresentation(i, _store.RuntimeFor(i), listOnly: true)).ToList();
            foreach (var action in _store.RecentBrowserActions())
            {
                var row = rows.FirstOrDefault(x => x.Instance.Id == action.InstanceId);
                if (row != null) row.RecentMcp = true;
            }
            var candidate = rows.FirstOrDefault(r => r.Instance.Id == _selected?.Instance.Id) ?? rows.FirstOrDefault();
            var view = new ListCollectionView(rows);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(BrowserInstancePresentation.Status)));
            _selection.Run(() =>
            {
                Identities.ItemsSource = view;
                Identities.SelectedItem = candidate;
            });
            var empty = _store.Instances.Count == 0;
            ListEmpty.Text = empty ? "尚未创建身份" : "没有符合条件的身份";
            ListEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = empty ? "创建第一个身份" : "没有匹配的身份";
            EmptyHint.Text = !empty && _tagFilter != null ? $"在身份概览的「标签」中添加「{_tagFilter}」" : empty ? "点击右上角「新建身份」或按 Ctrl + N" : "试试其他关键词或切换到全部身份";
            SetSelected(candidate);
        }

        private static string InstanceSignature(System.Collections.Generic.IEnumerable<BrowserInstance> instances) =>
            string.Join("|", instances.Select(i => string.Join("~",
                i.Id, i.Status, i.Name, i.LastPageTitle, i.LastPageURL, i.DockBadge,
                i.NextProxyId, i.Tags == null ? "" : string.Join(",", i.Tags),
                i.ProcessID, i.DebugPort, i.AppUserModelId, i.IsCapturing, i.IsStopping)));

        private void Search_Changed(object sender, TextChangedEventArgs e)
        {
            if (SearchPlaceholder == null) return;
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            _signature = null;
            if (IsLoaded) Refresh();
        }

        private void InstanceSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_selection.Active) SetSelected(Identities.SelectedItem as BrowserInstancePresentation);
        }

        private void Row_Click(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(Identities, e.OriginalSource as DependencyObject) is ListBoxItem) PushDetail();
        }

        private void Row_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) PushDetail();
        }

        private void PushDetail()
        {
            _pushed = true;
            LayoutPanes();
            UpdateTab();
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            _pushed = false;
            LayoutPanes();
            Identities.Focus();
        }

        private void SetSelected(BrowserInstancePresentation? row)
        {
            var changed = !ReferenceEquals(_selected?.Instance, row?.Instance) || _selectedRunning != (row?.IsRunning == true);
            _selectedRunning = row?.IsRunning == true;
            _selected = row;
            DetailContent.DataContext = row;
            DetailContent.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
            DetailEmptyState.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
            if (changed)
            {
                RenamePanel.Visibility = Visibility.Collapsed;
                _lastPageRead = DateTime.MinValue;
                PagesTab.Content = "标签页";
                ++_tabsRequest;
                ++_exitRequest;
                ExitButton.IsEnabled = row?.Instance.SettingsSnapshot != null && row.Instance.Mode != LaunchMode.Isolated;
                ExitLabel.Text = ExitButton.IsEnabled ? "检测出口 ›" : "默认网络";
                ExitButton.ToolTip = ExitButton.IsEnabled
                    ? "按此身份的启动配置访问 IP.SB 查询出口，不使用下次启动的设置"
                    : "无法确定此身份的网络路径";
            }
            LayoutPanes();
            if (row == null) { _pushed = false; return; }

            var running = row.IsRunning;
            var instance = row.Instance;
            FocusDetailButton.Visibility = CaptureDetailButton.Visibility = StopDetailButton.Visibility =
                running ? Visibility.Visible : Visibility.Collapsed;
            RestoreDetailButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            RestoreDetailButton.IsEnabled = !_store.IsLaunching;
            CaptureDetailButton.IsEnabled = row.CanCapture;
            StopDetailButton.IsEnabled = FocusDetailButton.IsEnabled = row.CanStop;
            PreviewHeading.Text = running ? "实时预览" : "最后画面";
            RunBadge.SetResourceReference(Border.BackgroundProperty, running ? "SuccessPaleBrush" : "SurfaceMutedBrush");
            StateText.SetResourceReference(TextBlock.ForegroundProperty, running ? "StatusInkBrush" : "TextSecondaryBrush");
            RouteBadge.SetResourceReference(Border.BackgroundProperty, row.UsesProxy ? "UpdatePaleBrush" : "SurfaceMutedBrush");
            RouteText.SetResourceReference(TextBlock.ForegroundProperty, row.UsesProxy ? "UpdateTextBrush" : "TextSecondaryBrush");
            PluginsTab.Content = "插件 " + (instance.PluginIDs?.Count ?? 0);
            TagsButton.Content = instance.Tags?.Count > 0 ? string.Join(" · ", instance.Tags) : "＋ 添加标签";
            DebugAddress.Text = running ? row.DebugAddress : "未连接";
            CopyDebug.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            UpdateRecentActivity(instance);
            DetailProxy.Text = row.IsDirect ? "无代理" : row.NetworkAddress;
            ProxyNode.Visibility = ProxyArrow.Visibility = !row.IsDirect ? Visibility.Visible : Visibility.Collapsed;
            var direct = ProxyNode.Visibility == Visibility.Collapsed;
            DirectLabel.Visibility = direct ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(ExitArrow, direct ? 1 : 3);
            Grid.SetColumnSpan(ExitArrow, direct ? 3 : 1);
            var snapshot = instance.SettingsSnapshot;
            var latency = running && row.UsesProxy && snapshot != null
                ? _store.ReportFor(snapshot)?.Details.FirstOrDefault(x => x.IsSuccess) : null;
            ProxyTiming.Text = latency == null ? "" : $"{latency.ElapsedMilliseconds} ms";
            ProxyTiming.ToolTip = latency == null ? null : "上次代理检测 · " + latency.Target;
            UpdateNetwork(row);
            UpdateTimeAndAgent(row);
            EngineConnectionActions.Visibility = running && !_store.CanManageBrowserEngine(instance) ? Visibility.Collapsed : Visibility.Visible;
            ApplyEngineButton.Content = running ? "应用" : "接入并启动";
            if (changed)
            {
                NextFlags.Text = instance.NextFlags ?? instance.SettingsSnapshot?.AdditionalFlags ?? "";
                _hasActiveEngineTask = false;
                var saved = instance.SettingsSnapshot?.EngineTarget;
                EnginePicker.Configure(saved?.Mode == "auto" ? null : saved, allowAuto: false);
                EngineConnectionStatus.Text = instance.EngineTargetSummary;
            }
            UpdateTab();
        }

        private void Tab_Checked(object sender, RoutedEventArgs e) => UpdateTab();

        private void UpdateTab()
        {
            var row = _selected;
            if (row == null) return;
            Overview.Visibility = OverviewTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            Extra.Visibility = Overview.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            EngineCard.Visibility = ArgumentsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            FlagOverrides.Visibility = ArgumentsTab.IsChecked == true && row.Instance.Mode != LaunchMode.Isolated ? Visibility.Visible : Visibility.Collapsed;
            PluginChoices.Visibility = PluginsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ExtraRows.ItemsSource = null;
            ExtraText.Text = "";
            if (OverviewTab.IsChecked == true)
            {
                RefreshPreview();
                if (DateTime.Now - _lastPageRead >= TimeSpan.FromSeconds(10)) _ = RefreshPagesAsync(row);
            }
            if (PagesTab.IsChecked == true)
            {
                ExtraText.Text = row.IsRunning ? "正在读取标签页…" : "上次打开\n" + row.PageUrl;
                if (row.IsRunning) _ = RefreshPagesAsync(row);
            }
            else if (PluginsTab.IsChecked == true)
            {
                var instance = row.Instance;
                PluginChoices.ItemsSource = _store.Plugins.Select(plugin =>
                {
                    var loaded = instance.PluginIDs.Contains(plugin.Id);
                    var next = (instance.NextPluginIDs ?? instance.PluginIDs).Contains(plugin.Id) && plugin.Enabled;
                    return new
                    {
                        Plugin = plugin, Icon = PluginIconSource.FromPlugin(plugin), Next = next,
                        CanChange = instance.Mode != LaunchMode.Isolated && plugin.Enabled,
                        State = !plugin.Enabled ? "插件库已停用" : loaded != next ? next ? "下次加载" : "下次停用" :
                            loaded ? row.IsRunning ? "已加载" : "上次加载" : "未加载"
                    };
                }).ToList();
                ExtraText.Text = instance.Mode == LaunchMode.Isolated ? "隔离启动不加载插件" : _store.Plugins.Count == 0
                    ? "插件库为空" : "仅影响此身份，下次启动时生效。";
            }
            else if (ArgumentsTab.IsChecked == true)
            {
                var settings = row.Instance.SettingsSnapshot;
                ExtraRows.ItemsSource = new[]
                {
                    new { Title = "起始地址", Detail = row.Instance.StartURL },
                    new { Title = "环境模板", Detail = settings?.Environment?.Name ?? "默认设置" },
                    new { Title = "应用标识", Detail = row.AppUserModelIdText },
                    new { Title = "附加启动参数", Detail = string.IsNullOrWhiteSpace(settings?.AdditionalFlags) ? "无" : settings!.AdditionalFlags! }
                };
                if (row.IsRunning) _ = RefreshEngineStatusAsync();
            }
            ExtraText.Visibility = ExtraText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task RefreshPagesAsync(BrowserInstancePresentation row)
        {
            if (!row.IsRunning || !Inspector.IsVisible || !_store.MaintenanceEnabled) return;
            _lastPageRead = DateTime.Now;
            var request = ++_tabsRequest;
            var pages = await ScreenshotService.OpenPagesAsync(row.DebugPort);
            if (request != _tabsRequest || !ReferenceEquals(_selected?.Instance, row.Instance) || !row.IsRunning) return;
            PagesTab.Content = pages == null ? "标签页" : $"标签页 {pages.Count}";
            if (PagesTab.IsChecked != true) return;
            ExtraRows.ItemsSource = pages?.Select(p => new TabRow(row.Instance, p)).ToList();
            ExtraText.Text = pages == null ? "暂时无法读取标签页" : pages.Count == 0 ? "暂无标签页" : "";
            ExtraText.Visibility = ExtraText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateFilterIcon()
        {
            Filters.SetResourceReference(ForegroundProperty, _tagFilter == null ? "TextSecondaryBrush" : "AccentFillBrush");
            Filters.ToolTip = _tagFilter == null ? "筛选标签" : "标签 · " + _tagFilter;
        }

        private void Filters_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = Filters };
            foreach (var (route, label) in new[] { ("instances", (string?)null), ("production", "生产"), ("testing", "测试") })
            {
                var option = new MenuItem { Header = label ?? "全部标签", IsChecked = label == _tagFilter };
                option.Click += (_, __) =>
                {
                    if (_filter is "production" or "testing")
                    {
                        (Window.GetWindow(this) as ManagerView)?.NavigateTo(route);
                        return;
                    }
                    _tagFilter = label;
                    UpdateFilterIcon();
                    _signature = null;
                    Refresh();
                };
                menu.Items.Add(option);
            }
            menu.IsOpen = true;
        }

        private void Tags_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var instance = _selected.Instance;
            var menu = new ContextMenu { PlacementTarget = TagsButton };
            foreach (var label in new[] { "生产", "测试" })
            {
                var option = new MenuItem { Header = label, IsChecked = instance.Tags?.Contains(label) == true };
                option.Click += (_, __) => _store.ToggleIdentityTag(instance, label);
                menu.Items.Add(option);
            }
            menu.IsOpen = true;
        }

        private void Activity_Click(object sender, RoutedEventArgs e)
        {
            if (_selected != null) (Window.GetWindow(this) as ManagerView)?.ShowActivity(_selected.Instance);
        }

        private void Clean_Click(object sender, RoutedEventArgs e)
        {
            var visible = Identities.Items.Cast<BrowserInstancePresentation>().Where(x => !x.IsRunning).ToArray();
            if (!WorkspaceDialog.Confirm(Window.GetWindow(this), $"移除列表中 {visible.Length} 个休眠身份的记录和缩略图？用户目录将保留。",
                "清理休眠身份", "清理记录")) return;
            foreach (var row in visible) _store.RemoveHistory(row.Instance);
        }

        private async void Exit_Click(object sender, RoutedEventArgs e)
        {
            if (_selected?.Instance.SettingsSnapshot is not LaunchSettings snapshot || _selected.Instance.Mode == LaunchMode.Isolated) return;
            var request = ++_exitRequest;
            ExitButton.IsEnabled = false;
            ExitLabel.Text = "查询中…";
            try
            {
                var result = await _store.CheckExitAsync(snapshot);
                if (request != _exitRequest) return;
                ExitLabel.Text = result.ExitAddress ?? "重新检测 ›";
                ExitButton.ToolTip = result.Message + "\n按启动配置查询 · 点击重新访问 IP.SB";
                ShowActionFeedback(result.Message, !result.IsSuccess);
            }
            catch (Exception error)
            {
                if (request != _exitRequest) return;
                ExitLabel.Text = "重新检测 ›";
                ShowActionFeedback(error.Message, true);
            }
            finally { if (request == _exitRequest) ExitButton.IsEnabled = true; }
        }

        private void UpdateNetwork(BrowserInstancePresentation row)
        {
            var next = row.Instance.NextProxyId;
            var proxy = next.HasValue ? next != Guid.Empty : row.UsesProxy;
            ProxyChoice.IsChecked = proxy;
            DirectChoice.IsChecked = !proxy;
            var environment = row.Instance.SettingsSnapshot?.Environment;
            RouteSwitch.IsEnabled = row.Instance.Mode != LaunchMode.Isolated && (environment == null || environment.Network == BrowserEnvironmentNetwork.LaunchChoice);
            var preset = _store.Settings.RecentProxyPresets.FirstOrDefault(x => x.Id == next);
            NetworkHint.Text = !RouteSwitch.IsEnabled ? "由启动配置指定" : !next.HasValue ? "" :
                "下次启动 · " + (proxy ? preset?.Server ?? "代理已移除" : "直连");
            NetworkHint.ToolTip = NetworkHint.Text;
            ProxyChoice.ToolTip = "下次启动使用 " + (row.UsesProxy ? row.NetworkAddress : preset?.Server ?? _store.Settings.PresetProxyServer);
            DirectChoice.ToolTip = "下次启动不使用代理";
        }

        private void Network_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var row = _selected;
            if (sender == ProxyChoice && _store.Settings.RecentProxyPresets.Count > 0)
            {
                var menu = new ContextMenu { PlacementTarget = ProxyChoice };
                foreach (var preset in _store.Settings.RecentProxyPresets)
                {
                    var item = new MenuItem { Header = (preset.Remark + "  " + preset.Server).Trim() };
                    item.Click += (_, __) =>
                    {
                        if (!_store.SetNextNetwork(row.Instance, true, preset.Id))
                            ShowActionFeedback("所选代理已不可用，请重新选择。", true);
                        UpdateNetwork(row);
                    };
                    menu.Items.Add(item);
                }
                UpdateNetwork(row);
                menu.IsOpen = true;
                return;
            }
            if (!_store.SetNextNetwork(row.Instance, sender == ProxyChoice))
                ShowActionFeedback("请先在「网络与代理」中配置有效的 HTTP 代理", true);
            UpdateNetwork(row);
        }

        private void More_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var row = _selected;
            var menu = new ContextMenu { PlacementTarget = MoreButton };
            void Add(string title, Action action)
            {
                var item = new MenuItem { Header = title };
                item.Click += (_, __) => action();
                menu.Items.Add(item);
            }
            Add("接入应用…", () => ArgumentsTab.IsChecked = true);
            Add("打开用户目录", () => _store.RevealProfile(row.Instance));
            if (row.IsRunning) Add("复制调试地址", () => CopyAddress(row.DebugAddress));
            else
            {
                Add("重命名", () =>
                {
                    DraftName.Text = row.Name;
                    RenamePanel.Visibility = Visibility.Visible;
                    DraftName.Focus();
                    DraftName.SelectAll();
                });
                Add("移除身份记录…", () =>
                {
                    if (WorkspaceDialog.Confirm(Window.GetWindow(this), $"移除「{row.Name}」的记录与缩略图？用户目录将保留。", "移除身份记录", "移除记录"))
                        _store.RemoveHistory(row.Instance);
                });
                if (_store.HistoryInstances.Count > 1)
                    Add("移除全部休眠身份…", () =>
                    {
                        if (WorkspaceDialog.Confirm(Window.GetWindow(this), "移除全部休眠身份的记录与缩略图？用户目录将保留。", "移除全部休眠身份", "全部移除"))
                            _store.RemoveAllHistory();
                    });
            }
            menu.IsOpen = true;
        }

        private void CopyDebug_Click(object sender, RoutedEventArgs e)
        {
            if (_selected?.IsRunning == true) CopyAddress(_selected.DebugAddress);
        }

        private async void CopyAddress(string address)
        {
            var ok = await McpClipboard.TryCopyAsync(this, () => address) == true;
            ShowActionFeedback(ok ? "已复制调试地址" : McpClipboard.FailureMessage, !ok);
        }

        private void CancelRename_Click(object sender, RoutedEventArgs e) => RenamePanel.Visibility = Visibility.Collapsed;
        private void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null || string.IsNullOrWhiteSpace(DraftName.Text)) return;
            _store.RenameHistory(_selected.Instance, DraftName.Text);
            RenamePanel.Visibility = Visibility.Collapsed;
            Refresh();
        }

        private void RoundedPreview_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!(sender is FrameworkElement preview) || preview.ActualWidth <= 0 || preview.ActualHeight <= 0) return;
            preview.Clip = new RectangleGeometry(
                new Rect(0, 0, preview.ActualWidth, preview.ActualHeight), 7, 7);
        }

        private void FocusDetail_Click(object sender, RoutedEventArgs e) { if (_selected != null) _store.Focus(_selected.Instance); }
        private void PluginChoice_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null || sender is not System.Windows.Controls.Primitives.ToggleButton button || button.Tag is not Guid id) return;
            _store.SetNextPlugin(_selected.Instance, id, button.IsChecked == true);
            UpdateTab();
        }

        private void SaveFlags_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var valid = _store.SetNextFlags(_selected.Instance, NextFlags.Text);
            ShowActionFeedback(valid ? "参数已保存，下次启动此身份时生效。" : "参数须以 -- 开头，请移除由 YTray 管理的参数。", !valid);
        }

        private void ResetFlags_Click(object sender, RoutedEventArgs e)
        {
            NextFlags.Text = _selected?.Instance.SettingsSnapshot?.AdditionalFlags ?? "";
            SaveFlags_Click(sender, e);
        }

        private sealed class TabRow
        {
            public BrowserInstance Instance { get; }
            public string Title { get; }
            public string Detail { get; }
            public string? Id { get; }

            public TabRow(BrowserInstance instance, ScreenshotService.PageState page)
            {
                Instance = instance;
                Title = string.IsNullOrWhiteSpace(page.Title) ? "未命名页面" : page.Title;
                Detail = page.URL;
                Id = page.TargetId;
            }
        }

        private async void ActivatePage_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).DataContext is not TabRow tab || tab.Id == null || tab.Instance != _selected?.Instance || !_selected.IsRunning) return;
            try
            {
                await ScreenshotService.ActivatePageAsync(_store.ResolveBrowserUseDebugPort(tab.Instance.Id), tab.Id);
                if (_selected?.Instance == tab.Instance && _selected.IsRunning) _store.Focus(tab.Instance);
            }
            catch (Exception ex) { ShowActionFeedback("无法切换标签页 · " + ex.Message, true); }
        }

        private async void CaptureDetail_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_selected == null) return;
                var tab = ((Button)sender).DataContext as TabRow;
                if (sender != CaptureDetailButton && (tab?.Id == null || tab.Instance != _selected.Instance)) return;
                ShowActionFeedback("正在截取页面…", false, keepVisible: true);
                var output = await _store.CaptureAsync(_selected.Instance, tab?.Id);
                ShowActionFeedback(output == null ? (_store.ErrorMessage ?? "截图失败") : "截图已保存 · " + output, output == null);
            }
            catch (Exception ex)
            {
                CrashGuard.Record("instances-detail-capture", ex);
                ShowActionFeedback("截图失败 · " + ex.Message, true);
            }
        }
        private void RevealDetail_Click(object sender, RoutedEventArgs e) { if (_selected != null) _store.RevealProfile(_selected.Instance); }
        private async void StopDetail_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_selected == null) return;
                var instance = _selected.Instance;
                ShowActionFeedback($"正在停止 {instance.Name}…", false, keepVisible: true);
                var stopped = await _store.StopAsync(instance);
                ShowActionFeedback(stopped ? $"{instance.Name} 已休眠" : (_store.ErrorMessage ?? "停止失败"), !stopped);
            }
            catch (Exception ex)
            {
                CrashGuard.Record("instances-detail-stop", ex);
                ShowActionFeedback("停止失败 · " + ex.Message, true);
            }
        }
        private void RestoreDetail_Click(object sender, RoutedEventArgs e) { if (_selected != null) _store.RestoreHistory(_selected.Instance); }
        private async Task RefreshEngineStatusAsync()
        {
            var instance = _selected?.Instance;
            if (instance == null || _readingEngine || _changingEngine || !_store.CanManageBrowserEngine(instance)) return;
            var selected = instance.SettingsSnapshot?.EngineTarget;
            if (selected?.Mode == "none" || selected?.Mode == "auto")
            {
                EngineConnectionStatus.Text = instance.EngineTargetSummary;
                return;
            }
            _readingEngine = true;
            try
            {
                var result = await _store.BrowserEngineConnectionAsync(instance);
                if (_selected?.Instance != instance || _changingEngine) return;
                var status = result["status"];
                var pairing = result["pairing"];
                var state = (string?)status?["state"];
                _hasActiveEngineTask = !string.IsNullOrEmpty((string?)status?["taskId"]);
                var name = selected?.DisplayName ?? "原有连接设置";
                EngineConnectionStatus.Text = state == "connected" ? "已接入 " + name
                    : (string?)pairing?["state"] == "pending" ? "请在 " + name + " 中确认配对"
                    : state == "connecting" ? "正在连接 " + name
                    : (string?)status?["message"] ?? instance.EngineTargetSummary;
            }
            catch (Exception error)
            {
                if (_selected?.Instance == instance && !_changingEngine) EngineConnectionStatus.Text = error.Message;
            }
            finally { _readingEngine = false; }
        }

        private async void ApplyEngine_Click(object sender, RoutedEventArgs e)
        {
            if (_selected?.Instance is not BrowserInstance instance || EnginePicker.Target is not BrowserEngineTarget target || _changingEngine) return;
            if (instance.Status != InstanceStatus.Running)
            {
                _store.RestoreHistory(instance, target);
                return;
            }
            if (_hasActiveEngineTask && !WorkspaceDialog.Confirm(Window.GetWindow(this), "切换将结束此浏览器在原应用中的连接任务。",
                "切换接入应用", "切换应用")) return;
            _changingEngine = true;
            ApplyEngineButton.IsEnabled = false;
            try
            {
                await _store.BrowserEngineConnectionAsync(instance, target);
                if (_selected?.Instance == instance) EngineConnectionStatus.Text = target.Mode == "none" ? "仅浏览器" : "正在连接 " + target.DisplayName;
            }
            catch (Exception error)
            {
                if (_selected?.Instance == instance) EngineConnectionStatus.Text = error.Message;
            }
            finally
            {
                _changingEngine = false;
                ApplyEngineButton.IsEnabled = true;
            }
        }
        private void ShowActionFeedback(string text, bool isError, bool keepVisible = false) =>
            _feedback.Show(ActionFeedbackBorder, ActionFeedbackText, text, keepVisible ? 0 : 3200,
                isError ? "DangerBrush" : "TextSecondaryBrush");
    }
}
