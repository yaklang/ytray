#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Linq;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;
using YTray.Views;
using YTray.Views.Pages;

namespace YTray.Tests
{
    [TestClass]
    public class WorkspaceLibraryTests
    {
        [TestMethod]
        public void SummaryLinksNavigateToFixedAndRandomFields() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            var page = fixture.Open<BrowserEnvironmentPage>("environments");
            void Choose(System.Windows.Controls.Primitives.Selector selector, object value) =>
                selector.SelectedItem = selector.Items.OfType<ListBoxItem>().Single(x => Equals(x.Tag, value));
            void Jump(Button link, Control target)
            {
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                fixture.Layout();
                Assert.IsTrue(target.IsVisible && target.IsKeyboardFocusWithin, target.Name);
                page.BasicTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                fixture.Layout();
            }

            fixture.Layout();
            var links = AppearanceTests.Descendants(page.Overview).OfType<Button>().ToArray();
            Assert.IsTrue(links.Any(x => x.CommandParameter == page.WindowBox));
            foreach (var link in links) Jump(link, (Control)link.CommandParameter);
            fixture.Layout();
            Assert.IsTrue(page.SummaryStrip.IsVisible);
            foreach (Button link in page.SummaryStrip.Children) Jump(link, (Control)link.CommandParameter);
            fixture.Layout();

