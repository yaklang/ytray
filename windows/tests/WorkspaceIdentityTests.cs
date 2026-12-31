#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
    public class WorkspaceIdentityTests
    {
        [TestMethod]
        public void ShellAndNavigationReflectAvailableIdentities() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            var identities = fixture.Identities;
            void Layout() => fixture.Layout();
            Assert.AreEqual(store.Instances.Count, identities.Identities.Items.Count);
            Assert.AreEqual("G", store.NextAvailableDockBadge());
            Assert.IsNotNull(System.Windows.Shell.WindowChrome.GetWindowChrome(manager));
            Assert.AreEqual(YTrayBuildInfo.ApplicationName, manager.Title);
            Assert.IsTrue(manager.ToolbarTitle.IsVisible && manager.SearchButton.IsVisible);
            Assert.IsTrue(manager.VersionButton.IsVisible);
            StringAssert.StartsWith(manager.UpdatePopupTitle.Text, manager.Title + " ");
            Assert.AreSame(manager.VersionButton, manager.UpdatePopup.PlacementTarget);
            manager.NavigateTo("instances");
            Layout();
            Assert.AreSame(identities, manager.ContentFrame.Content);
            store.Instances.Clear();
            identities.SetFilter("instances");
            Assert.IsTrue(identities.ListEmpty.IsVisible);
            Layout();
            Assert.AreEqual("0", manager.InstancesCount.Text);
        });

        [TestMethod]
        public void RecentSessionUpdatesIdentityWithoutPersistingClient() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            var identities = fixture.Identities;
            var first = fixture.First;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            Assert.IsTrue(identities.AgentBanner.IsVisible);
            Assert.AreEqual(2, store.Activities[0].Step);
            Assert.IsTrue(manager.McpCount.IsVisible);
            Assert.IsTrue(((BrowserInstancePresentation)identities.Identities.SelectedItem).RecentMcp);
            var stored = Newtonsoft.Json.JsonConvert.SerializeObject(store.Activities[0]);
            Assert.IsFalse(stored.Contains("test-agent"));
            Assert.IsFalse(stored.Contains(client.ToString()));
            var rows = identities.Identities.ItemsSource;
            for (var i = 0; i < 20; i++) store.RecordBrowserActivity(first.Id, client, "test-agent", "read");
            fixture.Layout();
            Assert.AreSame(rows, identities.Identities.ItemsSource);
            Assert.AreEqual(store.Activities[0], identities.RecentActivity.Items[0]);
            Assert.AreEqual(2, identities.RecentActivity.Items.Count);
            Assert.IsTrue(identities.ProxyChoice.IsChecked);
            Assert.AreEqual(first.Tags.Single(), identities.TagsButton.Content);
        });

        [TestMethod]
        [Timeout(15000)]
        public Task ExitButtonUsesSavedCredentialsWithoutCopyingThemIntoHistory() => WpfTestHost.RunAsync(async directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var preset = new ProxyPreset($"http://{listener.LocalEndpoint}", "", "fixture", "proxy-only");
                fixture.Store.RememberPresetProxy(preset, "");
                var launch = fixture.Store.QuickLaunchConfiguration(true)!.Snapshot();
                var snapshot = Newtonsoft.Json.Linq.JObject.FromObject(launch).ToObject<LaunchSettings>()!;
                Assert.AreEqual("", snapshot.ProxyPassword);
                var instance = fixture.First;
                instance.Mode = LaunchMode.Quick;
                instance.SettingsSnapshot = snapshot;
                var page = fixture.Identities;
                page.SelectIdentity(instance.Id);
                fixture.Layout();
                Assert.IsTrue(page.ExitButton.IsEnabled);
                var accepted = listener.AcceptTcpClientAsync();
                page.ExitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreSame(accepted, await Task.WhenAny(accepted, Task.Delay(5000)));
                using var client = await accepted;
                using var stream = client.GetStream();
                var headers = await ProxyDiagnosticTests.ReadHeadersAsync(stream);
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:proxy-only"));
                StringAssert.Contains(headers, "Proxy-Authorization: Basic " + token + "\r\n");
                await ProxyDiagnosticTests.SendAsync(stream, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!page.ExitButton.IsEnabled && DateTime.UtcNow < deadline) await Task.Delay(20);
                Assert.IsTrue(page.ExitButton.IsEnabled);
                Assert.AreEqual("", snapshot.ProxyPassword);
            }
            finally { listener.Stop(); }
        });

        [TestMethod]
        public void TagFiltersScopeTheSessionBanner() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var identities = fixture.Identities;
            var first = fixture.First;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            void Layout() => fixture.Layout();
            var identityJson = Newtonsoft.Json.JsonConvert.SerializeObject(first);
            var savedIdentity = Newtonsoft.Json.JsonConvert.DeserializeObject<BrowserInstance>(identityJson);
            CollectionAssert.AreEqual(first.Tags, savedIdentity!.Tags);
            manager.NavigateTo("production");
            Layout();
            Assert.AreEqual(1, identities.Identities.Items.Count);
            Assert.IsTrue(identities.AgentBanner.IsVisible);
            manager.NavigateTo("testing");
            Layout();
            Assert.AreEqual(1, identities.Identities.Items.Count);
            Assert.IsFalse(identities.AgentBanner.IsVisible);
        });

        [TestMethod]
        public void ActivityFiltersByClientAndAction() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var first = fixture.First;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            void Layout() => fixture.Layout();
            manager.ShowActivity(first);
            Layout();
            var activity = (ActivityPage)manager.ContentFrame.Content;
            Assert.AreEqual(first.Id, activity.Identities.SelectedValue);
            Assert.AreEqual(3, activity.Events.Items.Count);
            activity.Identities.SelectedValue = fixture.Store.Instances.Skip(1).First().Id;
            Assert.AreEqual(1, activity.Events.Items.Count);
            activity.Identities.SelectedValue = first.Id;
            Assert.AreEqual(3, activity.Events.Items.Count);
            activity.Query.Text = "test-agent";
            Assert.AreEqual(2, activity.Events.Items.Count);
            activity.Query.Text = "click";
            Assert.AreEqual(1, activity.Events.Items.Count);
            var exported = Newtonsoft.Json.Linq.JArray.Parse(activity.ExportJson()).Single();
            Assert.AreEqual("test-agent", (string?)exported["Client"]);
            Assert.AreEqual(((ActivityPage.Entry)activity.Events.Items[0]).Summary, (string?)exported["Summary"]);
            activity.Query.Clear();
            Assert.AreEqual(3, activity.Events.Items.Count);
            var source = activity.Events.ItemsSource;
            var entry = activity.Events.Items.OfType<ActivityPage.Entry>().First(x => x.Step > 0);
            activity.Events.ScrollIntoView(entry);
            fixture.Layout();
            var row = (ListBoxItem)activity.Events.ItemContainerGenerator.ContainerFromItem(entry);
            Assert.IsNotNull(row);
            var toggle = AppearanceTests.Descendants(row).OfType<Button>().First(x => x.DataContext == entry && x.IsVisible);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(Visibility.Visible, entry.Expanded);
            Assert.AreSame(source, activity.Events.ItemsSource);
        });

        [TestMethod]
        public void NetworkOverridesPreserveTheRunningSnapshot() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            var first = fixture.First;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            Assert.IsTrue(store.SetNextNetwork(first, false));
            Assert.AreEqual(System.Guid.Empty, first.NextProxyId);
            Assert.AreEqual("http://127.0.0.1:8083", first.SettingsSnapshot!.ProxyServer);
            Assert.IsTrue(store.SetNextNetwork(first, true));
            Assert.IsNull(first.NextProxyId);
        });

        [TestMethod]
        public void CreateIdentitySupportsDirectAndSavedNetworks() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            void Layout() => fixture.Layout();
            manager.OpenNew();
            Layout();
            Assert.AreEqual("G", manager.CreateView.Letter.Text);
            Assert.IsNotNull(manager.CreateView.Runtime.SelectedItem);
            var network = manager.CreateView.Network;
            Assert.IsTrue(network.IsVisible);
            Assert.AreEqual(IdentityNetwork.Direct, network.Mode);
            Assert.IsNull(network.Resolve());
            Assert.AreEqual(store.Settings.RecentProxyPresets.Count + 2, network.Items.Count);
            var chosen = store.Settings.RecentProxyPresets.Last();
            network.SelectedItem = network.Items.OfType<ComboBoxItem>().Single(x => x.Tag as Guid? == chosen.Id);
            Layout();
            Assert.AreEqual(IdentityNetwork.Proxy, network.Mode);
            Assert.AreSame(chosen, network.Resolve());
            Assert.AreEqual(IdentityNetwork.Direct, store.Settings.NewIdentityNetwork);
            Assert.IsNotNull(BrowserIconSource.ForRuntime(store.DefaultRuntime));
            Assert.IsTrue(BrowserIconSource.ForRuntime(null).IsFrozen);
            manager.CloseSheet();
        });

        [TestMethod]
        public void AddingAProxyKeepsTheIdentityDraftAndDoesNotChangeDefaults() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var library = fixture.Open<ProxyLaunchPage>("launch");
            var manager = fixture.Manager;
            manager.OpenNew();
            fixture.Layout();
            var form = manager.CreateView;
            form.IdentityName.Text = "Keep this";
            var picker = form.Network;
            var count = fixture.Store.Settings.RecentProxyPresets.Count;
            void OpenAdd(bool save)
            {
                var opened = false;
                picker.SelectedItem = picker.Items[picker.Items.Count - 1];
                manager.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    var dialog = manager.OwnedWindows.OfType<AddProxyDialog>().SingleOrDefault();
                    if (dialog == null) return;
                    opened = true;
                    if (save)
                    {
                        dialog.Address.Text = "https://proxy.test:8181";
                        dialog.Remark.Text = "Team";
                        dialog.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    if (dialog.IsVisible) dialog.Close();
                }));
                fixture.Layout();
                Assert.IsTrue(opened);
                Assert.AreEqual("Keep this", form.IdentityName.Text);
            }
            OpenAdd(false);
            Assert.AreEqual(IdentityNetwork.Direct, picker.Mode);
            Assert.AreEqual(count, fixture.Store.Settings.RecentProxyPresets.Count);
            OpenAdd(true);
            Assert.AreEqual("https://proxy.test:8181", picker.Resolve()?.Server);
            Assert.AreEqual(IdentityNetwork.Direct, fixture.Store.Settings.NewIdentityNetwork);
            manager.CloseSheet();
            fixture.Layout();
            Assert.AreEqual(count + 1, library.RecentProxyList.Items.Count);
        });

        [TestMethod]
        public void CommandSearchFindsHistoryByUrl() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            void Layout() => fixture.Layout();
            manager.OpenCommands();
            manager.Query.Text = "example.com/profile/F";
            Layout();
            Assert.AreEqual(1, manager.Results.Items.Count);
            manager.CloseSheet();
        });

        [TestMethod]
        public void HistoryAndRunningDetailsReflectStatus() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            var identities = fixture.Identities;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            void Layout() => fixture.Layout();
            manager.NavigateTo("sleeping");
            Layout();
            Assert.AreEqual(store.HistoryInstances.Count, identities.Identities.Items.Count);
            Assert.IsTrue(identities.RestoreDetailButton.IsVisible);
            Assert.IsTrue(identities.DirectLabel.IsVisible);
            Assert.IsFalse(identities.ProxyNode.IsVisible);
            manager.NavigateTo("running");
            ThemeManager.SetPreference(AppThemePreference.Dark);
            Layout();
            Assert.AreEqual(store.RunningInstances.Count, identities.Identities.Items.Count);
            Assert.IsTrue(identities.StopDetailButton.IsVisible);
            Assert.IsTrue(identities.ProxyNode.IsVisible);
        });

        [TestMethod]
        public void FlagOverridesAreValidatedBeforeNextLaunch() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            var identities = fixture.Identities;
            var first = fixture.First;
            void Layout() => fixture.Layout();
            identities.ArgumentsTab.IsChecked = true;
            Layout();
            Assert.IsTrue(identities.EngineCard.IsVisible);
            Assert.IsTrue(identities.FlagOverrides.IsVisible);
            var originalFlags = first.SettingsSnapshot!.AdditionalFlags;
            Assert.IsFalse(store.SetNextFlags(first, "--proxy-server=http://localhost:8000"));
            Assert.IsTrue(store.SetNextFlags(first, "--disable-notifications"));
            Assert.AreEqual("--disable-notifications", first.NextFlags);
            Assert.AreEqual(originalFlags, first.SettingsSnapshot!.AdditionalFlags);
            Assert.IsTrue(store.SetNextFlags(first, originalFlags));
            Assert.IsNull(first.NextFlags);
        });

        [TestMethod]
        public void PluginChangesAreScopedToNextLaunch() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            var identities = fixture.Identities;
            var first = fixture.First;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            void Layout() => fixture.Layout();
            identities.PluginsTab.IsChecked = true;
            Layout();
            Assert.IsTrue(identities.PluginChoices.Items.Count >= 3);
            var plugin = store.Plugins.First();
            store.SetNextPlugin(first, plugin.Id, true);
            Assert.IsTrue(first.NextPluginIDs!.Contains(plugin.Id));
            Assert.IsFalse(first.PluginIDs.Contains(plugin.Id));
            store.SetNextPlugin(first, plugin.Id, false);
            Assert.IsNull(first.NextPluginIDs);
        });

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void FilterAndNarrowLayoutPreserveNavigation(bool startCompact) => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory, compact: startCompact);
            var manager = fixture.Manager;
            var identities = fixture.Identities;
            var first = fixture.First;
            void Layout() => fixture.Layout();
            identities.OverviewTab.IsChecked = true;
            identities.SearchBox.Text = "no-match-uuid";
            Assert.IsNull(identities.Identities.SelectedItem);
            identities.SearchBox.Clear();
            // The OS can cap a window's initial width on small desktops. Size the
            // page at the split boundary, then let it follow the real minimum window.
            identities.Width = WorkspaceLayout.SplitPaneWidth;
            Layout();
            Assert.AreSame(first, ((BrowserInstancePresentation)identities.Identities.SelectedItem).Instance);
            Assert.IsTrue(identities.ListPane.IsVisible, "Split view must show the identity list.");
            Assert.IsTrue(identities.Inspector.IsVisible, $"Missing details at page width {identities.ActualWidth}.");
            Assert.IsTrue(identities.IdentityTitle.IsVisible, "Missing title after clearing the filter.");
            Assert.IsTrue(identities.StopDetailButton.IsVisible, "Missing stop action for a running identity.");

            identities.ClearValue(FrameworkElement.WidthProperty);
            manager.Width = manager.MinWidth;
            manager.Height = manager.MinHeight;
            Layout();
            Assert.IsTrue(identities.ListPane.IsVisible);
            Assert.IsFalse(identities.Inspector.IsVisible, $"Expected one pane at page width {identities.ActualWidth}.");
            identities.SelectIdentity(first.Id);
            Layout();
            Assert.IsFalse(identities.ListPane.IsVisible);
            Assert.IsTrue(identities.Inspector.IsVisible);
            Assert.IsTrue(identities.StopDetailButton.IsVisible);
            Assert.IsTrue(manager.ContentFrame.ClipToBounds);
            identities.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.IsTrue(identities.ListPane.IsVisible);
            Assert.IsFalse(identities.Inspector.IsVisible);
            Assert.AreSame(first, ((BrowserInstancePresentation)identities.Identities.SelectedItem).Instance);
        });
    }
}
