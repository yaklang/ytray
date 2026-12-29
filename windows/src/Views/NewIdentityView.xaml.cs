#nullable enable
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using YTray.Core;
using YTray.Models;

namespace YTray.Views
{
    public partial class NewIdentityView : UserControl
    {
        private InstanceStore _store = null!;
        private BrowserEnvironment? TemplateChoice => (Templates.SelectedItem as ComboBoxItem)?.Tag as BrowserEnvironment;
        internal event EventHandler? Closed;
        internal event EventHandler? Launched;
        internal event EventHandler? ConfigureBrowser;

        public NewIdentityView() => InitializeComponent();

        internal void Prepare(InstanceStore store)
        {
            _store = store;
            Production.IsChecked = Testing.IsChecked = false;
            var badge = store.NextAvailableDockBadge();
            Badge.Background = BrowserIdentityColor.Brush(badge);
            Letter.Foreground = BrowserIdentityColor.Brush(badge, true);
            Letter.Text = badge ?? "—";
            IdentityName.Text = $"新身份 {badge}";
            Home.Text = store.Settings.HomeURL;
            Engine.Configure(store.DefaultBrowserEngine);
            Runtime.ItemsSource = store.Runtimes.Select(r => new
            {
                r.Id, Title = r.DisplayTitle, Version = r.VersionLabel,
                Icon = BrowserIconSource.ForRuntime(r)
            }).ToList();
            Runtime.SelectedValuePath = "Id";
            Templates.Items.Clear();
            Templates.Items.Add(new ComboBoxItem { Content = "默认设置" });
            foreach (var template in store.BrowserEnvironments)
                Templates.Items.Add(new ComboBoxItem { Content = template.Name, Tag = template });
            Templates.SelectedIndex = 0;
            Start.IsEnabled = badge != null;
            Start.Content = Runtime.Items.Count > 0 ? "启动身份" : "添加浏览器";
            Hint.Text = badge == null ? "身份角标已用完" : "自动分配颜色和角标，使用独立用户目录";
        }

        internal void FocusInput(bool templates)
        {
            IdentityName.SelectAll();
            if (templates) Templates.IsDropDownOpen = true;
            else IdentityName.Focus();
        }

        private void Template_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (Templates.SelectedItem == null) return;
            var template = TemplateChoice;
            Runtime.IsEnabled = template?.RuntimeId == null;
            Runtime.SelectedValue = template?.RuntimeId ?? _store.DefaultRuntime?.Id;
            var network = _store.EnvironmentNetworkDescription(template);
            NetworkOptions.Visibility = network == null ? Visibility.Visible : Visibility.Collapsed;
            FixedNetwork.Visibility = network == null ? Visibility.Collapsed : Visibility.Visible;
            FixedNetwork.Text = network;
            var preference = network == null ? _store.Settings.NewIdentityNetwork : IdentityNetwork.Direct;
            Direct.IsChecked = preference == IdentityNetwork.Direct;
            Preset.IsChecked = preference == IdentityNetwork.Proxy;
            Saved.IsChecked = false;
            Preset.ToolTip = _store.Settings.PresetProxyServer;
            Network.Items.Clear();
            foreach (var preset in _store.Settings.RecentProxyPresets)
                Network.Items.Add(new ComboBoxItem { Content = (preset.Remark + "  " + preset.Server).Trim(), Tag = preset });
            Saved.IsEnabled = Network.Items.Count > 0;
            Network.SelectedIndex = 0;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Closed?.Invoke(this, EventArgs.Empty);
        private void DefaultEngine_Click(object sender, RoutedEventArgs e)
        {
            if (Engine.Target == null) return;
            _store.SetDefaultBrowserEngine(Engine.Target);
            Hint.Text = "已保存默认接入应用";
        }

        private void Wizard_Click(object sender, RoutedEventArgs e)
        {
            var preset = Saved.IsChecked == true ? (Network.SelectedItem as ComboBoxItem)?.Tag as ProxyPreset : null;
            var wizard = new CustomLaunchWizard(_store, TemplateChoice, Engine.Target, IdentityName.Text, SelectedTags(),
                Runtime.SelectedValue as Guid?, Home.Text, Preset.IsChecked == true || preset != null, preset)
                { Owner = Window.GetWindow(this) };
            if (wizard.ShowDialog() == true)
                Launched?.Invoke(this, EventArgs.Empty);
        }

        private System.Collections.Generic.List<string> SelectedTags()
        {
            var tags = new System.Collections.Generic.List<string>();
            if (Production.IsChecked == true) tags.Add("生产");
            if (Testing.IsChecked == true) tags.Add("测试");
            return tags;
        }

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            if (Runtime.Items.Count == 0) { ConfigureBrowser?.Invoke(this, EventArgs.Empty); return; }
            if (Runtime.SelectedValue is not Guid runtime) { Hint.Text = "请选择可用的浏览器"; return; }
            if (string.IsNullOrWhiteSpace(IdentityName.Text)) { Hint.Text = "请填写身份名称"; return; }
            if (string.IsNullOrWhiteSpace(Home.Text)) { Hint.Text = "请填写起始地址"; return; }
            if (_store.IsLaunching) { Hint.Text = "请等待上一个身份启动完成"; return; }
            if (Direct.IsChecked != true && Preset.IsChecked != true && Saved.IsChecked != true)
            {
                Hint.Text = "请选择本次启动的网络";
                Direct.Focus();
                return;
            }
            var proxy = Saved.IsChecked == true ? (Network.SelectedItem as ComboBoxItem)?.Tag as ProxyPreset : null;
            var useProxy = Preset.IsChecked == true || proxy != null;
            var settings = _store.QuickLaunchConfiguration(useProxy, proxy);
            if (settings == null) { Hint.Text = _store.ErrorMessage; return; }
            settings.DefaultRuntimeID = runtime;
            settings.HomeURL = Home.Text.Trim();
            settings.DockBadge = "";
            settings.Environment = TemplateChoice?.Clone();
            settings.EngineTarget = Engine.Target?.Clone();
            if (_store.Launch(LaunchMode.Quick, settings, launchUsesProxy: useProxy, identityName: IdentityName.Text, tags: SelectedTags()))
                Launched?.Invoke(this, EventArgs.Empty);
            else Hint.Text = _store.ErrorMessage ?? "无法启动，请检查配置";
        }
    }
}
