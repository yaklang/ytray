#nullable enable
using System;
using System.IO;
using System.Diagnostics;
using Forms = System.Windows.Forms;
using System.ComponentModel;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using System.Linq;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using YTray.Core;

namespace YTray.Views.Pages
{
    public partial class McpPage : Page
    {
        private readonly InstanceStore _store;
        private readonly DispatcherTimer _sessionsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private readonly TimedFeedback _feedback = new();
        private McpClient _client = McpClient.Cursor;
        private readonly JArray[] _tools;

        public McpPage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            EndpointText.Text = McpServer.Endpoint;
            ComputerEndpointText.Text = store.SystemControl.Endpoint;
            BrowserEndpointText.Text = store.BrowserUseEndpoint;
            _tools = ToolCatalogView.GetTools(store);
            WorkspaceLayout.Observe(this, layout =>
            {
                ActiveSummaryText.Visibility = layout.SinglePane ? Visibility.Collapsed : Visibility.Visible;
                Tiles.Columns = layout.Columns;
                WorkspaceLayout.ArrangeCards(ServiceCard, SessionCard, layout.Compact);
            });
            _sessionsTimer.Tick += (_, __) => RefreshSessions();
            Loaded += (_, __) => { _sessionsTimer.Start(); _store.PropertyChanged += Changed; _store.SystemControl.PropertyChanged += Changed; Refresh(); };
            Unloaded += (_, __) => { _sessionsTimer.Stop(); _store.PropertyChanged -= Changed; _store.SystemControl.PropertyChanged -= Changed; };
            Refresh();
        }

        private void Changed(object? sender, PropertyChangedEventArgs e)
        {
            Action refresh = e.PropertyName == nameof(InstanceStore.Activities) ? RefreshSessions : Refresh;
            if (Dispatcher.CheckAccess()) refresh();
            else Dispatcher.BeginInvoke(refresh);
        }

        private void RefreshSessions() => RefreshSessions(_store.RecentBrowserActions());

