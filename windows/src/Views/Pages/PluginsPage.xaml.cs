#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using YTray.Core;
using YTray.Models;
using YTray.Native;

namespace YTray.Views.Pages
{
    public partial class PluginsPage : Page
    {
        private sealed class PluginRow
        {
            public BrowserPlugin Plugin { get; set; } = null!;
            public ImageSource? IconSource { get; set; }
            public string VersionLabel => $"v{Plugin.Version} · Manifest V{Plugin.ManifestVersion}";
        }

        private readonly InstanceStore _store;
        private bool _subscribed;
        private bool _refreshScheduled;
        private bool _suppressRefresh;
        private BrowserPlugin? _selected;

        public PluginsPage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            Refresh();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_subscribed) { _store.PropertyChanged += OnStorePropertyChanged; _subscribed = true; }
            Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!_subscribed) return;
            _store.PropertyChanged -= OnStorePropertyChanged;
            _subscribed = false;
        }

        private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsLoaded || _refreshScheduled || _suppressRefresh) return;
            _refreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _refreshScheduled = false;
                if (IsLoaded) Refresh();
            }), DispatcherPriority.Background);
        }

        private void Refresh()
        {
            var selectedId = _selected?.Id;
            var managedId = _store.ManagedExtension?.Id;
            PluginList.ItemsSource = _store.Plugins
                .OrderBy(plugin => plugin.Id == managedId ? 0 : 1)
                .ThenBy(plugin => plugin.CreatedAt)
                .Select(plugin => new PluginRow
                {
                    Plugin = plugin,
                    IconSource = PluginIconSource.FromPlugin(plugin),
                }).ToList();
            _selected = _store.Plugins.FirstOrDefault(p => p.Id == selectedId) ?? _store.Plugins.FirstOrDefault();
            PluginList.SelectedItem = PluginList.Items.Cast<PluginRow>()
                .FirstOrDefault(row => row.Plugin.Id == _selected?.Id);
            PluginCountLabel.Text = $"{_store.Plugins.Count} 个插件";
            PluginCountDot.Fill = (Brush)FindResource(_store.Plugins.Count == 0 ? "TextTertiaryBrush" : "SuccessBrush");
            var hasAnyPlugins = _store.Plugins.Count > 0;
            PluginEmpty.Visibility = hasAnyPlugins ? Visibility.Collapsed : Visibility.Visible;
            PluginList.Visibility = hasAnyPlugins ? Visibility.Visible : Visibility.Collapsed;
            if (DetailCardBorder != null)
            {
                DetailCardBorder.Visibility = hasAnyPlugins ? Visibility.Visible : Visibility.Collapsed;
                DetailGapColumn.Width = hasAnyPlugins ? new GridLength(16) : new GridLength(0);
                DetailCardColumn.Width = hasAnyPlugins ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            }
            RefreshDetails();
        }

        private void Add_Click(object s, RoutedEventArgs e)
        {
            try
            {
                var directories = FolderPicker.PickMultiple(Window.GetWindow(this),
                    "选择插件目录或浏览器扩展根目录（可多选）");
                if (directories.Count == 0) return;
                if (_store.AddPlugins(directories) == 0)
                    MessageBox.Show(_store.ErrorMessage ?? "没有找到有效的 Chrome 插件。",
                        "YTray", MessageBoxButton.OK, MessageBoxImage.Information);
                Refresh();
            }
            catch (Exception ex)
            {
                CrashGuard.Record("pick-plugin-folders", ex);
                MessageBox.Show("无法打开目录选择器：" + ex.Message,
                    "YTray", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).Tag is BrowserPlugin plugin) UpdatePlugin(plugin);
        }

        private void PinToToolbar_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).Tag is BrowserPlugin plugin) UpdatePlugin(plugin);
        }

        private void UpdatePlugin(BrowserPlugin plugin)
        {
            _suppressRefresh = true;
            try { _store.UpdatePlugin(plugin); }
            finally { _suppressRefresh = false; }
            RefreshDetails();
        }

        private void PluginSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            _selected = (PluginList.SelectedItem as PluginRow)?.Plugin;
            RefreshDetails();
        }

        private void RefreshDetails()
        {
            if (DetailName == null) return;
            var hasSelection = _selected != null;
            DetailContent.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
            DetailEmpty.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
            if (!hasSelection) return;
            DetailName.Text = _selected!.Name;
            DetailVersion.Text = $"v{_selected.Version} · Manifest V{_selected.ManifestVersion}";
            DetailPath.Text = _selected.Path;
            DetailPath.ToolTip = _selected.Path;
            DetailIcon.Source = PluginIconSource.FromPlugin(_selected);
            DetailState.Text = _selected.Enabled ? "已启用" : "已停用";
            DetailStateDot.Fill = (Brush)FindResource(_selected.Enabled ? "SuccessBrush" : "TextTertiaryBrush");
            var isManaged = _store.ManagedExtension?.Id == _selected.Id;
            DetailRemoveButton.Visibility = isManaged ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumnSpan(DetailOpenFolderButton, isManaged ? 3 : 1);
        }

        private void OpenSelectedFolder_Click(object sender, RoutedEventArgs e) { if (_selected != null) OpenFolder(_selected); }
        private void RemoveSelected_Click(object sender, RoutedEventArgs e) { if (_selected != null) _store.RemovePlugin(_selected); Refresh(); }

        private static void OpenFolder(BrowserPlugin plugin)
        {
            if (plugin == null || !Directory.Exists(plugin.Path)) return;
            try { Process.Start(new ProcessStartInfo { FileName = plugin.Path, UseShellExecute = true }); } catch { }
        }
    }
}