            var region = BrowserEnvironmentSettings.Regions.First();
            Choose(page.RegionBox, region.TimeZone);
            Assert.AreEqual(region.Language, ((ComboBoxItem)page.LanguageBox.SelectedItem).Tag);
            Assert.AreEqual(region.TimeZone, ((ComboBoxItem)page.TimeZoneBox.SelectedItem).Tag);
            Assert.AreEqual(region.Label, page.Summary0.Text);
            var danger = page.FindResource("DangerBrush");
            Choose(page.LanguageBox, BrowserEnvironmentPage.Custom);
            page.CustomLanguage.Clear();
            Choose(page.TimeZoneBox, BrowserEnvironmentPage.Custom);
            page.CustomTimeZone.Clear();
            fixture.Layout();
            Assert.AreSame(danger, page.Summary1.Foreground);
            Assert.AreSame(danger, page.Summary2.Foreground);
            Choose(page.RegionBox, region.TimeZone);
            fixture.Layout();
            Assert.AreNotSame(danger, page.Summary1.Foreground);
            Assert.AreNotSame(danger, page.Summary2.Foreground);
            Choose(page.CookiesBox, BrowserEnvironmentCookies.BlockThirdParty);
            Choose(page.CameraBox, BrowserEnvironmentPermission.Block);
            Choose(page.PixelRatioBox, 1.25);
            Choose(page.ViewportBox, BrowserEnvironmentPage.Custom);
            page.ViewportWidthBox.Text = "";
            fixture.Layout();
            Assert.AreEqual(BrowserEnvironmentCookies.BlockThirdParty, ((ListBoxItem)page.CookiesBox.SelectedItem).Tag);
            Assert.AreEqual(((ListBoxItem)page.CameraBox.SelectedItem).Content, page.CameraLink.Content);
            Assert.AreEqual(((ComboBoxItem)page.PixelRatioBox.SelectedItem).Content, page.RatioLink.Content);
            Assert.IsTrue(BrowserEnvironmentPage.GetIncomplete(page.ViewportLink));
            Assert.AreSame(danger, page.Summary3.Foreground);
            Jump(page.ViewportLink, page.ViewportWidthBox);
            page.ViewportWidthBox.Text = "1270";
            page.ViewportHeightBox.Text = "";
            Jump(page.ViewportLink, page.ViewportHeightBox);
            page.ViewportHeightBox.Text = "720";
            Choose(page.TimeZoneBox, BrowserEnvironmentPage.Custom);
            page.CustomTimeZone.Text = "Asia/Taipei";
            Jump(page.ZoneLink, page.CustomTimeZone);
            Assert.IsTrue(page.SaveButton.IsEnabled);
            page.RandomMode.IsChecked = true;
            page.RandomMode.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            fixture.Layout();
            Jump(page.ZoneLink, page.RegionPool.Children.OfType<CheckBox>().First());
            Jump(page.WindowLink, page.SizePool.Children.OfType<CheckBox>().First());
            foreach (CheckBox box in page.RegionPool.Children) box.IsChecked = false;
            page.RegionPool.Children.OfType<CheckBox>().First().RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            fixture.Layout();
            Assert.IsTrue(BrowserEnvironmentPage.GetIncomplete(page.RegionLink));
            Assert.AreSame(danger, page.Summary0.Foreground);
            page.FixedMode.IsChecked = true;
            page.FixedMode.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            fixture.Layout();
            Assert.AreEqual("1270×720", page.Summary3.Text);
            Assert.AreEqual("Asia/Taipei", page.Summary2.Text);
        });

        [TestMethod]
        public void CompactTemplateSelectionFollowsIds() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory, compact: true);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            void Layout() => fixture.Layout();
            var templates = fixture.Open<BrowserEnvironmentPage>("environments");
            var random = store.BrowserEnvironments.Single(x => x.RandomizeOnLaunch);
            var fixedTemplate = store.BrowserEnvironments.Single(x => !x.RandomizeOnLaunch);
            Assert.IsTrue(templates.CompactTemplates.IsVisible);
            templates.CompactTemplates.SelectedValue = random.Id;
            Layout();
            Assert.AreEqual(random.Name, templates.NameBox.Text);
            Assert.IsTrue(templates.RandomMode.IsChecked);
            Assert.AreEqual(Visibility.Visible, templates.RegionOptions.Visibility);
            Assert.IsFalse(templates.GenerateButton.IsEnabled);
            templates.CompactTemplates.SelectedValue = fixedTemplate.Id;
            Assert.AreEqual(fixedTemplate.Name, templates.NameBox.Text);
            Assert.IsTrue(templates.FixedMode.IsChecked);
            Assert.IsTrue(templates.GenerateButton.IsEnabled);
            Assert.IsFalse(templates.SaveButton.IsEnabled);
        });

        [TestMethod]
        public void InvalidDuplicateAndCancelledNavigationKeepTheDraft() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            void Layout() => fixture.Layout();
            var templates = fixture.Open<BrowserEnvironmentPage>("environments");
            var selectedTemplate = templates.Templates.SelectedItem;
            var templateCount = store.BrowserEnvironments.Count;
            templates.NameBox.Text = "";
            templates.DuplicateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreSame(selectedTemplate, templates.Templates.SelectedItem);
            Assert.AreEqual("", templates.NameBox.Text);
            Assert.AreEqual(templateCount, store.BrowserEnvironments.Count);
            Assert.IsTrue(templates.DeleteButton.IsEnabled && templates.SaveButton.IsEnabled);
            templates.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new System.Action(() =>
                Application.Current.Windows.OfType<WorkspaceDialog>().Single().Close()));
            templates.CreateTemplate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.AreSame(selectedTemplate, templates.Templates.SelectedItem);
            templates.NameBox.Text = "copy";
            templates.DuplicateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(templateCount + 1, store.BrowserEnvironments.Count);
            Assert.IsFalse(templates.SaveButton.IsEnabled);
        });

        [TestMethod]
        public void PluginLoadingPinningAndGridUseLiveManifestData() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            void Layout() => fixture.Layout();
            var plugin = store.Plugins.First();
            var broken = new BrowserPlugin { Name = "broken", Path = Path.Combine(directory, "missing") };
            store.Plugins.Add(broken);
            manager.NavigateTo("plugins");
            Layout();
            var plugins = (PluginsPage)manager.ContentFrame.Content;
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!plugins.Loading.IsCompleted && timeout.Elapsed < System.TimeSpan.FromSeconds(10)) Layout();
            Assert.IsTrue(plugins.Loading.IsCompleted);
            plugins.Loading.GetAwaiter().GetResult();
            Assert.IsTrue(plugins.PluginList.Items.Count >= 3);
            plugins.Query.Text = broken.Name;
            Layout();
            Assert.IsFalse(plugins.DetailPin.IsEnabled);
            Assert.IsFalse(plugins.DetailLoad.IsEnabled);
            plugins.Query.Text = plugin.Name;
            Layout();
            plugins.DetailLoad.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.IsFalse(plugin.Enabled);
            Assert.AreEqual(false, plugin.PinToToolbar);
            Assert.AreEqual(false, plugins.DetailPin.IsChecked);
            plugins.DetailPin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.IsTrue(plugin.Enabled);
            Assert.AreEqual(true, plugins.DetailLoad.IsChecked);
            Assert.AreEqual(true, plugin.PinToToolbar);
            plugins.Query.Clear();
            Assert.IsTrue(plugins.Preview.Items.Count >= 1);
            Assert.IsTrue(plugins.PluginList.IsVisible);
            plugins.Query.Text = store.Plugins.Single(x => x.ManifestVersion == 2).Name;
            Assert.AreEqual(1, plugins.PluginList.Items.Count);
            plugins.Query.Clear();
            plugins.LayoutMode.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Layout();
            Assert.IsFalse(plugins.Columns.IsVisible);
        });

        [TestMethod]
        public void ProxySelectionFollowsIdAndRejectsInvalidPorts() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory, compact: true);
            var manager = fixture.Manager;
            var store = fixture.Store;
            void Layout() => fixture.Layout();
            manager.NavigateTo("launch");
            Layout();
            var network = (ProxyLaunchPage)manager.ContentFrame.Content;
            Assert.AreEqual(2, network.RecentProxyList.Items.Count);
            network.CompactNetworks.SelectedValue = store.Settings.RecentProxyPresets.First().Id;
            Layout();
            Assert.IsTrue(network.Editor.IsVisible);
            Assert.IsTrue(network.ExitButton.IsVisible);
            Assert.IsTrue(network.CompactNetworks.IsVisible);
            network.CompactNetworks.SelectedValue = store.Settings.RecentProxyPresets.Last().Id;
            Layout();
            Assert.AreEqual("8080", network.PortBox.Text);
            network.CompactNetworks.SelectedValue = store.Settings.RecentProxyPresets.First().Id;
            Layout();
            Layout();
            Assert.IsTrue(network.HostBox.IsVisible);
            var currentServer = store.Settings.PresetProxyServer;
            var oldPort = network.PortBox.Text;
            network.PortBox.Text = "65536";
            network.CheckButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.IsFalse(network.Results.HasItems);
            network.ExitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNull(network.CopyExit.Tag);
            Assert.AreEqual(currentServer, store.Settings.PresetProxyServer);
            network.PortBox.Text = oldPort;
            Assert.IsTrue(network.CheckButton.IsEnabled);
            Assert.AreEqual("", network.ExitResult.Text);
        });

        [TestMethod]
        [Timeout(20000)]
        public Task CheckButtonDisplaysRealConnectAndTargetFailure() => WpfTestHost.RunAsync(async directory =>
        {
            using var fixture = new WorkspaceFixture(directory, targets: new[] { new Uri("http://target.test/health") });
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var preset = fixture.Store.Settings.RecentProxyPresets.First();
                preset.Server = $"http://{listener.LocalEndpoint}";
                var network = fixture.Open<ProxyLaunchPage>("launch");
                network.RecentProxyList.SelectedValue = preset.Id;
                fixture.Layout();
                var accepted = listener.AcceptTcpClientAsync();
                network.CheckButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreSame(accepted, await Task.WhenAny(accepted, Task.Delay(5000)));
                using var client = await accepted;
                using var stream = client.GetStream();
                StringAssert.StartsWith(await ProxyDiagnosticTests.ReadHeadersAsync(stream), "CONNECT target.test:80 HTTP/1.1");
                await ProxyDiagnosticTests.SendAsync(stream, "HTTP/1.1 200 OK\r\n\r\n");
                StringAssert.StartsWith(await ProxyDiagnosticTests.ReadHeadersAsync(stream), "HEAD /health HTTP/1.1");
                await ProxyDiagnosticTests.SendAsync(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
                var timeout = System.Diagnostics.Stopwatch.StartNew();
                while (!network.CheckButton.IsEnabled && timeout.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
                fixture.Layout();
                Assert.IsTrue(network.CheckButton.IsEnabled);
                Assert.AreEqual(403, fixture.Store.ReportFor(preset)?.Details.Single().TargetStatus);
                Assert.AreEqual(4, network.Stages.Children.Count);
                Assert.IsTrue(AppearanceTests.Descendants(network.Stages).OfType<TextBlock>().Any(x => x.Text == "无需认证"));
                Assert.AreEqual(1, network.Results.Items.Count);
                Assert.IsTrue(network.StageNote.IsVisible);
                Assert.IsTrue(network.FailureBanner.IsVisible);
            }
            finally { listener.Stop(); }
        });

        [TestMethod]
        public void DefaultNetworkFlowsIntoTheCreationSheet() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            void Layout() => fixture.Layout();
            var network = fixture.Open<ProxyLaunchPage>("launch");
            network.DefaultAsk.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            manager.OpenNew();
            Layout();
            Assert.AreEqual(IdentityNetwork.Ask, manager.CreateView.Network.Mode);
            Assert.ThrowsExactly<InvalidOperationException>(() => manager.CreateView.Network.Resolve());
            manager.CloseSheet();
            network.DefaultProxy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.IsTrue(network.DefaultProxyList.IsVisible);
            var chosen = fixture.Store.Settings.RecentProxyPresets.Last();
            network.DefaultProxyList.SelectedValue = chosen.Id;
            Layout();
            Assert.AreEqual(chosen.Id, fixture.Store.Settings.NewIdentityProxyId);
            Assert.AreEqual(Visibility.Collapsed, network.DirectMark.Visibility);
            fixture.Store.SelectProxyPreset(fixture.Store.Settings.RecentProxyPresets.First());
            manager.OpenNew();
            Layout();
            Assert.AreSame(chosen, manager.CreateView.Network.Resolve());
            manager.CloseSheet();
            network.DefaultDirect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNull(fixture.Store.Settings.NewIdentityProxyId);
            Assert.AreEqual(Visibility.Collapsed, network.DefaultProxyList.Visibility);
            Assert.AreEqual(Visibility.Visible, network.DirectMark.Visibility);
        });

        [TestMethod]
        public void RemovingIdentityDefaultRequiresAnotherChoice() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            var chosen = store.Settings.RecentProxyPresets.Last();
            store.SetNewIdentityNetwork(IdentityNetwork.Proxy, chosen.Id);
            var copy = store.Settings.Clone();
            Assert.AreEqual(chosen.Id, copy.NewIdentityProxy?.Id);
            store.RemoveProxyPreset(chosen);
            Assert.AreEqual(IdentityNetwork.Ask, store.Settings.NewIdentityNetwork);
            Assert.IsNull(store.Settings.NewIdentityProxyId);
            Assert.ThrowsExactly<InvalidOperationException>(() => store.SetNewIdentityNetwork(IdentityNetwork.Proxy, chosen.Id));
        });

        [TestMethod]
        public void PastingCredentialsDoesNotChangeTheDefault() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            var currentServer = store.Settings.PresetProxyServer;
            var newProxy = ProxyLaunchPage.ParsePaste("https://u%2B1:p%40ss@localhost:8123");
            Assert.IsNotNull(newProxy);
            Assert.AreEqual("u+1", newProxy!.Username);
            Assert.AreEqual("p@ss", newProxy.Password);
            Assert.IsNull(ProxyLaunchPage.ParsePaste("https://user:pw@localhost:8123/path"));
            store.SaveProxyPreset(newProxy, "");
            Assert.AreEqual(currentServer, store.Settings.PresetProxyServer);
            Assert.AreEqual(newProxy.Id, store.Settings.RecentProxyPresets[0].Id);
        });
    }
}
