#nullable enable
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;
using YTray.Views;
using YTray.Views.Pages;

namespace YTray.Tests
{
    internal static class WorkspaceThemeVerification
    {
        internal static void Run(string directory)
        {
            var output = Environment.GetEnvironmentVariable("YTRAY_REVIEW_DIRECTORY");
            using var store = DesignCaptureService.CreateReviewStore(Path.Combine(directory, "themes"));
            WorkspaceFixture.AddLibraryFixtures(store, store.ApplicationDirectory);
            var identity = store.RunningInstances[0];
            var client = Guid.NewGuid();
            store.RecordBrowserActivity(identity.Id, client, "Browser", "read");
            store.RecordBrowserActivity(identity.Id, client, "Browser", "click", false);
            var manager = new ManagerView(store, new LaunchAtLoginManager(new PreviewLaunchAtLoginBackend()))
            {
                Width = 1240, Height = 824, ShowInTaskbar = false, ShowActivated = false,
                Left = -4000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                manager.Show();
                foreach (var theme in new[] { AppThemePreference.Light, AppThemePreference.Dark })
                {
                    ThemeManager.SetPreference(theme);
                    foreach (var page in new[] { "launch", "plugins", "environments", "mcp", "system", "activity" })
                    {
                        manager.NavigateTo(page);
                        manager.Dispatcher.Invoke(manager.UpdateLayout, DispatcherPriority.ApplicationIdle);
                        var content = (Page)manager.ContentFrame.Content;
                        Assert.IsTrue(content.IsVisible, page);
                        if (content is PluginsPage plugins)
                        {
                            var timeout = System.Diagnostics.Stopwatch.StartNew();
                            while (!plugins.Loading.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
                                manager.Dispatcher.Invoke(manager.UpdateLayout, DispatcherPriority.ApplicationIdle);
                            Assert.IsTrue(plugins.Loading.IsCompleted);
                            plugins.Loading.GetAwaiter().GetResult();
                            Assert.IsTrue(plugins.PluginList.HasItems);
                        }
                        if (content is ActivityPage activity)
                        {
                            Assert.AreEqual(2, activity.Events.Items.Count);
                            var entry = (ActivityPage.Entry)activity.Events.Items[0];
                            Assert.AreEqual(Visibility.Visible, entry.HasTrace);
                            Assert.AreNotEqual(((ActivityPage.Entry)activity.Events.Items[1]).Key, entry.Key);
                        }
                        if (content is ProxyLaunchPage network)
                        {
                            network.CheckTargetBox.Text = "https://example.org";
                            Assert.IsFalse(network.Save.IsEnabled);
                            network.CheckTargetBox.Clear();
                        }
                        if (content is SystemControlPage control)
                        {
                            Assert.IsFalse(control.RevealToken.IsEnabled);
                            Assert.IsFalse(control.CopyToken.IsEnabled);
                            Assert.AreEqual(store.Settings.ShowControlBanner, control.ShowBanner.IsChecked);
                        }
                        if (content is McpPage mcp) Assert.IsFalse(mcp.CopyConfigButton.IsEnabled);
                        if (content is BrowserEnvironmentPage editor)
                        {
                            editor.BlockAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            foreach (var choice in new[] { editor.LocationBox, editor.CameraBox, editor.MicrophoneBox })
                                Assert.AreEqual(BrowserEnvironmentPermission.Block, ((ListBoxItem)choice.SelectedItem).Tag);
                            Assert.IsTrue(editor.ViewportShape.Width > 0 && editor.ScreenShape.Width > 0);
                        }
                        if (string.IsNullOrWhiteSpace(output)) continue;
                        Directory.CreateDirectory(output);
                        void Capture(string name)
                        {
                            manager.Dispatcher.Invoke(manager.UpdateLayout, DispatcherPriority.ApplicationIdle);
                            var image = new RenderTargetBitmap((int)manager.ActualWidth, (int)manager.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                            image.Render(manager);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(image));
                            using var stream = File.Create(Path.Combine(output, name + "-" + theme + ".png"));
                            encoder.Save(stream);
                        }
                        Capture(page);
                        if (content is ProxyLaunchPage proxies)
                        {
                            proxies.DefaultProxy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Capture("launch-proxy");
                            manager.OpenNew();
                            Capture("create-proxy");
                            manager.CloseSheet();
                            proxies.DefaultDirect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                    }
                }
            }
            finally { manager.Close(); }
        }
    }
}
