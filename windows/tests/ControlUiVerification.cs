#nullable enable
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;
using YTray.Views;
using YTray.Views.Pages;

namespace YTray.Tests
{
    internal static class ControlUiVerification
    {
        internal static void Run(InstanceStore store)
        {
            var host = new ManagerView(store, new LaunchAtLoginManager(new PreviewLaunchAtLoginBackend()))
                { ShowInTaskbar = false, ShowActivated = false, Left = -4000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual };
            host.Show();
            try {
                host.NavigateTo("mcp");
                host.Dispatcher.Invoke(() => host.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                var overview = (McpPage)host.ContentFrame.Content;
                Assert.IsFalse(overview.CopyConfigButton.IsEnabled);
                Assert.IsFalse(overview.CopyComputerButton.IsEnabled);
                Assert.IsFalse(overview.CopyCombinedButton.IsEnabled);
                Assert.AreEqual("复制 MCP 配置", overview.CopyCombinedLabel.Text);

                var stoppedStatus = store.McpStatusMessage;
                try
                {
                    store.SetMcpStatus(true, "YTray MCP fixture");
                    Assert.AreEqual("1 / 3 项服务运行中", overview.ActiveSummaryText.Text);
                    Assert.AreEqual("复制 1 个 MCP 配置", overview.CopyCombinedLabel.Text);
                    Assert.IsTrue(overview.CopyConfigButton.IsEnabled);
                    Assert.IsTrue(overview.CopyCombinedButton.IsEnabled);
                }
                finally { store.SetMcpStatus(false, stoppedStatus); }

                overview.ComputerToggle.IsChecked = true;
                Assert.IsFalse(store.SystemControl.IsEnabled, "Displaying the MCP page must not authorize computer control");
                host.NavigateTo("system");
                host.Dispatcher.Invoke(() => host.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                var page = (SystemControlPage)host.ContentFrame.Content;
                host.ShowTools(McpService.Computer);
                var mcp = (ToolCatalogView)host.ToolsSheet.Child;
                host.UpdateLayout();
                foreach (var theme in new[] { AppThemePreference.Dark, AppThemePreference.Light, AppThemePreference.Dark }) {
                    ThemeManager.SetPreference(theme);
                    mcp.Dispatcher.Invoke(() => { host.UpdateLayout(); mcp.UpdateLayout(); }, DispatcherPriority.ApplicationIdle);
                    Assert.IsTrue(mcp.Detail.IsVisible);
                    Assert.IsNotNull(mcp.ToolList.SelectedItem);
                    Assert.IsFalse(overview.CopyComputerButton.IsEnabled, "Stopped sessions must not copy a credential");
                    Assert.IsTrue(page.ToggleControlButton.TranslatePoint(new Point(0, page.ToggleControlButton.ActualHeight), host).Y < host.ActualHeight, "Master switch scrolled outside the visible area");
                    Assert.AreEqual(36, page.ToggleControlButton.ActualHeight, 0.5);
                    Assert.IsNull(page.FindName("DurationBox")); Assert.IsNull(page.FindName("ApplicationsList")); Assert.IsNull(page.FindName("ReadOnlyCheck"));
                    var item = (ListBoxItem)mcp.ToolList.ItemContainerGenerator.ContainerFromIndex(0);
                    Assert.IsNotNull(item);
                    var background = ((SolidColorBrush)((Border)item.Template.FindName("Row", item)).Background).Color;
                    var foreground = ((SolidColorBrush)item.FindResource("TextPrimaryBrush")).Color;
                    var ratio = (Math.Max(Luminance(foreground), Luminance(background)) + 0.05) / (Math.Min(Luminance(foreground), Luminance(background)) + 0.05);
                    Assert.IsTrue(ratio >= 4.5, "Rendered tool list contrast is unreadable: " + ratio);
                }
            } finally { host.Close(); }
        }
        private static double Luminance(Color c)
        {
            double Linear(byte b) { var value = b / 255.0; return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4); }
            return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        }
    }
}
