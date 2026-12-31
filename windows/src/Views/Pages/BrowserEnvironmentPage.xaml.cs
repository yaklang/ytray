#nullable enable
using System;
using System.Windows.Controls.Primitives;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using YTray.Core;
using YTray.Models;

namespace YTray.Views.Pages
{
    public partial class BrowserEnvironmentPage : Page
    {
        internal static readonly object Custom = new object();
        private readonly InstanceStore _store;
        private Guid _draftId;
        private bool _creating;
        private bool _dirty;
        private readonly FormUpdate _update = new();
        private bool _compactLibrary;
        private void UpdateLibraryPicker() =>
            CompactTemplates.Visibility = _compactLibrary && Templates.HasItems ? Visibility.Visible : Visibility.Collapsed;
        private sealed class TemplateRow
        {
            public BrowserEnvironment Value { get; set; } = null!;
            public string Mode => Value.RandomizeOnLaunch ? "随机" : "固定";
            public string Region => Value.RandomizeOnLaunch ? "↻" : Value.Language.Split('-').Skip(1).FirstOrDefault() ?? "—";
            public string Language => Value.RandomizeOnLaunch ? $"{Value.RegionCandidates?.Length ?? BrowserEnvironmentSettings.Regions.Length} 地区"
                : string.IsNullOrEmpty(Value.Language) ? "默认" : Value.Language;
            public string Size => Value.RandomizeOnLaunch ? $"{Value.WindowCandidates?.Length ?? BrowserEnvironmentSettings.Displays.Length} 尺寸"
                : Value.ViewportWidth == null ? "随窗口" : $"{Value.ViewportWidth}×{Value.ViewportHeight}";
            public string Network { get; set; } = "";
            public System.Windows.Media.Brush NetworkInk { get; set; } = null!;
            public string Usage { get; set; } = "";
        }

