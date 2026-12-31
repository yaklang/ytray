#nullable enable
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Models;
using YTray.Views.Pages;

namespace YTray.Tests
{
    [TestClass]
    public class PluginListTests
    {
        private static ToggleButton Switch(PluginsPage page, BrowserPlugin plugin, bool pin = false) =>
            AppearanceTests.Descendants(page.PluginList).OfType<ToggleButton>().Single(button =>
                ReferenceEquals(button.Tag, plugin) && button.Style == page.FindResource(pin ? "Pin" : "YTrayToggleSwitch"));

        private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        private static async Task SettleAsync(PluginsPage page)
        {
            // Include work queued by the store notification as well as the original click.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await page.Loading;
            page.UpdateLayout();
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public Task ToggleAndUndoKeepOtherSwitchesMounted(bool grid, bool pin) => WpfTestHost.RunAsync(async directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            var page = fixture.Open<PluginsPage>("plugins");
            await SettleAsync(page);
            if (grid)
            {
                Click(page.LayoutMode);
                await SettleAsync(page);
            }

            var other = store.Plugins[0];
            var target = store.Plugins[1];
            var original = Switch(page, other);
            var row = AppearanceTests.Descendants(page.PluginList).OfType<DockPanel>()
                .Single(panel => panel.Name == "Row" && panel.DataContext == original.DataContext);
            Assert.AreEqual(grid, !double.IsNaN(row.Width));
            var preview = page.Preview.Items.Count;
            var changes = 0;
            store.Plugins.CollectionChanged += (_, _) => changes++;
            ((INotifyCollectionChanged)page.PluginList.Items).CollectionChanged += (_, _) => changes++;
            Click(Switch(page, target, pin));
            await SettleAsync(page);

            Assert.AreEqual(0, changes, "Changing a switch must leave the store collection and unfiltered list intact.");
            Assert.AreSame(original, Switch(page, other));
            Assert.IsTrue(original.IsChecked);
            Assert.AreSame(target, page.DetailLoad.Tag);
            Assert.AreEqual(pin, page.DetailLoad.IsChecked);
            Assert.AreEqual(pin, page.DetailPin.IsChecked);
            Assert.AreEqual(preview + (pin ? 1 : 0), page.Preview.Items.Count);
            Assert.IsTrue(page.Pending.IsVisible);

            Click(AppearanceTests.Descendants(page.Pending).OfType<Button>().Single());
            await SettleAsync(page);
            Assert.AreEqual(0, changes);
            Assert.AreSame(original, Switch(page, other));
            Assert.IsTrue(Switch(page, target).IsChecked);
            Assert.IsFalse(Switch(page, target, true).IsChecked);
            Assert.AreEqual(preview, page.Preview.Items.Count);
            Assert.IsFalse(page.Pending.IsVisible);
        });

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public Task FilteredToggleRemovesOnlyTheAffectedRow(bool pin) => WpfTestHost.RunAsync(async directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            var other = store.Plugins[1];
            other.SetPinned(true);
            store.UpdatePlugin(other);
            var page = fixture.Open<PluginsPage>("plugins");
            Click(pin ? page.Filter2 : page.Filter1);
            await SettleAsync(page);

            var original = Switch(page, other);
            var count = page.PluginList.Items.Count;
            Assert.AreSame(store.Plugins[0], page.DetailLoad.Tag);
            Click(pin ? page.DetailPin : page.DetailLoad);
            await SettleAsync(page);

            Assert.AreEqual(count - 1, page.PluginList.Items.Count);
            Assert.AreSame(original, Switch(page, other));
            Assert.AreSame(other, page.DetailLoad.Tag);
            Assert.IsTrue(page.DetailPin.IsChecked);
            Assert.AreEqual(1, page.Preview.Items.Count);
        });

        [TestMethod]
        public Task ReimportReplacesTheSelectedPluginEvenWhenItsIdIsReused() => WpfTestHost.RunAsync(async directory =>
        {
            using var fixture = new WorkspaceFixture(directory);
            var store = fixture.Store;
            WorkspaceFixture.AddLibraryFixtures(store, directory);
            var page = fixture.Open<PluginsPage>("plugins");
            await SettleAsync(page);
            var old = (BrowserPlugin)page.DetailLoad.Tag;
            var other = store.Plugins[1];
            var original = Switch(page, other);
            File.WriteAllText(Path.Combine(old.Path, "manifest.json"),
                @"{""name"":""Updated"",""version"":""2.0"",""manifest_version"":3,""permissions"":[""tabs""]}");
            store.AddPlugin(old.Path);
            await SettleAsync(page);

            var current = store.Plugins.Single(p => p.Id == old.Id);
            Assert.AreNotSame(old, current);
            Assert.AreSame(current, page.DetailLoad.Tag);
            Assert.AreEqual(1, page.Permissions.Children.Count);
            Assert.AreSame(original, Switch(page, other));
        });
    }
}
