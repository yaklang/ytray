#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;
using YTray.Views;

namespace YTray.Tests
{
    internal static class WidgetLayoutVerification
    {
        internal static void Run(string root)
        {
            using (var store = WidgetReviewCapture.CreateStore(Path.Combine(root, "widget-layout")))
            {
                ThemeManager.SetPreference(AppThemePreference.Dark);
                var widget = new WidgetView(store, new LaunchAtLoginManager(new PreviewLaunchAtLoginBackend())) { IsProxyAdvancedExpanded = true };
                try
                {
                    widget.Show();
                    widget.RefreshAndMeasure();
                    WidgetReviewCapture.PrepareFullCapture(widget);
                    Assert.AreEqual(390, widget.ActualWidth, 0.01);
                    Assert.AreEqual(0, widget.InstanceScroll.ScrollableHeight, 0.5, "Full capture must show all instance rows without scrolling.");
                    Assert.AreEqual(248, widget.ProxyCard.ActualHeight, 0.01);
                    foreach (var input in new FrameworkElement[] { widget.SchemeCombo, widget.HostBox, widget.PortBox, widget.RemarkBox, widget.UsernameBox, widget.PasswordInput, widget.TargetBox })
                        Assert.AreEqual(28, input.ActualHeight, 0.01, input.Name);
                    Assert.AreEqual(28, widget.SaveBtn.ActualHeight, 0.01);
                    Assert.AreEqual(36, widget.DirectBtn.ActualHeight, 0.01);
                    Assert.AreEqual(32, widget.StartupBtn.ActualHeight, 0.01);
                    var surface = (LinearGradientBrush)widget.RootBorder.Background;
                    Assert.AreEqual((Color)widget.FindResource("FloatingTopColor"), surface.GradientStops[0].Color);
                    Assert.AreEqual((Color)widget.FindResource("FloatingBottomColor"), surface.GradientStops[1].Color);
                    Assert.AreSame(widget.FindResource("WidgetDeepBrush"), widget.ProxyCard.Background);
                    Assert.AreEqual(58, widget.ComputerControlCard.ActualHeight, 0.01);
                    Assert.AreEqual(38, widget.ComputerControlToggle.ActualWidth, 0.01);
                    Assert.AreEqual("复制电脑控制配置", widget.ComputerCopyLabel.Text);
                    var copyRight = widget.ComputerMcpButton.TranslatePoint(new Point(widget.ComputerMcpButton.ActualWidth, 0), widget).X;
                    var advancedLeft = widget.ComputerAdvancedButton.TranslatePoint(new Point(), widget).X;
                    Assert.IsTrue(copyRight < advancedLeft, "Copy configuration and advanced settings overlap");
                    widget.ComputerControlToggle.IsChecked = true;
                    Assert.IsFalse(store.SystemControl.IsEnabled, "Refreshing the visual switch must not grant desktop access");
                    widget.RefreshAndMeasure();
                    Assert.IsFalse(widget.ComputerControlToggle.IsChecked == true);

                    widget.SchemeCombo.ApplyTemplate();
                    var toggle = Descendants(widget.SchemeCombo).OfType<ToggleButton>().Single();
                    Assert.AreEqual(widget.SchemeCombo.ActualWidth, toggle.ActualWidth, 0.01, "The native toggle must fill the macOS-sized dropdown.");
                    foreach (var button in new[] { widget.CheckBtn, widget.SaveBtn, widget.DirectBtn, widget.ProxyBtn })
                    {
                        var content = (StackPanel)button.Content;
                        var desiredWidth = content.Children.OfType<FrameworkElement>().Sum(child => child.DesiredSize.Width);
                        Assert.IsTrue(desiredWidth <= button.ActualWidth - button.Padding.Left - button.Padding.Right,
                            button.Name + " must not clip its label.");
                    }

                    widget.HostBox.Text = "192.0.2.10";
                    widget.PortBox.Text = "8181";
                    widget.UsernameBox.Text = "review-user";
                    widget.PasswordInput.Password = "fixture-password";
                    widget.TargetBox.Text = "example.com";
                    widget.RefreshAndMeasure();
                    Assert.AreEqual("192.0.2.10", widget.HostBox.Text, "A background instance refresh must not discard a draft.");
                    Assert.AreEqual("fixture-password", widget.PasswordInput.Password);
                    widget.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual("http://192.0.2.10:8181", store.Settings.PresetProxyServer);
                    Assert.AreEqual("review-user", store.Settings.RecentProxyPresets[0].Username);
                    Assert.AreEqual("fixture-password", store.Settings.RecentProxyPresets[0].Password);
                    Assert.AreEqual("example.com", store.Settings.PresetProxyCheckTarget);
                    widget.ProxyHistoryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var menu = widget.ProxyHistoryBtn.ContextMenu;
                    Assert.IsNotNull(menu);
                    Assert.AreEqual(1, menu!.Items.Count);
                    widget.HostBox.Text = "unsaved.invalid";
                    ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.AreEqual("192.0.2.10", widget.HostBox.Text);
                    menu.IsOpen = false;

                    widget.AdvancedBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    widget.UpdateLayout();
                    Assert.AreEqual(50, widget.ProxyCard.ActualHeight, 0.01);
                    Assert.AreEqual(Visibility.Collapsed, widget.AdvancedPanel.Visibility);
                    widget.AdvancedBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    // The body scrolls on short/high-DPI screens; launch and manager remain reachable.
                    widget.MinHeight = 0;
                    widget.MaxHeight = 520;
                    widget.UpdateLayout();
                    Assert.IsTrue(widget.ActualHeight <= 520);
                    Assert.IsTrue(widget.InstanceScroll.ScrollableHeight > 0);
                    Assert.IsTrue(widget.InstanceScroll.ViewportHeight > 0);
                    Assert.IsTrue(widget.StartupBtn.TranslatePoint(new Point(0, widget.StartupBtn.ActualHeight), widget).Y <= widget.ActualHeight);
                    WidgetReviewCapture.PrepareFullCapture(widget);
                    Assert.IsTrue(widget.ActualHeight > 520, "Full capture must restore the unconstrained widget height.");
                    Assert.AreEqual(0, widget.InstanceScroll.ScrollableHeight, 0.5, "Full capture must show every row on a short CI desktop.");
                    store.Instances.Clear();
                    widget.RefreshAndMeasure();
                    widget.UpdateLayout();
                    Assert.AreEqual(Visibility.Visible, widget.RunningEmpty.Visibility);
                    Assert.AreEqual(Visibility.Visible, widget.HistoryEmpty.Visibility);
                    Assert.AreEqual(Visibility.Collapsed, widget.RunningList.Visibility);
                    Assert.IsFalse(widget.ClearHistoryBtn.IsEnabled);
                    var manager = new ManagerView(store, new LaunchAtLoginManager(new PreviewLaunchAtLoginBackend()))
                        { Left = -4000, Top = 0, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
                    widget.OpenManagerRequested += section => { manager.Show(); manager.NavigateTo(section!); };
                    try
                    {
                        widget.ComputerAdvancedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        manager.Dispatcher.Invoke(manager.UpdateLayout, DispatcherPriority.ApplicationIdle);
                        Assert.IsTrue(manager.IsVisible);
                        Assert.IsInstanceOfType(manager.ContentFrame.Content, typeof(YTray.Views.Pages.SystemControlPage));
                        widget.Show();
                        widget.McpSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        manager.Dispatcher.Invoke(manager.UpdateLayout, DispatcherPriority.ApplicationIdle);
                        Assert.IsInstanceOfType(manager.ContentFrame.Content, typeof(YTray.Views.Pages.McpPage));
                        Assert.IsFalse(manager.Overlay.IsVisible);
                    }
                    finally { manager.Close(); }
                    widget.Show();
                    widget.PinBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WidgetView.DismissForComputerUse();
                    Assert.IsFalse(widget.IsVisible, "Foreground computer use must dismiss even a pinned topmost popover before targeting another app");
                }
                finally { widget.Close(); }
            }
        }

        private static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
    }
}
