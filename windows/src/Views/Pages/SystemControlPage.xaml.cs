#nullable enable
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using YTray.Native;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using YTray.Core;
using YTray.Core.SystemControl;

namespace YTray.Views.Pages
{
    public partial class SystemControlPage : Page
    {
        private readonly SystemControlController _controller;
        private readonly InstanceStore _store;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private bool _showToken;
        private int _checkVersion;
        private bool _repairing;
        private bool _refreshingAuthorization;
        private string _error = "";

        public SystemControlPage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            _controller = store.SystemControl;
            _timer.Tick += (_, __) => RefreshTrace();
            WorkspaceLayout.Observe(this, layout => Cards.Columns = layout.SinglePane ? 1 : 2);
            Loaded += (_, __) => { _controller.PropertyChanged += Changed; _timer.Start(); Refresh(); CheckReadiness(); };
            Unloaded += (_, __) => { _controller.PropertyChanged -= Changed; _timer.Stop(); _checkVersion++; _showToken = false; Credential.Text = ""; };
            EndpointText.Text = _controller.Endpoint;
            Refresh();
        }

        private void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (Dispatcher.CheckAccess()) Refresh();
            else Dispatcher.BeginInvoke(new Action(Refresh));
        }

        private void Refresh()
        {
            var enabled = _controller.IsEnabled;
            StatusText.Text = _controller.StatusText;
            StateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, enabled ? "SuccessBrush" : "TextTertiaryBrush");
            HeroIconBadge.SetResourceReference(Border.BackgroundProperty, enabled ? "SuccessPaleBrush" : "BrandPaleBrush");
            HeroIconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, enabled ? "SuccessBrush" : "BrandOrangeBrush");

            StatusDetailText.Text = enabled
                ? "已导入的 MCP 配置在重新开启电脑控制、重启 YTray 或解锁桌面后可以继续使用。"
                : "关闭期间暂停 MCP 接入。开启后允许操作当前桌面的应用，并沿用已有授权。";

            ToggleControlButton.Content = enabled ? "关闭电脑控制" : "授权开启";
            ToggleControlButton.Style = (Style)FindResource(enabled ? "ControlDangerButton" : "ControlPrimaryButton");
            ToggleControlButton.IsEnabled = !_repairing;

            CopyConfigButton.IsEnabled = !_refreshingAuthorization && _controller.ConfigurationJSON != null;
            RefreshAuthorizationButton.IsEnabled = !_repairing && !_refreshingAuthorization;
            ShowBanner.IsChecked = _store.Settings.ShowControlBanner;
            RepairButton.IsEnabled = !_repairing && !_refreshingAuthorization;

            ElevationBadgeText.Text = _controller.IsElevated ? "管理员权限已就绪" : "标准用户会话";
            ElevationDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, _controller.IsElevated ? "SuccessBrush" : "BrandOrangeBrush");
            PermissionText.Text = _controller.IsElevated ? "可操作提权窗口。" : "仅在操作管理员窗口受限时修复，需 UAC 确认。";
            var token = _controller.ActiveToken;
            if (token == null || _refreshingAuthorization) _showToken = false;
            CopyToken.IsEnabled = RevealToken.IsEnabled = token != null && !_refreshingAuthorization;
            RevealToken.Content = _showToken ? "隐藏" : "显示";
            Credential.Text = token == null ? "服务尚未开启" : _showToken ? token :
                token.Length > 10 ? token.Substring(0, 4) + "••••••••" + token.Substring(token.Length - 4) : "••••••••";
            Hero.SetResourceReference(Border.BorderBrushProperty, enabled ? "SuccessBrush" : "HairlineBrush");
            RefreshTrace();

            var err = _error.Length == 0 ? _controller.LastError : _error;
            ErrorText.Text = err;
            ErrorBorder.Visibility = err.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RefreshTrace()
        {
            var calls = _controller.Trace.Recent().OrderByDescending(x => x.StartedAt).ToArray();
            Duration.Text = _controller.EnabledAt is DateTime since ? (DateTime.Now - since).ToString(@"hh\:mm\:ss") : "—";
            OperationCount.Text = calls.Count(x => x.StartedAt.LocalDateTime.Date == DateTime.Today).ToString();
            LastCall.Text = calls.FirstOrDefault()?.StartedAt.LocalDateTime.ToString("HH:mm:ss") ?? "—";
            NoCalls.Visibility = calls.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            Recent.ItemsSource = calls.Take(5).Select(x => new
            {
                Time = x.StartedAt.LocalDateTime.ToString("HH:mm:ss"), x.Label,
                Status = x.Status switch { "completed" => x.ClientName, "failed" => "失败", "cancelled" => "已取消", _ => "执行中" }
            });
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) { Refresh(); CheckReadiness(); }
        private void Mcp_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is ManagerView manager) manager.NavigateTo("mcp");
        }

        private async void Toggle_Click(object sender, RoutedEventArgs e)
        {
            _error = "";
            FeedbackBorder.Visibility = Visibility.Collapsed;
            try { await _store.SetComputerControlEnabledAsync(!_controller.IsEnabled); }
            catch (Exception error) { _error = error.Message; }
            Refresh();
        }

        private async void CopyConfig_Click(object sender, RoutedEventArgs e)
        {
            if (await McpClipboard.TryCopyAsync(this, () => _controller.ConfigurationJSON) is not bool copied) return;
            _error = copied ? "" : McpClipboard.FailureMessage;
            FeedbackText.Text = "✓ MCP 配置已复制，导入客户端时请保留 Authorization 请求头。";
            FeedbackBorder.Visibility = copied ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        }

        private async void RefreshAuthorization_Click(object sender, RoutedEventArgs e)
        {
            if (!WorkspaceDialog.Confirm(Window.GetWindow(this), "刷新后旧配置立即失效。若服务已开启，将把含令牌的新配置复制到剪贴板。",
                "刷新电脑控制授权", "刷新授权")) return;

            _refreshingAuthorization = true;
            _error = "";
            FeedbackBorder.Visibility = Visibility.Collapsed;
            Refresh();
            try {
                _showToken = false;
                await _controller.RefreshAuthorizationAsync();
                var copied = await McpClipboard.TryCopyAsync(this, () => _controller.ConfigurationJSON);
                FeedbackText.Text = copied == true ? "已刷新授权并复制新配置，请更新客户端。" :
                    copied == false ? "已刷新授权，复制失败。请重试复制配置。" : "授权已刷新。开启电脑控制后可复制新配置。";
                FeedbackBorder.Visibility = Visibility.Visible;
            } catch (Exception error) { _error = error.Message; }
            finally { _refreshingAuthorization = false; Refresh(); }
        }

        private void Tools_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is ManagerView manager) manager.ShowTools(YTray.Core.McpService.Computer);
        }

        private void InspectApps_Click(object sender, RoutedEventArgs e) =>
            ControlInspectorWindow.ShowFor(_controller, Window.GetWindow(this));

        private void ShowBanner_Click(object sender, RoutedEventArgs e)
        {
            _store.Settings.ShowControlBanner = _controller.ShowControlBanner = ShowBanner.IsChecked == true;
            _store.SaveSettings();
        }

        private void RevealToken_Click(object sender, RoutedEventArgs e) { _showToken = !_showToken; Refresh(); }

        private async void CopyToken_Click(object sender, RoutedEventArgs e)
        {
            var copied = await McpClipboard.TryCopyAsync(this, () => _controller.ActiveToken);
            FeedbackText.Text = copied == true ? "访问令牌已复制，仅限可信客户端使用。" : "未能复制令牌，请确认服务已开启。";
            FeedbackBorder.Visibility = Visibility.Visible;
        }

        private void CheckReadiness()
        {
            var version = ++_checkVersion;
            CrashGuard.Observe(CheckReadinessAsync(version), "control-readiness");
        }

        private async Task CheckReadinessAsync(int version)
        {
            var checks = new (string Title, Action Probe)[]
            {
                ("UI 自动化", () => { _ = System.Windows.Automation.AutomationElement.RootElement.Current.ControlType; }),
                ("屏幕截图", () =>
                {
                    WindowsControlTarget.RequireDesktop();
                    using var sample = new System.Drawing.Bitmap(1, 1);
                    using var graphics = System.Drawing.Graphics.FromImage(sample);
                    graphics.CopyFromScreen(0, 0, 0, 0, sample.Size);
                }),
                ("输入与锁屏", WindowsControlTarget.RequireDesktop)
            };
            Readiness.ItemsSource = checks.Select(x => new { x.Title, State = "检查中…" });
            var rows = await Task.WhenAll(checks.Select(async item =>
            {
                var probe = Task.Run(() =>
                {
                    try { item.Probe(); return "已就绪"; }
                    catch (Exception error) { return error.Message; }
                });
                var state = await Task.WhenAny(probe, Task.Delay(3000)) == probe ? await probe : "检查超时";
                return new { item.Title, State = state };
            }));
            if (version == _checkVersion && IsLoaded) Readiness.ItemsSource = rows;
        }

        private void Trace_Click(object sender, RoutedEventArgs e) =>
            ControlTraceWindow.ShowFor(_controller, Window.GetWindow(this));

        private async void Repair_Click(object sender, RoutedEventArgs e)
        {
            _repairing = true;
            _error = "";
            Refresh();
            try { await _store.RepairComputerControlAsync(); }
            catch (Exception error) { _error = error.Message; }
            finally { _repairing = false; Refresh(); }
        }
    }
}
