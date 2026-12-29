#nullable enable
using System;
using System.IO;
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
    public class WorkspaceNavigationTests
    {
        [TestMethod]
        public void StaleSessionsAreOmittedWhenAnIdentityDisappears() => WpfTestHost.Run(directory =>
        {
            using var store = DesignCaptureService.CreateReviewStore(Path.Combine(directory, "deleted-session"));
            var active = store.Instances.Where(x => x.Status == InstanceStatus.Running).Take(2).ToArray();
            foreach (var identity in active)
                store.RecordBrowserActivity(identity.Id, System.Guid.NewGuid(), "client", "read");
            var snapshot = store.RecentBrowserActions();
            Assert.AreEqual(2, snapshot.Length);
            var page = new McpPage(store);
            Assert.AreEqual(2, page.Sessions.Items.Count);
            store.Instances.Remove(active[0]);
            page.RefreshSessions(snapshot);
            Assert.AreEqual(1, page.Sessions.Items.Count);
            store.Instances.Remove(active[1]);
            page.RefreshSessions(snapshot);
            Assert.AreEqual(0, page.Sessions.Items.Count);
            Assert.AreEqual(Visibility.Visible, page.NoSessions.Visibility);
            Assert.AreEqual(0, new McpPage(store).Sessions.Items.Count);
        });

        [TestMethod]
        public void ToolCatalogSupportsServiceAndBilingualSearch() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            void Layout() => fixture.Layout();
            manager.NavigateTo("mcp");
            Layout();
            var mcp = (McpPage)manager.ContentFrame.Content;
            mcp.CatalogButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            var catalog = (ToolCatalogView)manager.ToolsSheet.Child;
            Assert.IsTrue(manager.ToolsSheet.IsVisible);
            Assert.IsFalse(manager.ContentFrame.IsEnabled);
            var count = catalog.ToolList.Items.Count;
            Assert.IsTrue(count > 0);
            catalog.ToolSearch.Text = "browser_open";
            Assert.IsTrue(catalog.ToolList.Items.Count > 0 && catalog.ToolList.Items.Count < count);
            catalog.ToolSearch.Text = McpToolTitles.Lookup("browser_open").Chinese;
            Assert.AreEqual("browser_open", catalog.ToolList.SelectedValue);
            catalog.ToolSearch.Text = "no-such-mcp-action";
            Assert.IsTrue(catalog.Empty.IsVisible);
            Assert.IsTrue(manager.CloseSheet());
            Assert.IsNull(manager.ToolsSheet.Child);
            Assert.IsTrue(manager.ContentFrame.IsEnabled);
            manager.ShowTools(McpService.Browser);
            Layout();
            catalog = (ToolCatalogView)manager.ToolsSheet.Child;
            Assert.IsTrue(catalog.ToolList.Items.Count > 0 && catalog.ToolList.Items.Count < count);
            Assert.AreEqual(true, catalog.Filters.Children.OfType<RadioButton>().Single(x => Equals(x.Tag, McpService.Browser)).IsChecked);
            Assert.IsTrue(manager.CloseSheet());
        });

        [TestMethod]
        public void ControlAndMcpPagesRoundTripThroughNavigation() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            void Layout() => fixture.Layout();
            var mcp = fixture.Open<McpPage>("mcp");
            mcp.ComputerSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.IsTrue(manager.NavSystem.IsSelected);
            Assert.IsFalse(manager.Overlay.IsVisible);
            var controls = (SystemControlPage)manager.ContentFrame.Content;
            controls.McpLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Assert.AreSame(mcp, manager.ContentFrame.Content);
            Assert.IsTrue(manager.SelectShortcut(8));
            Assert.IsTrue(manager.NavSystem.IsSelected);
            Assert.IsFalse(manager.SelectShortcut(manager.NavList.Items.Count));
            Layout();
            Assert.AreSame(controls, manager.ContentFrame.Content);
        });

        [TestMethod]
        public void SettingsConfirmationKeepsTheUnderlyingSheet() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory, compact: true);
            var manager = fixture.Manager;
            void Layout() => fixture.Layout();
            manager.NavigateTo("settings");
            Layout();
            Assert.IsTrue(manager.SettingsSheet.IsVisible);
            var settings = (SettingsPage)manager.SettingsFrame.Content;
            Assert.IsTrue(settings.General.IsVisible);
            Assert.IsTrue(settings.StartupSwitch.IsChecked == true);
            bool shown = false;
            manager.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new System.Action(() =>
            {
                var dialog = Application.Current.Windows.OfType<WorkspaceDialog>().Single();
                shown = dialog.Owner == manager && manager.Scrim.IsVisible && Panel.GetZIndex(manager.Scrim) > Panel.GetZIndex(manager.SettingsSheet);
                dialog.Cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            settings.StartupSwitch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(shown && settings.StartupSwitch.IsChecked == true);
            Assert.IsTrue(manager.Scrim.IsVisible && manager.SettingsSheet.IsVisible);
            Assert.AreEqual(0, Panel.GetZIndex(manager.Scrim));
            Assert.IsTrue(settings.Appearance.IsVisible);
            settings.AppearanceSection.IsSelected = true;
            Layout();
            Assert.IsTrue(settings.Appearance.IsVisible);
            Assert.IsFalse(settings.General.IsVisible);
            settings.LaunchSection.IsSelected = true;
            Layout();
            Assert.IsTrue(settings.HomeUrlBox.IsVisible);
            settings.IsolationSection.IsSelected = true;
            Layout();
            Assert.IsTrue(settings.ColorizeCheck.IsVisible);
            settings.UpdatesSection.IsSelected = true;
            Layout();
            Assert.IsTrue(settings.CheckUpdate.IsVisible);
            settings.DiagnosticsSection.IsSelected = true;
            Layout();
            Assert.IsTrue(settings.Diagnostics.IsVisible);
            Assert.IsTrue(manager.CloseSheet());
        });

        [TestMethod]
        public void RenameIsRecordedInActivity() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            void Layout() => fixture.Layout();
            store.RenameHistory(store.HistoryInstances.First(), "renamed");
            manager.NavigateTo("activity");
            Layout();
            Assert.AreEqual(store.Activities.Count, ((ActivityPage)manager.ContentFrame.Content).Events.Items.Count);
        });

        [TestMethod]
        public void RuntimeManifestUsesTheSuppliedVersion() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            void Layout() => fixture.Layout();
            store.AvailableVersions.Add(new MirrorVersion
            {
                Version = "150.0.0.0",
                Artifacts = { new MirrorArtifact { OS = "windows", Arch = RuntimeInstaller.Architecture, Format = "zip" } }
            });
            manager.NavigateTo("runtimes");
            Layout();
            var browsers = (RuntimePage)manager.ContentFrame.Content;
            Assert.IsTrue(browsers.ManifestStatus.IsVisible);
            Assert.IsNotNull(browsers.VersionCombo.SelectedItem);
        });

        [TestMethod]
        public void LiveSessionsAreListedOnTheMcpPage() => WpfTestHost.Run(directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var manager = fixture.Manager;
            var store = fixture.Store;
            var client = Guid.NewGuid();
            fixture.AddSession(client);
            void Layout() => fixture.Layout();
            manager.NavigateTo("mcp");
            Layout();
            Assert.AreEqual(store.RecentBrowserActions().Length,
                ((McpPage)manager.ContentFrame.Content).Sessions.Items.Count);
            manager.NavigateTo("system");
            Layout();
            Assert.IsTrue(((SystemControlPage)manager.ContentFrame.Content).ToggleControlButton.IsVisible);
        });
    }
}
