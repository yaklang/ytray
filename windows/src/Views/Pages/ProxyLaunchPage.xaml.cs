#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using YTray.Core;
using YTray.Models;

namespace YTray.Views.Pages
{
    public partial class ProxyLaunchPage : Page
    {
        private readonly InstanceStore _store;
        private ProxyPreset? _selected;
        private readonly FormUpdate _update = new();
        private bool _dirty, _checking;
        private int _revision;
        private string _password => PasswordInput.Visibility == Visibility.Visible ? PasswordInput.Password : PasswordRevealBox.Text;
        private LaunchSettings Settings => _store.Settings;

        public ProxyLaunchPage(InstanceStore store)
        {
            _store = store;
            InitializeComponent();
            foreach (var box in new[] { HostBox, PortBox, UsernameBox, RemarkBox, PasswordRevealBox })
                box.TextChanged += (_, __) => Changed();
            CheckTargetBox.TextChanged += (_, __) => Changed(false);
            CheckTargetBox.LostKeyboardFocus += (_, __) =>
            {
                if (_update.Active) return;
                try { SaveTarget(); } catch (Exception error) { Feedback.Text = error.Message; }
            };
            PasswordInput.PasswordChanged += (_, __) => Changed();
            DataObject.AddPastingHandler(HostBox, PasteHost);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control || !Editor.IsVisible ||
                    Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is PasswordBox) return;
                Paste_Click(this, e);
                e.Handled = true;
            };
            WorkspaceLayout.Observe(this, layout =>
            {
                Rail.Width = new GridLength(layout.Wide ? 310 : 248);
                Library.Visibility = layout.SinglePane ? Visibility.Collapsed : Visibility.Visible;
                CompactLibrary.Visibility = layout.SinglePane ? Visibility.Visible : Visibility.Collapsed;
                WorkspaceLayout.ShowDetails(Details, layout.SinglePane);
            });
            Loaded += (_, __) =>
            {
                _store.PropertyChanged += StoreChanged;
                if (_dirty) Refresh();
                else SelectPreset(Settings.NewIdentityProxy);
            };
            Unloaded += (_, __) =>
            {
                _store.PropertyChanged -= StoreChanged;
                HidePassword();
            };
        }

        private void StoreChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(InstanceStore.Settings) && !_update.Active) Refresh();
        }

        private bool IsDefault(ProxyPreset? proxy) => proxy == null
            ? Settings.NewIdentityNetwork == IdentityNetwork.Direct
            : Settings.NewIdentityProxy?.Id == proxy.Id;
        private IEnumerable<BrowserInstance> Users(ProxyPreset? preset) => _store.Instances.Where(i => preset == null
            ? string.IsNullOrWhiteSpace(i.SettingsSnapshot?.ProxyServer)
            : string.Equals(i.SettingsSnapshot?.ProxyServer, preset.Server, StringComparison.OrdinalIgnoreCase)
                && i.SettingsSnapshot?.ProxyUsername == preset.Username);
        private Brush BrushFor(string key) => (Brush)FindResource(key + "Brush");
        private static string TitleOf(ProxyPreset value) => string.IsNullOrWhiteSpace(value.Remark) ? value.Server : value.Remark;

        private void Refresh()
        {
            _update.Run(() =>
            {
                var recent = Settings.RecentProxyPresets;
                DefaultDirect.IsChecked = Settings.NewIdentityNetwork == IdentityNetwork.Direct;
                DefaultProxy.IsChecked = Settings.NewIdentityNetwork == IdentityNetwork.Proxy;
                DefaultAsk.IsChecked = Settings.NewIdentityNetwork == IdentityNetwork.Ask;
                var proxyMode = Settings.NewIdentityNetwork == IdentityNetwork.Proxy;
                DefaultProxyList.ItemsSource = recent.ToList();
                DefaultProxyList.SelectedValue = Settings.NewIdentityProxyId;
                DefaultProxyList.Visibility = proxyMode ? Visibility.Visible : Visibility.Collapsed;
                DefaultNote.Visibility = proxyMode ? Visibility.Collapsed : Visibility.Visible;
                DefaultNote.Text = Settings.NewIdentityNetwork == IdentityNetwork.Ask ? "新建时选择直连或具体代理。" : "新建时可改用代理。";
                DirectMark.Visibility = IsDefault(null) ? Visibility.Visible : Visibility.Collapsed;
                CompactDirect.Content = IsDefault(null) ? "直连 · 默认" : "直连";
                Rtc.IsChecked = Settings.RestrictWebRTC;
                RtcStatus.Text = Settings.RestrictWebRTC ? "已开启" : "未开启";
                CheckAll.IsEnabled = recent.Count > 0 && !_checking;
                CheckButton.IsEnabled = !_checking;
                HealthBars.Children.Clear();
                var good = 0;
                var failed = 0;
                var rows = recent.Select(proxy =>
                {
                    var result = _store.ReportFor(proxy);
                    var ok = result?.Details.FirstOrDefault(x => x.IsSuccess);
                    var color = ok != null ? "StatusInk" : result != null ? "Danger" : "TextTertiary";
                    if (ok != null) good++; else if (result != null) failed++;
                    HealthBars.Children.Add(new Border { Width = 15, Height = 6, CornerRadius = new CornerRadius(3),
                        Margin = new Thickness(1), Background = BrushFor(color), ToolTip = TitleOf(proxy) });
                    var https = proxy.Server.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
                    var users = Users(proxy).Count();
                    var address = proxy.Server.Contains("://") ? proxy.Server.Substring(proxy.Server.IndexOf("://", StringComparison.Ordinal) + 3) : proxy.Server;
                    var named = !string.IsNullOrWhiteSpace(proxy.Remark);
                    return new
                    {
                        proxy.Id, Title = named ? proxy.Remark : address,
                        AddressVisibility = named ? Visibility.Visible : Visibility.Collapsed,
                        CompactTitle = proxy.MenuTitle + (IsDefault(proxy) ? " · 默认" : ""),
                        DefaultVisibility = IsDefault(proxy) ? Visibility.Visible : Visibility.Collapsed,
                        Address = address,
                        Kind = https ? "HTTPS" : "HTTP", Hue = BrushFor(https ? "SuccessPale" : "BrandPale"),
                        Ink = BrushFor(https ? "StatusInk" : "AccentFill"),
                        Usage = users > 0 ? $"{users} 个身份" : "未使用", StatusColor = BrushFor(color),
                        Status = ok != null ? $"● {ok.ElapsedMilliseconds} ms" : result == null ? "未检测" : "● 失败"
                    };
                }).ToList();
                var query = Search.Text.Trim();
                Placeholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                RecentProxyList.SelectedValuePath = "Id";
                RecentProxyList.ItemsSource = rows.Where(x => (x.Title + x.Address).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                RecentProxyList.SelectedValue = _selected?.Id;
                SavedCount.Text = $"代理  ·  {recent.Count}";
                DirectUsage.Text = $"{Users(null).Count()} 个身份";
                Healthy.Text = $"{good} / {recent.Count} 可用";
                HealthNote.Text = _checking ? "检测中…" : $"{failed} 个失败 · {recent.Count - good - failed} 个未检测";
                var direct = _selected == null;
                var draft = !direct && !recent.Contains(_selected!);
                MakeDefault.Visibility = IsDefault(_selected) ? Visibility.Collapsed : Visibility.Visible;
                MakeDefault.Content = _dirty ? "保存并设为默认" : "设为默认";
                Launch.IsEnabled = !_dirty && !draft;
                Launch.Content = direct ? "▷  以直连启动" : "▷  用此代理启动";
                Launch.ToolTip = _store.DefaultRuntime?.DisplayTitle ?? "使用默认浏览器";
                Save.IsEnabled = Discard.IsEnabled = _dirty;
                Direct.SetResourceReference(BackgroundProperty, direct ? "BrandPaleBrush" : "SurfaceBrush");
            });
        }

        private void SelectPreset(ProxyPreset? proxy)
        {
            _update.Run(() =>
            {
                _revision++;
                _selected = proxy;
                _dirty = proxy != null && !Settings.RecentProxyPresets.Contains(proxy);
                Editor.Visibility = proxy == null ? Visibility.Collapsed : Visibility.Visible;
                Discard.Visibility = Save.Visibility = Editor.Visibility;
                TitleText.Text = "直连";
                TitleText.Visibility = proxy == null ? Visibility.Visible : Visibility.Collapsed;
                RemarkBox.Visibility = CopyAddress.Visibility = Editor.Visibility;
                AddressText.Text = proxy == null ? "不使用代理" : _dirty ? "填写下方连接信息" : proxy.Server;
                var references = Users(proxy).Select(x => x.Name).ToArray();
                var templates = _store.BrowserEnvironments.Where(e => proxy == null ? e.Network == BrowserEnvironmentNetwork.Direct :
                    e.ProxyPresetId == proxy.Id).Select(e => e.Name).ToArray();
                Usage.Children.Clear();
                AddUsage("身份", references, "BrandPaleBrush", "AccentFillBrush");
                AddUsage("模板", templates, "SuccessPaleBrush", "StatusInkBrush");
                _usageSummary = "身份    " + (references.Length == 0 ? "暂无" : string.Join("  ·  ", references)) +
                    "\n模板    " + (templates.Length == 0 ? "暂无" : string.Join("  ·  ", templates));
                if (proxy != null) Fill(proxy);
                else { Kind.Text = "直连"; HidePassword(); PasswordInput.Clear(); }
                CheckTargetBox.Text = Settings.PresetProxyCheckTarget;
                Feedback.Text = _dirty ? "尚未保存" : "";
            });
            Changed(false);
            if (proxy != null && _store.ReportFor(proxy) is ProxyCheckReport result) ShowResult(result);
            Refresh();
            Body.ScrollToHome();
        }

        private void Fill(ProxyPreset proxy)
        {
            ProxyEndpoint? address = null;
            if (!string.IsNullOrEmpty(proxy.Server))
            {
                try { address = HTTPProxyAddress.Split(proxy.Server); }
                catch (Exception error) when (error is UriFormatException || error is YTrayException)
                {
                    AddressText.Text = "原代理地址无效，请重新填写";
                }
            }
            Https.IsChecked = address?.Scheme == ProxyScheme.Https;
            Http.IsChecked = Https.IsChecked != true;
            HostBox.Text = address?.Host ?? "";
            PortBox.Text = address?.Port.ToString() ?? "8080";
            RemarkBox.Text = proxy.Remark;
            Auth.IsChecked = proxy.Username.Length > 0 || proxy.Password.Length > 0;
            UsernameBox.Text = proxy.Username;
            HidePassword();
            PasswordInput.Password = proxy.Password;
        }

        private void Changed(bool dirty = true)
        {
            if (_update.Active) return;
            ++_revision;
            if (dirty)
            {
                _dirty = true;
                MakeDefault.IsEnabled = true;
                MakeDefault.Content = "保存并设为默认";
                Launch.IsEnabled = false;
                Save.IsEnabled = Discard.IsEnabled = true;
                Feedback.Text = "有未保存的更改";
            }
            if (_selected != null) Kind.Text = Https.IsChecked == true ? "HTTPS" : "HTTP";
            Credentials.Visibility = Auth.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            TargetHint.Visibility = string.IsNullOrEmpty(CheckTargetBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ProxyStatus.Text = "点击「检测连接」通过代理发送 HEAD 请求，不下载网页正文。";
            FailureBanner.Visibility = Visibility.Collapsed;
            StageNote.Text = ExitResult.Text = "";
            StageNote.Visibility = ExitResult.Visibility = CopyExit.Visibility = Visibility.Collapsed;
            CopyExit.Tag = null;
            ExitButton.IsEnabled = true;
            ExitNote.Text = "点击后" + (_selected == null ? "直连" : "通过当前输入的代理") + "访问 IP.SB，查询 IP、地区和运营商。";
            Results.ItemsSource = null;
            Stages.Children.Clear();
        }

        private bool CanLeave() => !_dirty || WorkspaceDialog.Confirm(Window.GetWindow(this), "放弃未保存的更改？", "切换网络", "放弃更改");
        private void Selected_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_update.Active || RecentProxyList.SelectedValue is not Guid id || id == _selected?.Id) return;
            if (!CanLeave()) { Refresh(); return; }
            SelectPreset(Settings.RecentProxyPresets.First(x => x.Id == id));
        }
        private void Direct_Click(object sender, RoutedEventArgs e) { if (CanLeave()) SelectPreset(null); }
        private void Search_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) Refresh(); }
        private void Input_Click(object sender, RoutedEventArgs e) { if (Auth.IsChecked != true) HidePassword(); Changed(); }
        private void Add_Click(object sender, RoutedEventArgs e)
        {
            if (!CanLeave()) return;
            SelectPreset(new ProxyPreset());
            HostBox.Focus();
        }
        private void Discard_Click(object sender, RoutedEventArgs e) =>
            SelectPreset(Settings.RecentProxyPresets.FirstOrDefault(x => x.Id == _selected?.Id) ?? Settings.RecentProxyPresets.FirstOrDefault());

        private ProxyPreset Draft()
        {
            if (!int.TryParse(PortBox.Text, out var port) || port < 1 || port > 65535)
                throw new InvalidOperationException("代理端口应为 1–65535");
            var host = HostBox.Text.Trim();
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains(":"))
                throw new InvalidOperationException("请输入有效的主机名或 IPv4 地址");
            var server = HTTPProxyAddress.Build(Https.IsChecked == true ? ProxyScheme.Https : ProxyScheme.Http, host, port);
            var auth = Auth.IsChecked == true;
            return new ProxyPreset(server, RemarkBox.Text.Trim(), auth ? UsernameBox.Text.Trim() : "", auth ? _password : "") { Id = _selected!.Id };
        }

        private string _usageSummary = "";
        private void AddUsage(string label, string[] names, string background, string ink)
        {
            foreach (var name in names.DefaultIfEmpty("暂无"))
            {
                var text = new TextBlock { Text = label + " · " + name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 };
                text.SetResourceReference(TextBlock.ForegroundProperty, ink);
                var tag = new Border { Child = text, Style = (Style)FindResource("WorkspaceChip"), Margin = new Thickness(0,0,6,6) };
                tag.SetResourceReference(Border.BackgroundProperty, background);
                Usage.Children.Add(tag);
            }
        }

        private void SaveTarget()
        {
            var target = CheckTargetBox.Text.Trim();
            if (target == Settings.PresetProxyCheckTarget) return;
            _store.SetCheckTarget(target);
            _store.SaveSettings();
            Refresh();
        }

        private async void CopyAddress_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var address = Draft().Server;
                var copied = await McpClipboard.TryCopyAsync(this, () => address);
                Feedback.Text = copied == true ? "代理地址已复制" : "复制失败，请重试";
            }
            catch (Exception error) { Feedback.Text = error.Message; }
        }

        private void Save_Click(object sender, RoutedEventArgs e) => SaveDraft(false);

        private void SaveDraft(bool makeDefault)
        {
            try
            {
                var draft = Draft();
                var target = CheckTargetBox.Text.Trim();
                _store.SaveProxyPreset(draft, target);
                if (makeDefault) _store.SetNewIdentityNetwork(IdentityNetwork.Proxy, draft.Id);
                Search.Clear();
                SelectPreset(draft);
                Feedback.Text = makeDefault ? "已保存并设为默认" : "代理已保存";
            }
            catch (Exception error) { Feedback.Text = error.Message; }
        }

        private void Default_Click(object sender, RoutedEventArgs e)
        {
            var mode = (IdentityNetwork)((RadioButton)sender).Tag;
            var proxy = mode == IdentityNetwork.Proxy
                ? Settings.NewIdentityProxy ?? Settings.RecentProxyPresets.FirstOrDefault(p => p.Id == _selected?.Id)
                    ?? Settings.RecentProxyPresets.FirstOrDefault() ?? AddProxyDialog.ShowFor(this, _store)
                : null;
            if (mode == IdentityNetwork.Proxy && proxy == null) { Refresh(); return; }
            ApplyDefault(mode, proxy);
        }

        private void DefaultProxy_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_update.Active && DefaultProxyList.SelectedItem is ProxyPreset proxy)
                ApplyDefault(IdentityNetwork.Proxy, proxy);
        }

        private void ApplyDefault(IdentityNetwork mode, ProxyPreset? proxy)
        {
            try
            {
                _store.SetNewIdentityNetwork(mode, proxy?.Id);
                if (!_dirty && mode != IdentityNetwork.Ask) { SelectPreset(proxy); return; }
            }
            catch (Exception error) { Feedback.Text = error.Message; }
            Refresh();
        }

        private void Rtc_Click(object sender, RoutedEventArgs e)
        {
            Settings.RestrictWebRTC = Rtc.IsChecked == true;
            _store.SaveSettings();
            Refresh();
        }
        private void MakeDefault_Click(object sender, RoutedEventArgs e)
        {
            if (_dirty) { SaveDraft(true); return; }
            ApplyDefault(_selected == null ? IdentityNetwork.Direct : IdentityNetwork.Proxy, _selected);
        }
        private void ChooseRuntime_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = (Button)sender };
            foreach (var runtime in _store.Runtimes)
            {
                var item = new MenuItem
                {
                    Header = runtime.DisplayTitle + " · " + runtime.VersionLabel,
                    Icon = new Image { Source = BrowserIconSource.ForRuntime(runtime), Width = 16, Height = 16 }
                };
                item.Click += (_, __) => LaunchWith(runtime);
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
            {
                var add = new MenuItem { Header = "添加浏览器…" };
                add.Click += (_, __) => (Window.GetWindow(this) as ManagerView)?.NavigateTo("runtimes");
                menu.Items.Add(add);
            }
            menu.IsOpen = true;
        }

        private void Launch_Click(object sender, RoutedEventArgs e) => LaunchWith(_store.DefaultRuntime);

        private void LaunchWith(BrowserRuntime? runtime)
        {
            var config = _store.QuickLaunchConfiguration(_selected != null, _selected);
            if (config == null) return;
            if (runtime != null) config.DefaultRuntimeID = runtime.Id;
            if (!_store.Launch(LaunchMode.Quick, config, launchUsesProxy: _selected != null) && !_store.LaunchWasCancelled)
                Feedback.Text = _store.ErrorMessage ?? "启动失败";
        }

        private void More_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = (Button)sender };
            void Add(string text, RoutedEventHandler handler)
            {
                var item = new MenuItem { Header = text };
                item.Click += handler;
                menu.Items.Add(item);
            }
            Add("查看直连", Direct_Click);
            Add("高级向导…", (_, __) => new CustomLaunchWizard(_store) { Owner = Window.GetWindow(this) }.ShowDialog());
            if (_selected is ProxyPreset proxy && Settings.RecentProxyPresets.Contains(proxy))
            {
                Add("复制代理地址", CopyAddress_Click);
                Add("创建副本", (_, __) =>
                {
                    if (!CanLeave()) return;
                    SelectPreset(new ProxyPreset(proxy.Server, TitleOf(proxy) + " 副本", proxy.Username, proxy.Password));
                    Feedback.Text = "修改地址或用户名后保存副本";
                    HostBox.Focus();
                });
                Add("移除代理…", (_, __) =>
                {
                    if (!WorkspaceDialog.Confirm(Window.GetWindow(this), _usageSummary + "\n引用此条目的模板可能无法启动。确认移除？",
                        "移除代理", "移除代理")) return;
                    _store.RemoveProxyPreset(proxy);
                    SelectPreset(Settings.NewIdentityProxy);
                });
            }
            menu.IsOpen = true;
        }

        private void HidePassword()
        {
            if (PasswordRevealBox.Visibility != Visibility.Visible) return;
            _update.Run(() =>
            {
                PasswordInput.Password = PasswordRevealBox.Text;
                PasswordRevealBox.Clear();
                PasswordRevealBox.Visibility = Visibility.Collapsed;
                PasswordInput.Visibility = Visibility.Visible;
            });
        }
        private void Reveal_Click(object sender, RoutedEventArgs e)
        {
            if (PasswordRevealBox.Visibility == Visibility.Visible) { HidePassword(); return; }
            _update.Run(() =>
            {
                PasswordRevealBox.Text = PasswordInput.Password;
                PasswordInput.Visibility = Visibility.Collapsed;
                PasswordRevealBox.Visibility = Visibility.Visible;
            });
        }

        internal static ProxyPreset? ParsePaste(string text)
        {
            if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https")
                || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Port < 1 || uri.Host.Length == 0) return null;
            var user = uri.UserInfo.Split(new[] { ':' }, 2);
            return new ProxyPreset(new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri.GetLeftPart(UriPartial.Authority), "",
                Uri.UnescapeDataString(user[0]), user.Length > 1 ? Uri.UnescapeDataString(user[1]) : "");
        }

        private void PasteHost(object sender, DataObjectPastingEventArgs e)
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || (!text.Contains("://") && !text.Contains("@"))) return;
            e.CancelCommand();
            Paste(text);
        }
        private void Paste_Click(object sender, RoutedEventArgs e)
        {
            try { Paste(Clipboard.GetText()); }
            catch { Feedback.Text = "无法读取剪贴板"; }
        }
        private void Paste(string text)
        {
            var parsed = ParsePaste(text);
            if (parsed == null) { Feedback.Text = "需要 HTTP 或 HTTPS 代理地址"; return; }
            parsed.Remark = RemarkBox.Text;
            _update.Run(() =>
            {
                Fill(parsed);
            });
            Changed();
        }

        private void ShowResult(ProxyCheckReport result)
        {
            var partial = result.IsSuccess && result.SuccessCount < result.Details.Count;
            ProxyStatus.Text = partial ? $"部分可达 · {result.SuccessCount}/{result.Details.Count} 个目标可访问" : result.Message;
            var first = result.Details.FirstOrDefault(x => !x.IsSuccess) ?? result.Details.FirstOrDefault();
            FailureBanner.Visibility = !result.IsSuccess || partial ? Visibility.Visible : Visibility.Collapsed;
            FailureReason.Text = first?.Message ?? result.Message;
            if (first == null) return;
            Stages.Children.Clear();
            void Stage(string title, string? value, bool? passed)
            {
                var field = new StackPanel { Margin = new Thickness(8,8,5,8) };
                var label = new TextBlock { Text = (passed == true ? "✓ " : passed == false ? "× " : "– ") + title, FontWeight = FontWeights.SemiBold, FontSize = 12 };
                label.SetResourceReference(TextBlock.ForegroundProperty, passed == true ? "StatusInkBrush" : passed == false ? "DangerBrush" : "TextSecondaryBrush");
                field.Children.Add(label);
                field.Children.Add(new TextBlock { Text = value ?? "跳过", Margin = new Thickness(0,4,0,0), Style = (Style)FindResource("WorkspaceNote"), TextWrapping = TextWrapping.Wrap });
                var card = new Border { Child = field, CornerRadius = new CornerRadius(7), Margin = new Thickness(0,0,5,0) };
                card.SetResourceReference(Border.BackgroundProperty, passed == true ? "SuccessPaleBrush" : passed == false ? "DangerPaleBrush" : "SurfaceMutedBrush");
                Stages.Children.Add(card);
            }
            var tcp = first.TcpMilliseconds.HasValue;
            var tunnel = first.ResponseCode is >= 200 and < 300;
            var authFailed = first.ResponseCode == 407;
            Stage("TCP 连接", tcp ? first.TcpMilliseconds + " ms" : "未连接", tcp);
            Stage("代理握手", first.ResponseCode is int status ? $"{status} · {first.ConnectMilliseconds} ms" : tcp ? "未建立" : null, tcp ? tunnel || authFailed : null);
            Stage("认证", authFailed ? (first.SentCredentials ? "认证失败" : "需要认证") : first.SentCredentials ? "已提交 Basic" : tunnel ? "无需认证" : null,
                authFailed ? false : tunnel && first.SentCredentials ? true : null);
            Stage("目标响应", first.TargetStatus is int code ? $"{code} · {first.TargetMilliseconds} ms" : tunnel ? "无响应" : null, tunnel ? first.IsSuccess : null);
            StageNote.Visibility = Visibility.Visible;
            StageNote.Text = "分段结果 · " + first.Target + (first.TlsMilliseconds is long tls ? $" · 代理 TLS {tls} ms" : "") +
                (first.IsSuccess ? "" : " · " + first.Message);
            var max = Math.Max(1, result.Details.Max(x => x.ElapsedMilliseconds));
            Results.ItemsSource = result.Details.Select(x => new { x.Target, x.Message, Percent = x.ElapsedMilliseconds * 100.0 / max,
                Result = x.TargetStatus is int response ? $"HTTP {response} · {x.ElapsedMilliseconds} ms" :
                    x.ResponseCode == 407 ? "407 认证失败" : x.TimedOut ? "超时" : "失败",
                Ink = BrushFor(x.IsSuccess ? "StatusInk" : "Danger") });
        }

        private async Task Probe(ProxyPreset proxy, string target, bool saved)
        {
            var revision = _revision;
            var report = await _store.CheckProxyAsync(proxy, target, saved);
            if (report == null) return;
            if (revision == _revision && _selected?.Id == proxy.Id && (!saved || !_dirty)) ShowResult(report);
        }

        private async void CopyExit_Click(object sender, RoutedEventArgs e)
        {
            if (CopyExit.Tag is not string ip) return;
            if (await McpClipboard.TryCopyAsync(this, () => CopyExit.Tag as string) is bool copied && Equals(CopyExit.Tag, ip))
                CopyExit.Content = copied ? "已复制" : "复制失败";
        }

        private async void CheckExit_Click(object sender, RoutedEventArgs e)
        {
            var revision = _revision;
            ExitButton.IsEnabled = false;
            CopyExit.Visibility = Visibility.Collapsed;
            CopyExit.Tag = null;
            ExitResult.Visibility = Visibility.Visible;
            ExitResult.Foreground = BrushFor("TextSecondary");
            ExitResult.Text = "正在查询出口…";
            try
            {
                var proxy = _selected == null ? null : Draft();
                var result = await _store.CheckExitAsync(proxy?.Server,
                    proxy?.Username ?? "", proxy?.Password ?? "");
                if (revision != _revision) return;
                ExitResult.Text = result.Message;
                if (result.ExitAddress != null)
                {
                    CopyExit.Content = "复制 IP";
                    CopyExit.Tag = result.ExitAddress;
                    CopyExit.Visibility = Visibility.Visible;
                }
                ExitResult.BringIntoView();
                ExitResult.Foreground = BrushFor(result.IsSuccess ? "StatusInk" : "Danger");
            }
            catch (Exception error)
            {
                if (revision != _revision) return;
                ExitResult.Foreground = BrushFor("Danger");
                ExitResult.Text = error.Message;
            }
            finally { if (revision == _revision) ExitButton.IsEnabled = true; }
        }

        private async void Check_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var draft = Draft();
                _checking = true;
                ProxyStatus.Text = "正在检测连接和目标响应…";
                StageNote.Visibility = Visibility.Collapsed;
                Stages.Children.Clear();
                Results.ItemsSource = null;
                Refresh();
                var revision = _revision;
                SaveTarget();
                await Probe(draft, Settings.PresetProxyCheckTarget, !_dirty);
                if (revision == _revision && IsVisible && Results.HasItems) Results.BringIntoView();
            }
            catch (Exception error) { ProxyStatus.Text = error.Message; }
            finally { _checking = false; Refresh(); }
        }

        private async void CheckAll_Click(object sender, RoutedEventArgs e)
        {
            _checking = true;
            Refresh();
            try
            {
                SaveTarget();
                foreach (var preset in Settings.RecentProxyPresets.ToArray())
                {
                    if (!IsLoaded) break;
                    await Probe(preset, Settings.PresetProxyCheckTarget, true);
                    Refresh();
                }
            }
            catch (Exception error) { Feedback.Text = error.Message; }
            finally { _checking = false; Refresh(); }
        }
    }
}