        public BrowserEnvironmentPage(InstanceStore store)
        {
            _store = store;
            InitializeComponent();
            WorkspaceLayout.Observe(this, layout =>
            {
                _compactLibrary = layout.Compact;
                TemplateListCard.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
                UpdateLibraryPicker();
                RuntimeHint.Visibility = NetworkHint.Visibility = PageNote.Visibility = layout.Short ? Visibility.Collapsed : Visibility.Visible;
                PageContent.Margin = layout.Short ? new Thickness(24, 12, 24, 12) : new Thickness(24, 18, 24, 20);
                FormContent.Margin = layout.Short ? new Thickness(16, 4, 16, 8) : new Thickness(16, 10, 16, 18);
                OverviewTitle.Margin = layout.Short ? new Thickness(0, 6, 0, 4) : new Thickness(0, 12, 0, 10);
                WorkspaceLayout.ShowDetails(TemplateEditor, layout.Compact);
            });
            PopulateOptions();
            foreach (var size in BrowserEnvironmentSettings.Displays.Select(x => x.Window)) AddCandidate(SizePool, $"{size.Width} × {size.Height}", size);
            TemplateEditor.AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource != InstanceBox) DraftChanged();
            }));
            TemplateEditor.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, __) => DraftChanged()));
            Loaded += (_, __) =>
            {
                ReadChoices();
                RefreshSummary();
                RefreshTemplateList();
                if (_draftId == Guid.Empty) LoadTemplate(_store.BrowserEnvironments.FirstOrDefault());
                RefreshInstances();
            };
        }

        private void AddCandidate(Panel pool, string title, object value)
        {
            var box = new CheckBox { Content = title, Tag = value, Margin = new Thickness(0,8,15,8) };
            box.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            box.Click += (_, __) => DraftChanged();
            pool.Children.Add(box);
        }

        private StackPanel[] Sections => new[] { Basic, Region, Display, Privacy, Verify };

        private void Tab_Click(object sender, RoutedEventArgs e) =>
            ShowSection(Sections[SectionTabs.Children.IndexOf((RadioButton)sender)]);

        private void ShowSection(StackPanel selected)
        {
            var sections = Sections;
            for (var i = 0; i < sections.Length; i++)
            {
                sections[i].Visibility = sections[i] == selected ? Visibility.Visible : Visibility.Collapsed;
                if (sections[i] == selected) ((RadioButton)SectionTabs.Children[i]).IsChecked = true;
            }
            if (selected == Verify) RefreshInstances();
            FormScroll.ScrollToHome();
        }

        private void Overview_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).CommandParameter is not Selector field) return;
            var section = Sections.First(s => s.IsAncestorOf(field));
            var random = RandomMode.IsChecked == true;
            Control target = field;
            if (random && section == Region) target = (CheckBox)RegionPool.Children[0];
            else if (random && (field == WindowBox || field == ViewportBox)) target = (CheckBox)SizePool.Children[0];
            else if (ReferenceEquals(Choice(field), Custom))
            {
                if (field == LanguageBox) target = CustomLanguage;
                else if (field == TimeZoneBox) target = CustomTimeZone;
                else if (field == WindowBox) target = SizeInput(WindowWidthBox, WindowHeightBox);
                else if (field == ViewportBox) target = SizeInput(ViewportWidthBox, ViewportHeightBox);
            }

            ShowSection(section);
            FormScroll.UpdateLayout();
            target.Focus();
            if (target is ListBox choices && choices.SelectedItem is ListBoxItem choice) choice.Focus();
            target.BringIntoView(new Rect(0, -28, target.ActualWidth, target.ActualHeight + 36));
        }

        private static TextBox SizeInput(TextBox width, TextBox height) =>
            int.TryParse(width.Text, out var w) && w > 0 && (!int.TryParse(height.Text, out var h) || h <= 0) ? height : width;

        private static T[] Pool<T>(Panel panel) => panel.Children.OfType<CheckBox>()
            .Where(x => x.IsChecked == true).Select(x => (T)x.Tag).ToArray();

        private void DraftChanged()
        {
            if (_update.Active) return;
            _dirty = SaveButton.IsEnabled = true;
            SaveStatus.Text = "有未保存的更改";
            RefreshSummary();
        }

        public static readonly DependencyProperty IncompleteProperty = DependencyProperty.RegisterAttached(
            "Incomplete", typeof(bool), typeof(BrowserEnvironmentPage), new FrameworkPropertyMetadata(false));
        public static bool GetIncomplete(DependencyObject target) => (bool)target.GetValue(IncompleteProperty);
        public static void SetIncomplete(DependencyObject target, bool value) => target.SetValue(IncompleteProperty, value);

        private void RefreshSummary()
        {
            var random = RandomMode.IsChecked == true;
            var region = BrowserEnvironmentSettings.Regions.FirstOrDefault(x => x.TimeZone == Choice(RegionBox) as string);
            var language = ReadText(LanguageBox, CustomLanguage);
            var zone = ReadText(TimeZoneBox, CustomTimeZone);
            var regions = RegionPool.Children.OfType<CheckBox>().Count(x => x.IsChecked == true);
            var defaultRegion = Choice(LanguageBox) == null && Choice(TimeZoneBox) == null;
            Summary0.Text = random ? (regions == 0 ? "待选择" : $"{regions} 个地区") : region.Label ?? (defaultRegion ? "默认" : "自定义");
            Summary1.Text = random ? "随地区" : language.Length > 0 ? language : ReferenceEquals(Choice(LanguageBox), Custom) ? "待填写" : "默认";
            Summary2.Text = random ? "随地区" : zone.Length > 0 ? zone : ReferenceEquals(Choice(TimeZoneBox), Custom) ? "待填写" : "系统";
            var size = PreviewSize(ViewportBox, ViewportWidthBox, ViewportHeightBox);
            var window = PreviewSize(WindowBox, WindowWidthBox, WindowHeightBox);
            var sizes = SizePool.Children.OfType<CheckBox>().Count(x => x.IsChecked == true);
            SetIncomplete(RegionLink, random && regions == 0);
            SetIncomplete(LanguageLink, !random && language.Length == 0 && ReferenceEquals(Choice(LanguageBox), Custom));
            SetIncomplete(ZoneLink, !random && zone.Length == 0 && ReferenceEquals(Choice(TimeZoneBox), Custom));
            SetIncomplete(WindowLink, random ? sizes == 0 : !window.HasValue && ReferenceEquals(Choice(WindowBox), Custom));
            SetIncomplete(ViewportLink, random ? sizes == 0 : !size.HasValue && ReferenceEquals(Choice(ViewportBox), Custom));
            Summary3.Text = random ? (sizes == 0 ? "待选择" : $"{sizes} 组尺寸") : size is (int x, int y) ? $"{x}×{y}" :
                ReferenceEquals(Choice(ViewportBox), Custom) ? "待填写" : "随窗口";
            WindowLink.Content = random ? (sizes == 0 ? "待选择" : $"{sizes} 组候选") : window is (int w, int h) ? $"{w}×{h}" :
                ReferenceEquals(Choice(WindowBox), Custom) ? "待填写" : "浏览器默认";
            OverviewTitle.Visibility = random ? Visibility.Visible : Visibility.Collapsed;
            RandomHint.Text =
                regions == 0 || sizes == 0 ? "请至少选择一个地区和一组尺寸。" : "新身份从候选池抽取地区和尺寸，恢复时沿用原值。";
            CookiesLink.Content = Choice(CookiesBox) is BrowserEnvironmentCookies.BlockThirdParty ? "阻止" : "浏览器默认";
            RatioLabel.Text = Summary3.Text;
            var outer = window ?? size ?? (1440, 900);
            var inner = size ?? outer;
            var scale = Math.Min(234.0 / Math.Max(outer.Item1, inner.Item1), 126.0 / Math.Max(outer.Item2, inner.Item2));
            ScreenShape.Width = outer.Item1 * scale + 6;
            ScreenShape.Height = outer.Item2 * scale + 6;
            ViewportShape.Width = inner.Item1 * scale;
            ViewportShape.Height = inner.Item2 * scale;
            ScreenShape.ToolTip = $"窗口 {WindowLink.Content} / 视口 {Summary3.Text}";
            Summary4.Text = Choice(NetworkBox) switch
            {
                Guid id => _store.Settings.RecentProxyPresets.FirstOrDefault(p => p.Id == id) is ProxyPreset preset
                    ? string.IsNullOrWhiteSpace(preset.Remark) ? preset.Server : preset.Remark : "代理已移除",
                BrowserEnvironmentNetwork.Direct => "直连", _ => "跟随默认"
            };
            Summary5.Text = _store.Runtimes.FirstOrDefault(x => x.Id == Choice(RuntimeBox) as Guid?)?.DisplayTitle ?? (Choice(RuntimeBox) is Guid ? "浏览器已移除" : "启动时选择");
        }

        private static (int, int)? PreviewSize(ComboBox choice, TextBox width, TextBox height)
        {
            if (!ReferenceEquals(Choice(choice), Custom)) return Choice(choice) as (int, int)?;
            return int.TryParse(width.Text, out var w) && int.TryParse(height.Text, out var h) && w > 0 && h > 0 ? (w, h) : null;
        }

        private void PopulateOptions()
        {
            Add(RegionBox, "单独选择语言与时区");
            Add(LanguageBox, "浏览器默认");
            Add(TimeZoneBox, "系统时区");
            Add(TimeZoneBox, "协调世界时 · UTC", "UTC");
            foreach (var region in BrowserEnvironmentSettings.Regions)
            {
                Add(RegionBox, region.Label, region.TimeZone);
                AddCandidate(RegionPool, region.Label, region.TimeZone);
                if (!LanguageBox.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, region.Language)))
                    Add(LanguageBox, System.Globalization.CultureInfo.GetCultureInfo(region.Language).NativeName + " · " + region.Language, region.Language);
                Add(TimeZoneBox, region.Label + " · " + region.TimeZone, region.TimeZone);
            }
            Add(LanguageBox, "自定义语言…", Custom);
            Add(TimeZoneBox, "自定义时区…", Custom);
            AddSizes(WindowBox, "浏览器默认", BrowserEnvironmentSettings.Displays.Select(x => (x.Window.Width, x.Window.Height)).ToArray());
            AddSizes(ViewportBox, "随窗口变化", BrowserEnvironmentSettings.Displays.Select(x => x.Viewport).ToArray());

            Add(PixelRatioBox, "浏览器默认");
            foreach (var ratio in new[] { 1.0, 1.25, 1.5, 2.0, 3.0 }) Add(PixelRatioBox, $"{ratio:0.##}×", ratio);
            Add(ColorSchemeBox, "浏览器默认", BrowserEnvironmentColorScheme.Default);
            Add(ColorSchemeBox, "浅色", BrowserEnvironmentColorScheme.Light);
            Add(ColorSchemeBox, "深色", BrowserEnvironmentColorScheme.Dark);
            Add(MotionBox, "浏览器默认", BrowserEnvironmentMotion.Default);
            Add(MotionBox, "正常动画", BrowserEnvironmentMotion.Normal);
            Add(MotionBox, "减少动画", BrowserEnvironmentMotion.Reduced);
            Add(WebRtcBox, "浏览器默认", BrowserEnvironmentWebRtc.Default);
            Add(WebRtcBox, "仅默认公网接口", BrowserEnvironmentWebRtc.PublicInterfaceOnly);
            Add(WebRtcBox, "禁用非代理 UDP", BrowserEnvironmentWebRtc.DisableNonProxiedUdp);
            Add(CookiesBox, "浏览器默认", BrowserEnvironmentCookies.Default);
            Add(CookiesBox, "阻止第三方 Cookie", BrowserEnvironmentCookies.BlockThirdParty);
            foreach (var permission in new[] { LocationBox, CameraBox, MicrophoneBox })
            {
                Add(permission, "浏览器默认", BrowserEnvironmentPermission.Default);
                Add(permission, "访问时询问", BrowserEnvironmentPermission.Ask);
                Add(permission, "阻止", BrowserEnvironmentPermission.Block);
            }
        }

        private void BlockAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var field in new[] { LocationBox, CameraBox, MicrophoneBox }) Select(field, BrowserEnvironmentPermission.Block);
        }

        private static void Add(Selector box, string title, object? value = null)
        {
            ListBoxItem item = box is ListBox ? new ListBoxItem() : new ComboBoxItem();
            item.Content = title;
            item.Tag = value;
            box.Items.Add(item);
        }

        private static void AddSizes(ComboBox box, string defaultTitle, (int Width, int Height)[] sizes)
        {
            Add(box, defaultTitle);
            foreach (var size in sizes) Add(box, $"{size.Width} × {size.Height}", size);
            Add(box, "自定义尺寸…", Custom);
        }

        private void ReadChoices()
        {
            _update.Run(() =>
            {
                var runtimeId = (RuntimeBox.SelectedItem as ComboBoxItem)?.Tag;
                RuntimeBox.Items.Clear();
                RuntimeBox.Items.Add(new ComboBoxItem { Content = "启动时选择" });
                foreach (var runtime in _store.Runtimes)
                {
                    var label = new DockPanel();
                    label.Children.Add(new Image { Source = BrowserIconSource.ForRuntime(runtime), Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0) });
                    label.Children.Add(new TextBlock { Text = runtime.DisplayTitle + " · " + runtime.VersionLabel, TextTrimming = TextTrimming.CharacterEllipsis });
                    RuntimeBox.Items.Add(new ComboBoxItem { Content = label, Tag = runtime.Id });
                }
                Select(RuntimeBox, runtimeId);

                var network = (NetworkBox.SelectedItem as ComboBoxItem)?.Tag;
                NetworkBox.Items.Clear();
                NetworkBox.Items.Add(new ComboBoxItem { Content = "沿用启动时的网络选项" });
                NetworkBox.Items.Add(new ComboBoxItem { Content = "直连", Tag = BrowserEnvironmentNetwork.Direct });
                foreach (var proxy in _store.Settings.RecentProxyPresets)
                    NetworkBox.Items.Add(new ComboBoxItem { Content = string.IsNullOrWhiteSpace(proxy.Remark) ? proxy.Server : proxy.Remark + " · " + proxy.Server, Tag = proxy.Id });
                Select(NetworkBox, network);
            });
        }

        private static object? Choice(Selector box) => (box.SelectedItem as ListBoxItem)?.Tag;

        private static void Select(Selector box, object? tag, bool customFallback = false)
        {
            var selected = box.Items.OfType<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, tag));
            if (selected == null && tag is Guid)
            {
                selected = new ComboBoxItem { Content = "原绑定已移除，请重新选择", Tag = tag, IsEnabled = false };
                box.Items.Add(selected);
            }
            box.SelectedItem = selected ?? (customFallback ? box.Items[box.Items.Count - 1] : box.Items[0]);
        }

        private void LoadRegionAndDisplay(BrowserEnvironment template)
        {
            Select(RegionBox, null);
            CustomLanguage.Text = template.Language;
            CustomTimeZone.Text = template.TimeZone;
            Select(LanguageBox, string.IsNullOrEmpty(template.Language) ? null : template.Language, true);
            Select(TimeZoneBox, string.IsNullOrEmpty(template.TimeZone) ? null : template.TimeZone, true);
            SetSize(WindowBox, WindowWidthBox, WindowHeightBox, template.WindowWidth, template.WindowHeight);
            SetSize(ViewportBox, ViewportWidthBox, ViewportHeightBox, template.ViewportWidth, template.ViewportHeight);
            var region = BrowserEnvironmentSettings.Regions.FirstOrDefault(item => item.Language == template.Language && item.TimeZone == template.TimeZone);
            Select(RegionBox, region.TimeZone);
        }

        private static void SetSize(ComboBox box, TextBox widthBox, TextBox heightBox, int? width, int? height)
        {
            widthBox.Text = width?.ToString() ?? "";
            heightBox.Text = height?.ToString() ?? "";
            Select(box, width is int w && height is int h ? (object)(w, h) : null, true);
        }

        private void LoadTemplate(BrowserEnvironment? template)
        {
            _update.Run(() => PopulateDraft(template));
            _dirty = SaveButton.IsEnabled = false;
            SaveStatus.Text = "修改仅影响之后新建的身份。";
            RefreshSummary();
        }

        private void PopulateDraft(BrowserEnvironment? template)
        {
            var value = template ?? new BrowserEnvironment();
            _draftId = value.Id;
            NameBox.Text = value.Name;
            LoadRegionAndDisplay(value);
            FixedMode.IsChecked = !value.RandomizeOnLaunch;
            RandomMode.IsChecked = value.RandomizeOnLaunch;
            UpdateMode();
            Select(PixelRatioBox, value.PixelRatio);
            Select(ColorSchemeBox, value.ColorScheme);
            Select(MotionBox, value.Motion);
            Select(WebRtcBox, value.WebRtc);
            Select(CookiesBox, value.Cookies);
            Select(LocationBox, value.Location);
            Select(CameraBox, value.Camera);
            Select(MicrophoneBox, value.Microphone);
            Select(RuntimeBox, value.RuntimeId);
            object? network = null;
            if (template?.Network == BrowserEnvironmentNetwork.Direct) network = BrowserEnvironmentNetwork.Direct;
            if (template?.Network == BrowserEnvironmentNetwork.SavedProxy) network = template.ProxyPresetId;
            Select(NetworkBox, network);
            DeleteButton.IsEnabled = template != null;
            foreach (CheckBox item in RegionPool.Children) item.IsChecked = value.RegionCandidates?.Contains((string)item.Tag) ?? true;
            foreach (CheckBox item in SizePool.Children) item.IsChecked = value.WindowCandidates?.Contains((WindowSize)item.Tag) ?? true;
            Comparison.ItemsSource = null;
            Observed.Text = "";
        }

        private void Mode_Click(object sender, RoutedEventArgs e)
        {
            var modeChanged = (RandomMode.IsChecked == true) != (RegionOptions.Visibility == Visibility.Visible);
            if (!modeChanged) return;
            UpdateMode();
            DraftChanged();
        }

        private void UpdateMode()
        {
            var auto = RandomMode.IsChecked == true;
            RegionalDisplayFields.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
            FixedSize.Visibility = RegionalDisplayFields.Visibility;
            RegionOptions.Visibility = SizeOptions.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
            GenerateButton.IsEnabled = !auto;
        }

        private void Region_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Choice(RegionBox) is not string zone) return;
            Select(LanguageBox, BrowserEnvironmentSettings.Regions.First(item => item.TimeZone == zone).Language);
            Select(TimeZoneBox, zone);
        }

        private void CustomChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var choice = (ComboBox)sender;
            var field = choice == LanguageBox ? (UIElement)CustomLanguage : choice == TimeZoneBox ? CustomTimeZone
                : choice == WindowBox ? CustomWindow : CustomViewport;
            field.Visibility = ReferenceEquals(Choice(choice), Custom) ? Visibility.Visible : Visibility.Collapsed;
            if ((choice == LanguageBox || choice == TimeZoneBox) && Choice(RegionBox) is string zone)
            {
                var region = BrowserEnvironmentSettings.Regions.First(item => item.TimeZone == zone);
                if (!(choice == LanguageBox ? Equals(Choice(choice), region.Language) : Equals(Choice(choice), zone)))
                    Select(RegionBox, null);
            }
        }

        private void Generate_Click(object sender, RoutedEventArgs e) =>
            LoadRegionAndDisplay(BrowserEnvironmentSettings.Randomized(new BrowserEnvironment()));

        private void RefreshTemplateList()
        {
            var rows = _store.BrowserEnvironments.Select(template =>
            {
                var proxy = _store.Settings.RecentProxyPresets.FirstOrDefault(x => x.Id == template.ProxyPresetId);
                var network = template.Network == BrowserEnvironmentNetwork.Direct ? "直连" : template.Network == BrowserEnvironmentNetwork.LaunchChoice
                    ? "跟随默认" : proxy == null ? "代理已移除" : string.IsNullOrWhiteSpace(proxy.Remark) ? proxy.Server : proxy.Remark;
                var uses = _store.Instances.Count(x => x.SettingsSnapshot?.Environment?.Id == template.Id);
                var missing = template.Network == BrowserEnvironmentNetwork.SavedProxy && proxy == null;
                var runtimeMissing = template.RuntimeId.HasValue && !_store.Runtimes.Any(r => r.Id == template.RuntimeId);
                return new TemplateRow
                {
                    Value = template, Network = network,
                    NetworkInk = (System.Windows.Media.Brush)FindResource(missing ? "DangerBrush" : "TextSecondaryBrush"),
                    Usage = (uses == 0 ? "还未使用" : $"{uses} 个身份使用") +
                        (template.RuntimeId == null ? "" : runtimeMissing ? "    ·    浏览器已移除" : "    ·    已绑定浏览器")
                };
            }).ToList();
            _update.Run(() =>
            {
                Templates.ItemsSource = rows;
                Templates.SelectedItem = rows.FirstOrDefault(x => x.Value.Id == _draftId) ?? (_creating ? null : rows.FirstOrDefault());
            });
            Total.Text = $"已保存的模板   {rows.Count} 个";
            var hasTemplates = rows.Count > 0;
            LibraryContent.Visibility = hasTemplates || _creating ? Visibility.Visible : Visibility.Collapsed;
            UpdateLibraryPicker();
            TemplatePlaceholder.Visibility = hasTemplates || _creating ? Visibility.Collapsed : Visibility.Visible;
            Templates.Visibility = hasTemplates ? Visibility.Visible : Visibility.Collapsed;
            TemplatesEmpty.Visibility = hasTemplates ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Templates_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_update.Active || Templates.SelectedItem is not TemplateRow selected || selected.Value.Id == _draftId) return;
            if (!CanDiscardDraft())
            {
                _update.Run(() => Templates.SelectedItem = Templates.Items.OfType<TemplateRow>().FirstOrDefault(row => row.Value.Id == _draftId));
                return;
            }
            _creating = false;
            LoadTemplate(selected.Value);
        }

        private void New_Click(object sender, RoutedEventArgs e)
        {
            if (!CanDiscardDraft()) return;
            _creating = true;
            ReadChoices();
            LoadTemplate(null);
            RefreshTemplateList();
            ShowSection(Basic);
            NameBox.Focus();
        }

        private static int? Dimension(TextBox box)
        {
            var text = box.Text.Trim();
            if (text.Length == 0) return null;
            if (!int.TryParse(text, out var value)) throw new InvalidOperationException("宽和高请输入整数。");
            return value;
        }

        private static (int?, int?) ReadSize(ComboBox box, TextBox width, TextBox height) => Choice(box) switch
        {
            ValueTuple<int, int> size => (size.Item1, size.Item2),
            var choice when ReferenceEquals(choice, Custom) => (Dimension(width), Dimension(height)),
            _ => (null, null),
        };

        private static string ReadText(ComboBox box, TextBox input) =>
            ReferenceEquals(Choice(box), Custom) ? input.Text.Trim() : Choice(box) as string ?? "";

        private bool CanDiscardDraft() => !_dirty || WorkspaceDialog.Confirm(Window.GetWindow(this),
            "继续将丢弃当前模板中未保存的更改。", "放弃未保存的更改？", "放弃更改");

        private void Duplicate_Click(object sender, RoutedEventArgs e) => SaveDraft(duplicate: true);
        private void Save_Click(object sender, RoutedEventArgs e) => SaveDraft(duplicate: false);

        private void SaveDraft(bool duplicate)
        {
            try
            {
                var network = Choice(NetworkBox);
                var auto = RandomMode.IsChecked == true;
                var (windowWidth, windowHeight) = auto ? (null, null) : ReadSize(WindowBox, WindowWidthBox, WindowHeightBox);
                var (viewportWidth, viewportHeight) = auto ? (null, null) : ReadSize(ViewportBox, ViewportWidthBox, ViewportHeightBox);
                var draft = new BrowserEnvironment
                {
                    RegionCandidates = auto ? Pool<string>(RegionPool) : null, WindowCandidates = auto ? Pool<WindowSize>(SizePool) : null,
                    Id = _draftId, Name = NameBox.Text, RuntimeId = Choice(RuntimeBox) as Guid?, RandomizeOnLaunch = auto,
                    Language = auto ? "" : ReadText(LanguageBox, CustomLanguage), TimeZone = auto ? "" : ReadText(TimeZoneBox, CustomTimeZone),
                    WindowWidth = windowWidth, WindowHeight = windowHeight, ViewportWidth = viewportWidth, ViewportHeight = viewportHeight,
                    PixelRatio = Choice(PixelRatioBox) as double?, ColorScheme = (BrowserEnvironmentColorScheme)Choice(ColorSchemeBox)!,
                    Motion = (BrowserEnvironmentMotion)Choice(MotionBox)!, WebRtc = (BrowserEnvironmentWebRtc)Choice(WebRtcBox)!,
                    Cookies = (BrowserEnvironmentCookies)Choice(CookiesBox)!, Location = (BrowserEnvironmentPermission)Choice(LocationBox)!,
                    Camera = (BrowserEnvironmentPermission)Choice(CameraBox)!, Microphone = (BrowserEnvironmentPermission)Choice(MicrophoneBox)!,
                    Network = network is Guid ? BrowserEnvironmentNetwork.SavedProxy : network is BrowserEnvironmentNetwork kind ? kind : BrowserEnvironmentNetwork.LaunchChoice,
                    ProxyPresetId = network as Guid?,
                };
                if (duplicate)
                {
                    BrowserEnvironmentSettings.Validate(draft);
                    draft.Id = Guid.NewGuid();
                    draft.Name = draft.Name.Trim() + " 副本";
                }
                _store.SaveBrowserEnvironment(draft);
                _creating = false;
                LoadTemplate(_store.BrowserEnvironments.Single(value => value.Id == draft.Id));
                RefreshTemplateList();
                SaveStatus.Text = "已保存";
            }
            catch (Exception error) { SaveStatus.Text = error.Message; }
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (!WorkspaceDialog.Confirm(Window.GetWindow(this), "删除该模板？已有身份会保留原来的配置。", "删除环境模板", "删除模板")) return;
            _store.RemoveBrowserEnvironment(_draftId);
            _creating = false;
            RefreshTemplateList();
            LoadTemplate(_store.BrowserEnvironments.FirstOrDefault());
        }

        private void InstanceBox_DropDownOpened(object? sender, EventArgs e) => RefreshInstances();

        private void RefreshInstances()
        {
            var selected = (InstanceBox.SelectedItem as ComboBoxItem)?.Tag;
            InstanceBox.Items.Clear();
            foreach (var instance in _store.RunningInstances)
                InstanceBox.Items.Add(new ComboBoxItem { Content = instance.DockBadge + " · " + instance.RuntimeName + " · " + (instance.SettingsSnapshot?.Environment?.Name ?? "默认环境"), Tag = instance });
            InstanceBox.SelectedItem = InstanceBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => ReferenceEquals(item.Tag, selected));
            if (InstanceBox.SelectedIndex < 0 && InstanceBox.Items.Count > 0) InstanceBox.SelectedIndex = 0;
        }

        private static string PermissionLabel(string? state) => state switch
        {
            "granted" => "已允许", "denied" => "已阻止", "prompt" => "询问", _ => "不可读取",
        };

        private async void Read_Click(object sender, RoutedEventArgs e)
        {
            if ((InstanceBox.SelectedItem as ComboBoxItem)?.Tag is not BrowserInstance instance)
            {
                Observed.Text = "请先启动一个浏览器实例。";
                return;
            }
            ReadButton.IsEnabled = false;
            try
            {
                var templateId = _draftId;
                var values = await _store.ReadBrowserEnvironmentAsync(instance);
                if (templateId != _draftId || !ReferenceEquals(Choice(InstanceBox), instance)) return;
                var color = values.Value<string>("color_scheme") == "dark" ? "深色" : "浅色";
                var motion = values.Value<bool>("reduced_motion") ? "减少动画" : "普通动画";
                var random = RandomMode.IsChecked == true;
                var launched = instance.SettingsSnapshot?.Environment;
                var sampled = random && launched?.Id == _draftId && launched.RandomizeOnLaunch ? launched : null;
                var (vw, vh) = random ? (sampled?.ViewportWidth, sampled?.ViewportHeight) : ReadSize(ViewportBox, ViewportWidthBox, ViewportHeightBox);
                var (ww, wh) = random ? (sampled?.WindowWidth, sampled?.WindowHeight) : ReadSize(WindowBox, WindowWidthBox, WindowHeightBox);
                var mismatch = false;
                var rows = new System.Collections.Generic.List<object>();
                void Compare(string field, string expected, string actual)
                {
                    var match = actual == expected;
                    mismatch |= !match && expected.Length > 0;
                    var status = expected.Length == 0 ? "未指定" : match ? "一致" : "不一致";
                    rows.Add(new { Field = field, Expected = expected.Length > 0 ? expected : "—", Actual = actual, Status = status,
                        Ink = FindResource(expected.Length == 0 ? "TextSecondaryBrush" : match ? "StatusInkBrush" : "DangerBrush") });
                }
                Compare("语言", random ? sampled?.Language ?? "" : ReadText(LanguageBox, CustomLanguage), $"{values["language"]}");
                Compare("时区", random ? sampled?.TimeZone ?? "" : ReadText(TimeZoneBox, CustomTimeZone), $"{values["timezone"]}");
                Compare("窗口", ww == null ? "" : $"{ww}×{wh}", $"{values["window_width"]}×{values["window_height"]}");
                Compare("视口", vw == null ? "" : $"{vw}×{vh}", $"{values["viewport_width"]}×{values["viewport_height"]}");
                foreach (var (field, key, box) in new[] { ("定位","location",LocationBox), ("摄像头","camera",CameraBox), ("麦克风","microphone",MicrophoneBox) })
                    Compare(field, Choice(box) switch { BrowserEnvironmentPermission.Block => "已阻止", BrowserEnvironmentPermission.Ask => "询问", _ => "" }, PermissionLabel(values.Value<string>(key)));
                Comparison.ItemsSource = rows;
                Observed.Text = $"{instance.DockBadge} · {values["url"]}\n设备像素比 {values["pixel_ratio"]}×　{color}　{motion}\n启动网络 {values["proxy"]}";
                if (random) Observed.Text += sampled == null ? "\n当前身份未使用此随机模板，不比较抽样项。" : "\n抽样项按该身份创建时的配置比较。";
                if (mismatch) Observed.Text += "\n请检查是否使用了同一模板、窗口是否调整过，以及站点是否设置了单独权限。";
                if (values.Value<bool>("environment_connected") == false) Observed.Text += "\n环境连接已断开，请重新启动实例。";
            }
            catch (Exception error) { Observed.Text = error.Message; }
            finally { ReadButton.IsEnabled = true; }
        }
    }
}