        internal void RefreshSessions(IEnumerable<Models.BrowserSession> actions)
        {
            var items = actions.GroupBy(a => a.ClientId).Select(group =>
            {
                var latest = group.First();
                var identity = _store.Instances.FirstOrDefault(i => i.Id == latest.InstanceId);
                if (identity == null) return null;
                var name = string.IsNullOrWhiteSpace(latest.ClientName) ? "MCP" : latest.ClientName!;
                return new { Initial = name.Substring(0, 1), Title = $"{name}  →  {identity.Name}", Identity = identity,
                    Detail = $"第 {latest.Step} 步  ·  {latest.Action}  ·  {latest.Timestamp:HH:mm:ss}" };
            }).Where(row => row != null).ToList();
            Sessions.ItemsSource = items;
            SessionTitle.Text = "活跃会话   " + items.Count;
            Today.Text = $"今日已记录 {_store.Activities.Count(x => x.Timestamp.Date == DateTime.Today && x.Category == Models.ActivityCategory.Browser && x.Source == Models.ActivitySource.Mcp)} 次浏览器操作";
            NoSessions.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Trace_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).Tag is Models.BrowserInstance identity && _store.Instances.Contains(identity))
                (Window.GetWindow(this) as ManagerView)?.ShowActivity(identity);
        }

        private void Refresh()
        {
            RefreshSessions();
            var ytrayOn = _store.IsMcpAvailable;
            var computerOn = _store.SystemControl.ConfigurationJSON != null;
            var browserOn = _store.BrowserUseConfiguration != null;
            ServiceToggle.IsChecked = ytrayOn;
            AutoStartToggle.IsChecked = _store.IsMcpAutoStartEnabled;
            ComputerToggle.IsChecked = computerOn;
            BrowserToggle.IsChecked = browserOn;

            var activeCount = (ytrayOn ? 1 : 0) + (computerOn ? 1 : 0) + (browserOn ? 1 : 0);
            ActiveSummaryText.Text = $"{activeCount} / 3 项服务运行中";
            CopyConfigButton.IsEnabled = ytrayOn;
            CopyComputerButton.IsEnabled = computerOn;
            CopyBrowserButton.IsEnabled = browserOn;
            CopyCombinedButton.IsEnabled = activeCount > 0;
            CopyCombinedLabel.Text = activeCount > 0 ? $"复制 {activeCount} 个 MCP 配置" : "复制 MCP 配置";
            var cards = new[] { ServiceTile, BrowserTile, ComputerTile };
            var texts = new[] { ServiceStatus, BrowserStatus, ComputerStatus };
            var states = new[] { ytrayOn, browserOn, computerOn };
            for (var i = 0; i < cards.Length; i++)
            {
                cards[i].SetResourceReference(Border.BorderBrushProperty, states[i] ? "SuccessBrush" : "HairlineBrush");
                texts[i].Text = (states[i] ? "●  已开启" : "●  已关闭") + $"  ·  {_tools[i].Count} 个工具";
                texts[i].SetResourceReference(TextBlock.ForegroundProperty, states[i] ? "StatusInkBrush" : "TextSecondaryBrush");
            }
            ServiceStatus.ToolTip = _store.McpStatusMessage;
            ComputerStatus.ToolTip = _store.SystemControl.StatusText;
            RefreshConfig();
        }

        private string? ClientFormat(string? configuration, bool preview = false) =>
            configuration == null ? null : McpConfiguration.ForClient(configuration, _client, preview);

        private string? Configuration(bool preview)
        {
            var config = McpConfiguration.Combine(_store.IsMcpAvailable, _store.SystemControl.ConfigurationJSON,
                _store.BrowserUseConfiguration).Configuration;
            return ClientFormat(config, preview);
        }

        private void RefreshConfig()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var config = _client switch
            {
                McpClient.VSCode => @".vscode\mcp.json",
                McpClient.Cursor => Path.Combine(home, @".cursor\mcp.json"),
                McpClient.CodexCli => Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"), "config.toml"),
                McpClient.ClaudeDesktop => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Claude\claude_desktop_config.json"),
                _ => null
            };
            ConfigPath.Text = config == null ? "打开客户端的 MCP 配置" :
                (_client == McpClient.VSCode ? "工作区目录下的 " : "") + config;
            OpenConfig.Tag = config;
            OpenConfig.Visibility = config == null ? Visibility.Collapsed : Visibility.Visible;
            ClientHint.Text = _client == McpClient.ClaudeDesktop
                ? "2  复制 HTTP 连接信息。仅支持本地 stdio 的客户端需另配适配器。"
                : "2  复制并合并以下服务，保留已有配置。";
            var preview = Configuration(true);
            CopyClient.IsEnabled = preview != null;
            var text = preview ?? "请先在上方开启需要接入的服务。";
            if (ConfigTextBox.Text != text) ConfigTextBox.Text = text;
            ConnectionHint.Text = "3  保存后重载客户端，检查工具列表。预览已隐藏凭据。复制的配置包含完整授权信息，请仅导入可信客户端。";
        }

        private void OpenConfig_Click(object sender, RoutedEventArgs e)
        {
            if (OpenConfig.Tag is not string path) return;
            try
            {
                if (!Path.IsPathRooted(path))
                {
                    using var picker = new Forms.FolderBrowserDialog { Description = "选择 VS Code 工作区", ShowNewFolderButton = false };
                    if (picker.ShowDialog() != Forms.DialogResult.OK) return;
                    path = Path.Combine(picker.SelectedPath, path);
                    ConfigPath.Text = path;
                }
                var directory = Path.GetDirectoryName(path);
                if (!Directory.Exists(directory))
                {
                    ShowFeedback("配置目录尚未创建，请先初始化客户端。");
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? "/select,\"" + path + "\"" : "\"" + directory + "\"") { UseShellExecute = false });
            }
            catch (Exception error) { ShowFeedback(error.Message); }
        }

        private void Client_Click(object sender, RoutedEventArgs e)
        {
            _client = (McpClient)((RadioButton)sender).Tag;
            RefreshConfig();
        }

        private async void CopyClient_Click(object sender, RoutedEventArgs e) =>
            await CopyAsync(() => Configuration(false), "✓ 连接配置已复制");

        private void ToolGroup_Click(object sender, RoutedEventArgs e)
        {
            var service = ((Button)sender).Tag as McpService?;
            var owner = Window.GetWindow(this);
            if (owner is ManagerView manager) manager.ShowTools(service, _tools);
        }

        private void Activity_Click(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as ManagerView)?.NavigateTo("activity");

        private void ShowFeedback(string message) =>
            _feedback.Show(CopyFeedbackBorder, CopyFeedback, message, 2800);

        private void ServiceToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (ServiceToggle.IsChecked == true) _store.StartMcpService();
            else _store.StopMcpService();
            Refresh();
        }

        private void AutoStartToggle_Changed(object sender, RoutedEventArgs e)
        {
            _store.SetMcpAutoStart(AutoStartToggle.IsChecked == true);
        }

        private async void ComputerToggle_Click(object sender, RoutedEventArgs e)
        {
            ComputerToggle.IsEnabled = false;
            try { await _store.SetComputerControlEnabledAsync(ComputerToggle.IsChecked == true); }
            catch (Exception error) { ShowFeedback(error.Message); }
            finally { ComputerToggle.IsEnabled = true; Refresh(); }
        }

        private async Task CopyAsync(Func<string?> readConfiguration, string message)
        {
            if (await McpClipboard.TryCopyAsync(this, readConfiguration) is bool copied)
                ShowFeedback(copied ? message : McpClipboard.FailureMessage);
        }

        private async void CopyConfig_Click(object sender, RoutedEventArgs e) => await CopyAsync(() => _store.IsMcpAvailable ? ClientFormat(McpConfiguration.YTray) : null, "✓ YTray MCP 配置已复制");
        private async void CopyEndpoint_Click(object sender, RoutedEventArgs e) => await CopyAsync(() => (((Button)sender).Tag as McpService?) switch
            {
                McpService.Browser => _store.BrowserUseEndpoint, McpService.Computer => _store.SystemControl.Endpoint, _ => McpServer.Endpoint
            }, "✓ MCP 地址已复制");
        private async void CopyComputer_Click(object sender, RoutedEventArgs e) => await CopyAsync(() => ClientFormat(_store.SystemControl.ConfigurationJSON), "✓ 电脑控制 MCP 配置已复制");
        private async void CopyBrowser_Click(object sender, RoutedEventArgs e) => await CopyAsync(() => ClientFormat(_store.BrowserUseConfiguration), "✓ 浏览器控制 MCP 配置已复制");

        private void BrowserToggle_Click(object sender, RoutedEventArgs e)
        {
            try { _store.SetBrowserUseEnabled(BrowserToggle.IsChecked == true); }
            catch (Exception error) { ShowFeedback(error.Message); }
            finally { Refresh(); }
        }

        private async void CopyCombined_Click(object sender, RoutedEventArgs e)
        {
            var count = 0;
            if (await McpClipboard.TryCopyAsync(this, () =>
            {
                var export = McpConfiguration.Combine(_store.IsMcpAvailable,
                    _store.SystemControl.ConfigurationJSON, _store.BrowserUseConfiguration);
                count = export.Count;
                return ClientFormat(export.Configuration);
            }) is bool copied)
                ShowFeedback(copied ? $"✓ 已复制 {count} 个 MCP 配置" : McpClipboard.FailureMessage);
        }

        private void ComputerSettings_Click(object sender, RoutedEventArgs e)
        {
            (Window.GetWindow(this) as ManagerView)?.NavigateTo("system");
        }
    }
}
