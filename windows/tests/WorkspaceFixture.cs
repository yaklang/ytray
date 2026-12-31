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
    internal sealed class WorkspaceFixture : IDisposable
    {
        internal InstanceStore Store { get; }
        internal ManagerView Manager { get; }
        internal InstancesPage Identities { get; }
        internal BrowserInstance First => Store.Instances.First();

        internal WorkspaceFixture(string directory, bool compact = false, Uri[]? targets = null)
        {
            Store = DesignCaptureService.CreateReviewStore(Path.Combine(directory, "workspace"), targets);
            Manager = new ManagerView(Store, new LaunchAtLoginManager(new PreviewLaunchAtLoginBackend()))
            {
                ShowInTaskbar = false, ShowActivated = false, Left = -4000, Top = 0,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            if (compact) { Manager.Width = Manager.MinWidth; Manager.Height = Manager.MinHeight; }
            Manager.Show();
            Layout();
            Identities = (InstancesPage)Manager.ContentFrame.Content;
        }

        internal void Layout() => Manager.Dispatcher.Invoke(Manager.UpdateLayout, DispatcherPriority.ApplicationIdle);

        internal T Open<T>(string page) where T : Page
        {
            Manager.NavigateTo(page);
            Layout();
            return (T)Manager.ContentFrame.Content;
        }

        internal void AddSession(Guid client)
        {
            First.Mode = LaunchMode.Quick;
            First.SettingsSnapshot!.ProxyServer = Store.Settings.RecentProxyPresets.First().Server;
            Store.ToggleIdentityTag(First, "生产");
            Store.ToggleIdentityTag(Store.Instances.Skip(1).First(), "测试");
            Store.RecordBrowserActivity(First.Id, client, "test-agent", "read");
            Store.RecordBrowserActivity(First.Id, client, "test-agent", "click");
            Layout();
        }

        public void Dispose()
        {
            Manager.Close();
            Layout();
            Store.Dispose();
        }

        internal static void AddLibraryFixtures(InstanceStore store, string directory)
        {
            store.SaveBrowserEnvironment(new BrowserEnvironment
            {
                Name = "本地开发", Network = BrowserEnvironmentNetwork.SavedProxy,
                ProxyPresetId = store.Settings.RecentProxyPresets[0].Id,
                Language = "zh-CN", TimeZone = "Asia/Shanghai",
                ViewportWidth = 1200, ViewportHeight = 680, WindowWidth = 1280, WindowHeight = 800
            });
            store.SaveBrowserEnvironment(new BrowserEnvironment
            {
                Name = "多地区测试", RandomizeOnLaunch = true
            });
            foreach (var (name, manifestVersion) in new[] { ("页面标注", 3), ("示例翻译", 3), ("旧版测试插件", 2) })
            {
                var path = Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
                File.WriteAllText(Path.Combine(path, "manifest.json"), Newtonsoft.Json.JsonConvert.SerializeObject(new
                {
                    name, version = "1.0.0", manifest_version = manifestVersion,
                    permissions = new[] { "tabs", "storage", "activeTab" }
                }));
                store.AddPlugin(path);
            }
            store.Plugins[0].PinToToolbar = true;
            store.UpdatePlugin(store.Plugins[0]);
        }

    }
}
