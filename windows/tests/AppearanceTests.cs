#nullable enable
using System;
using System.Collections.Generic;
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
using YTray.Views.Pages;

namespace YTray.Tests
{
    [TestClass]
    public class AppearanceTests
    {
        [TestMethod]
        public void ExistingWidgetControlsAndSettingsFollowThemeChanges()
        {
            WpfTestHost.Run(directory =>
            {
                var application = Application.Current;
                WidgetView? widget = null;
                Window? settingsWindow = null;
                using var store = new InstanceStore(directory, false, false);
                try
                {
                    store.Settings.ColorizeBrowserInstances = false;
                    foreach (var badge in new[] { "A", "B", "C", "D" })
                        store.Instances.Add(new BrowserInstance { Name = "Profile " + badge, DockBadge = badge });
                    widget = new WidgetView(store);
                    widget.Show();
                    widget.RefreshAndMeasure();
                    var settings = new SettingsPage(store);
                    settingsWindow = new Window { Content = settings, Width = 1268, Height = 800 };
                    settingsWindow.Show();
                    Assert.IsFalse(settings.ColorizeCheck.IsChecked == true);
                    settings.ColorizeCheck.IsChecked = true;
                    Assert.IsTrue(settings.Commit());
                    Assert.IsTrue(store.Settings.ColorizeBrowserInstances);

                    var primary = Descendants(settings).OfType<Button>()
                        .Single(button => button.Style == application.FindResource("PagePrimary"));
                    foreach (var (property, key) in new[] { (UIElement.IsMouseOverProperty, "AccentHoverBrush"),
                        (ButtonBase.IsPressedProperty, "AccentPressedBrush") })
                    {
                        var trigger = primary.Template.Triggers.OfType<Trigger>().Single(t => t.Property == property);
                        foreach (var setter in trigger.Setters.OfType<Setter>())
                            Assert.AreEqual(key, ((DynamicResourceExtension)setter.Value).ResourceKey);
                    }
                    Color ResourceColor(string key) => ((SolidColorBrush)application.FindResource(key + "Brush")).Color;
                    var statusColors = new[] { "AccentFill", "AccentHover", "AccentPressed", "BrandOrange", "Success", "Danger" };
                    var lightColors = statusColors.ToDictionary(key => key, ResourceColor);

                    // Reuse the same open controls, including materialized templates and a popup.
                    foreach (var theme in new[] { AppThemePreference.Dark, AppThemePreference.Light, AppThemePreference.Dark, AppThemePreference.System })
                    {
                        ThemeManager.SetPreference(theme);
                        foreach (var key in statusColors)
                        {
                            Assert.AreEqual(application.FindResource(key + "Color"), ResourceColor(key));
                            Assert.AreEqual(ThemeManager.IsDark, lightColors[key] != ResourceColor(key), key);
                        }
                        Assert.AreEqual(ResourceColor("AccentFill"), ((SolidColorBrush)primary.Background).Color);
                        widget.CancelPendingDismiss();
                        widget.SchemeCombo.IsDropDownOpen = true;
                        widget.Dispatcher.Invoke(() => widget.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                        var expected = ((SolidColorBrush)widget.FindResource("WidgetTextPrimaryBrush")).Color;
                        foreach (var focus in Descendants(widget).OfType<Button>().Where(b => Equals(b.ToolTip, "聚焦窗口")))
                            Assert.AreEqual(expected, ((SolidColorBrush)focus.Foreground).Color, "Focus icon must follow the live theme");
                        Assert.AreEqual(expected, ((SolidColorBrush)widget.RemarkBox.Foreground).Color);
                        Assert.AreEqual(((SolidColorBrush)widget.FindResource("WidgetBorderBrush")).Color,
                            ((SolidColorBrush)widget.RemarkBox.BorderBrush).Color);
                        foreach (var row in widget.RunningList.Items.Cast<BrowserInstancePresentation>())
                            Assert.AreEqual(BrowserIdentityColor.Brush(row.DockBadge).Color, row.IdentityBrush.Color);
                        widget.SchemeCombo.IsDropDownOpen = false;
                    }
                    Assert.AreEqual(4, Descendants(widget).OfType<Button>().Count(b => Equals(b.ToolTip, "聚焦窗口")));
                    VerifyComboBoxHitArea(settingsWindow);
                }
                finally { settingsWindow?.Close(); widget?.Close(); }
            });
        }

        [TestMethod]
        public void WidgetLayoutAndActions() => WpfTestHost.Run(WidgetLayoutVerification.Run);

        [TestMethod]
        public void ExtensionLaunchFallback() => WpfTestHost.Run(ExtensionFallbackVerification.Run);

        [TestMethod]
        public void ControlAccessAndToolContrast() => WpfTestHost.Run(directory =>
        {
            using var store = new InstanceStore(directory, false, false);
            ControlUiVerification.Run(store);
        });

        [TestMethod]
        public void WorkspacePagesFollowThemeChanges() => WpfTestHost.Run(WorkspaceThemeVerification.Run);

        internal static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }

        private static void VerifyComboBoxHitArea(Window host)
        {
            var combo = new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            combo.Items.Add(new ComboBoxItem { Content = "浏览器默认" });
            combo.SelectedIndex = 0;
            host.Content = combo;
            host.UpdateLayout();
            var toggle = Descendants(combo).OfType<ToggleButton>().Single();
            foreach (var x in new[] { 14, 120, 224 })
            {
                var hit = combo.InputHitTest(new Point(x, 18)) as DependencyObject;
                Assert.IsNotNull(hit);
                Assert.IsTrue(ReferenceEquals(hit, toggle) || toggle.IsAncestorOf(hit), "The value and arrow must both open the dropdown");
            }
        }

        [TestMethod]
        public void FrozenFloatingResourcesAreReplacedOnThemeChange()
        {
            var brush = new SolidColorBrush(Colors.White); brush.Freeze();
            var gradient = new LinearGradientBrush(Colors.White, Colors.White, 90); gradient.Freeze();
            var resources = new ResourceDictionary { ["WidgetTextPrimaryBrush"] = brush, ["WidgetSurfaceBrush"] = gradient };
            ThemeManager.ApplyLocalPalette(resources, true);
            Assert.AreNotSame(brush, resources["WidgetTextPrimaryBrush"]);
            Assert.AreNotSame(gradient, resources["WidgetSurfaceBrush"]);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FFE5E6E8"), ((SolidColorBrush)resources["WidgetTextPrimaryBrush"]).Color);
        }
    }
}
