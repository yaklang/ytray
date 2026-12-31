#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Windows;
using YTray.Views.Pages;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    public class ActivityTests
    {
        [TestMethod]
        public Task FailedDeferredSaveRetriesWithoutAnotherEdit() => WpfTestHost.RunAsync(async directory =>
        {
            using var store = new InstanceStore(directory, false, false);
            var path = StatePersistence.StatePath(directory);
            StatePersistence.Save(directory, new PersistedState());
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var watcher = new FileSystemWatcher(directory, "state.json.tmp"))
            using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // File.Replace cannot replace the locked destination. The failed attempt
                // removes the temporary file before returning to the dispatcher.
                watcher.Deleted += (_, __) => failed.TrySetResult(true);
                watcher.EnableRaisingEvents = true;
                store.RecordProxyCheck(false);
                Assert.AreSame(failed.Task, await Task.WhenAny(failed.Task, Task.Delay(6000)));
                Assert.AreEqual(0, StatePersistence.Load(directory)!.Activities.Count);
            }
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline && StatePersistence.Load(directory)?.Activities.Count != 1)
                await Task.Delay(50);
            var saved = StatePersistence.Load(directory)!.Activities.Single();
            Assert.AreEqual(store.Activities.Single().Id, saved.Id);
        });

        [TestMethod]
        public void RestartDropsPrivateTraceAndRetainsActivity() => WpfTestHost.Run(directory =>
        {
            var client = Guid.NewGuid();
            using (var store = new InstanceStore(directory, false, false))
            {
                var identity = new BrowserInstance();
                store.Instances.Add(identity);
                store.RecordBrowserActivity(identity.Id, client, "private-agent", "read");
                Assert.AreEqual(1, store.Activities.Single().Step);
            }
            var json = JObject.Parse(File.ReadAllText(StatePersistence.StatePath(directory)));
            var entry = (JObject)json["Activities"]![0]!;
            foreach (var key in new[] { "ClientId", "ClientName", "Step" }) Assert.IsNull(entry.Property(key));
            entry["Step"] = 3;
            File.WriteAllText(StatePersistence.StatePath(directory), json.ToString());
            using var restored = new InstanceStore(directory, false, false);
            var page = new ActivityPage(restored);
            page.Filter(null);
            var row = page.Events.Items.OfType<ActivityPage.Entry>().Single();
            Assert.AreEqual("read", row.Title);
            Assert.IsNull(row.ClientId);
            Assert.AreEqual(0, row.Step);
            Assert.AreEqual(Visibility.Collapsed, row.HasTrace);
            Assert.AreEqual(0, restored.RecentBrowserActions().Length);
        });

        [TestMethod]
        public void FailedLaunchPublishesTheReturnToIdle() => WpfTestHost.Run(directory =>
        {
            using var store = new InstanceStore(directory, false, false);
            var phases = new System.Collections.Generic.List<BrowserLaunchPhase>();
            store.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(store.LaunchPhase)) phases.Add(store.LaunchPhase);
            };
            Assert.IsFalse(store.Launch(LaunchMode.Quick));
            CollectionAssert.AreEqual(new[] { BrowserLaunchPhase.Preparing, BrowserLaunchPhase.Idle }, phases);
        });

        [TestMethod]
        public void BurstNotifiesOnlyActivityObserversAndFlushesOnDispose()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-journal-" + Guid.NewGuid());
            try
            {
                using (var store = new InstanceStore(directory, false, false))
                {
                    var count = 0;
                    System.ComponentModel.PropertyChangedEventHandler listener = (_, args) =>
                    {
                        Assert.AreEqual(nameof(InstanceStore.Activities), args.PropertyName);
                        count++;
                    };
                    store.PropertyChanged += listener;
                    for (int i = 0; i < 64; i++) store.RecordProxyCheck(i % 2 == 0);
                    store.PropertyChanged -= listener;
                    Assert.AreEqual(64, count);
                    Assert.IsFalse(File.Exists(StatePersistence.StatePath(directory)));
                }
                Assert.AreEqual(64, StatePersistence.Load(directory)?.Activities.Count);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void SynchronousListenersReceiveCompleteBrowserSteps()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ytray-activity-" + Guid.NewGuid());
            try
            {
                using var store = new InstanceStore(directory, false, false);
                var identity = new BrowserInstance();
                store.Instances.Add(identity);
                var client = Guid.NewGuid();
                int received = 0;
                store.Activities.CollectionChanged += (_, change) =>
                {
                    if (change.NewItems == null) return;
                    var item = (IdentityActivity)change.NewItems[0];
                    Assert.AreEqual(client, item.ClientId);
                    Assert.AreEqual("client", item.ClientName);
                    Assert.AreEqual(++received, item.Step);
                };
                store.RecordBrowserActivity(identity.Id, client, "client", "read");
                store.RecordBrowserActivity(identity.Id, client, "client", "click");
                Assert.AreEqual(2, received);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void SessionStateIsIndependentOfHistoryAndFailuresDoNotNeedAnIdentity()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ytray-activity-" + Guid.NewGuid());
            try
            {
                using var store = new InstanceStore(directory, false, false);
                var identity = new BrowserInstance();
                store.Instances.Add(identity);
                var client = Guid.NewGuid();
                store.RecordBrowserActivity(identity.Id, client, "client", "first");
                store.Activities.Clear();
                store.RecordBrowserActivity(identity.Id, client, "client", "second", false);
                Assert.AreEqual(2, store.RecentBrowserActions()[0].Step);
                Assert.IsFalse(store.Activities[0].Succeeded);
                store.Instances.Clear();
                store.RecordBrowserActivity(null, client, "client", "third", false);
                Assert.AreEqual(0, store.RecentBrowserActions().Length);
                Assert.IsNull(store.Activities[0].InstanceId);
                Assert.AreEqual(ActivitySource.Mcp, store.Activities[0].Source);
                Assert.AreEqual(ActivityCategory.Browser, store.Activities[0].Category);
                Assert.IsFalse(store.Activities[0].Succeeded);
                store.RecordProxyCheck(false);
                Assert.AreEqual(ActivityCategory.Network, store.Activities[0].Category);
                Assert.IsNull(store.Activities[0].InstanceId);
                Assert.IsFalse(store.Activities[0].Succeeded);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void InstanceOmitsNullOverridesWithoutGlobalSerializerSettings()
        {
            var instance = new BrowserInstance { Tags = null!, PluginIDs = null! };
            var json = JObject.Parse(JsonConvert.SerializeObject(instance));
            foreach (var key in new[] { nameof(instance.PluginIDs), nameof(instance.Tags), nameof(instance.NextProxyId),
                nameof(instance.NextPluginIDs), nameof(instance.NextFlags) })
                Assert.IsNull(json.Property(key), key);
            instance.NextProxyId = Guid.Empty;
            Assert.IsNotNull(JObject.Parse(JsonConvert.SerializeObject(instance)).Property(nameof(instance.NextProxyId)));
        }
    }
}
