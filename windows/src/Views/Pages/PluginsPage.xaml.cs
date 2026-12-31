#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
            public BrowserPlugin Plugin { get; }
            public PluginMetadata Metadata { get; }
            public ImageSource? IconSource => Metadata.Icon;
            public string Initial => Plugin.Name.Length == 0 ? "?" : Plugin.Name.Substring(0, 1).ToUpperInvariant();
            public string VersionLabel => $"v{Plugin.Version} · MV{Plugin.ManifestVersion} · {(Managed ? "内置" : "本地目录")}";
            public string Flag => Error.Length > 0 ? "无法加载" : Plugin.ManifestVersion == 2 ? "MV2" : Managed ? "内置" : "";
            public bool Managed { get; }
            public string Description => Error.Length > 0 ? Error : Metadata.Description;
            public string Error => Metadata.Error;
            public bool CanChange => Error.Length == 0;
            public string ExtensionId => Metadata.ExtensionId;
            public string[] Permissions => Metadata.Permissions;

            public PluginRow(BrowserPlugin plugin, bool managed, PluginMetadata metadata)
            {
                Plugin = plugin;
                Managed = managed;
                Metadata = metadata;
            }
        }

        private readonly InstanceStore _store;
        private readonly ObservableCollection<PluginRow> _visible = new();
        private readonly ObservableCollection<PluginRow> _pinned = new();
        private bool _subscribed;
        private Dictionary<Guid, (bool Enabled, bool? Pinned)> _before => _store.PluginUndo;
        private PluginRow[] _rows = Array.Empty<PluginRow>();
        private int _filter;
        private bool _grid;
        private PluginRow? Selected => PluginList.SelectedItem as PluginRow;

        public PluginsPage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            PluginList.ItemsSource = _visible;
            Preview.ItemsSource = _pinned;
            WorkspaceLayout.Observe(this, layout =>
            {
                DropArea.Visibility = layout.Compact && layout.Short ? Visibility.Collapsed : Visibility.Visible;
                DetailCardBorder.Height = layout.Compact ? (layout.Short ? 164 : 200) : double.NaN;
                DetailWidth.Width = new GridLength(layout.Compact ? 0 : layout.Wide ? 326 : 292);
                WorkspaceLayout.ArrangeCards(PluginListCard, DetailCardBorder, layout.Compact);
            });
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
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
            ++_refreshVersion;
        }

        private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(InstanceStore.Instances))
                Dispatcher.BeginInvoke(new Action(RefreshUsage), DispatcherPriority.Background);
            else if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(InstanceStore.Plugins))
                Refresh();
        }

        private int _refreshVersion;
        internal Task Loading { get; private set; } = Task.CompletedTask;

        private void Refresh()
        {
            // A batch such as Undo can save several plugins in one dispatcher turn.
            var version = ++_refreshVersion;
            Loading = Dispatcher.InvokeAsync(() => RefreshAsync(version), DispatcherPriority.Background).Task.Unwrap();
            CrashGuard.Observe(Loading, "plugin-metadata");
        }

        private async Task RefreshAsync(int version)
        {
            if (version != _refreshVersion) return;
            var managed = _store.ManagedExtension?.Id;
            var plugins = _store.Plugins.OrderByDescending(p => p.Id == managed).ThenBy(p => p.CreatedAt).ToArray();
            var metadata = await Task.WhenAll(plugins.Select(PluginMetadata.ForAsync));
            if (version != _refreshVersion) return;

            // Switches bind to BrowserPlugin.PropertyChanged. Reimport can reuse an ID
            // with a different plugin or manifest, so ID equality alone is insufficient.
            var existing = _rows.ToLookup(row => row.Plugin.Id);
            _rows = plugins.Select((plugin, index) =>
            {
                var isManaged = plugin.Id == managed;
                return existing[plugin.Id].FirstOrDefault(row => ReferenceEquals(row.Plugin, plugin) &&
                    row.Managed == isManaged && ReferenceEquals(row.Metadata, metadata[index]))
                    ?? new PluginRow(plugin, isManaged, metadata[index]);
            }).ToArray();
            RefreshFilter();
            RefreshUsage();
        }

        // Keep surviving containers mounted. Resetting ItemsSource replays the
        // checked animation on every enabled switch, even on unrelated rows.
        private static void SyncRows(ObservableCollection<PluginRow> current, PluginRow[] desired)
        {
            if (current.SequenceEqual(desired)) return;
            var keep = new HashSet<PluginRow>(desired);
            for (int i = current.Count - 1; i >= 0; --i)
                if (!keep.Contains(current[i])) current.RemoveAt(i);

            for (int i = 0; i < desired.Length; ++i)
            {
                var row = desired[i];
                if (i < current.Count && current[i] == row) continue;
                int from = i == current.Count ? -1 : current.IndexOf(row);
                if (from < 0) current.Insert(i, row);
                else current.Move(from, i);
            }
        }

        private void RefreshFilter()
        {
            var selectedId = Selected?.Plugin.Id;
            var query = Query.Text.Trim();
            Placeholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool Matches(PluginRow row, int filter) => filter switch
            {
                1 => row.Plugin.Enabled, 2 => row.Plugin.PinToToolbar == true, 3 => row.Managed,
                4 => row.Error.Length > 0 || row.Plugin.ManifestVersion == 2, _ => true
            };
            var filters = new[] { Filter0, Filter1, Filter2, Filter3, Filter4 };
            var titles = new[] { "全部", "默认加载", "已固定", "内置", "需处理" };
            for (var i = 0; i < filters.Length; i++) filters[i].Content = titles[i] + " " + _rows.Count(row => Matches(row, i));
            var rows = _rows.Where(row => Matches(row, _filter) &&
                (row.Plugin.Name + " " + row.Description + " " + row.ExtensionId).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            SyncRows(_visible, rows);
            PluginList.SelectedItem = rows.FirstOrDefault(row => row.Plugin.Id == selectedId) ?? rows.FirstOrDefault();
            SyncRows(_pinned, _rows.Where(row => row.Plugin.Enabled && row.Plugin.PinToToolbar == true && row.CanChange).ToArray());
            Pending.Visibility = _before.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            PendingText.Text = $"{_before.Count} 个插件已保存 · 下次启动身份时生效，可撤销本次会话的更改";
            PluginEmpty.Text = _rows.Length == 0 ? "拖入扩展目录，或点击右上角添加插件" : "没有匹配的插件";
            PluginEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) { if (PluginList != null) RefreshFilter(); }
        private void Filter_Click(object sender, RoutedEventArgs e) { _filter = int.Parse((string)((RadioButton)sender).Tag); RefreshFilter(); }
        private void Layout_Click(object sender, RoutedEventArgs e)
        {
            _grid = !_grid;
            PluginList.ItemsPanel = (ItemsPanelTemplate)FindResource(_grid ? "PluginGrid" : "PluginRows");
            Columns.Visibility = _grid ? Visibility.Collapsed : Visibility.Visible;
            LayoutMode.Content = _grid ? "☰  列表" : "▦  网格";
        }

        private void Drop_Folders(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            var directories = paths.Where(Directory.Exists).ToArray();
            if (directories.Length == 0) return;
            Import(directories);
        }

        private void Import(IEnumerable<string> directories)
        {
            CrashGuard.Observe(ImportAsync(directories), "import-plugins");
        }

        private async Task ImportAsync(IEnumerable<string> directories)
        {
            try
            {
                if (await _store.AddPluginsAsync(directories) == 0)
                {
                    Refresh(); // A failed reload may have invalidated the cached manifest.
                    WorkspaceDialog.Alert(Window.GetWindow(this), _store.ErrorMessage ?? "未发现有效的插件。", "插件导入失败");
                }
            }
            catch (Exception error)
            {
                WorkspaceDialog.Alert(Window.GetWindow(this), error.Message, "插件导入失败");
            }
        }

        private void Add_Click(object s, RoutedEventArgs e)
        {
            try
            {
                var directories = FolderPicker.PickMultiple(Window.GetWindow(this),
                    (s as Button)?.Tag as string == "scan" ? "选择要扫描的浏览器扩展根目录（可多选）" : "选择已解压的插件目录（可多选）");
                if (directories.Count == 0) return;
                Import(directories);
            }
            catch (Exception ex)
            {
                CrashGuard.Record("pick-plugin-folders", ex);
                WorkspaceDialog.Alert(Window.GetWindow(this), "无法打开目录选择器：" + ex.Message,
                    "YTray");
            }
        }

        private void Toggle_Click(object sender, RoutedEventArgs e) => Change((BrowserPlugin)((FrameworkElement)sender).Tag, false);
        private void Pin_Click(object sender, RoutedEventArgs e) => Change((BrowserPlugin)((FrameworkElement)sender).Tag, true);
        private void Change(BrowserPlugin plugin, bool pin)
        {
            var row = _visible.FirstOrDefault(item => ReferenceEquals(item.Plugin, plugin));
            if (row == null || !row.CanChange || !_store.Plugins.Any(current => ReferenceEquals(current, plugin))) return;
            PluginList.SelectedItem = row;
            if (!_before.ContainsKey(plugin.Id)) _before.Add(plugin.Id, (plugin.Enabled, plugin.PinToToolbar));
            if (pin) plugin.SetPinned(plugin.PinToToolbar != true);
            else plugin.Enabled = !plugin.Enabled;
            var old = _before[plugin.Id];
            if (old.Enabled == plugin.Enabled && (old.Pinned == true) == (plugin.PinToToolbar == true)) _before.Remove(plugin.Id);
            _store.UpdatePlugin(plugin);
        }

        private void Undo_Click(object sender, RoutedEventArgs e)
        {
            foreach (var plugin in _store.Plugins.ToArray())
            {
                if (!_before.TryGetValue(plugin.Id, out var old)) continue;
                plugin.Enabled = old.Enabled;
                plugin.PinToToolbar = old.Pinned;
                _store.UpdatePlugin(plugin);
            }
            _before.Clear();
        }

        private void PluginSelection_Changed(object sender, SelectionChangedEventArgs e) => RefreshDetails();
        private void RefreshDetails()
        {
            var row = Selected;
            DetailContent.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
            DetailEmpty.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
            DetailContent.DataContext = row;
            if (row == null) return;
            OpenDirectory.IsEnabled = ReloadPlugin.IsEnabled = DetailRemoveButton.IsEnabled = !row.Managed;
            RefreshUsage();
            Issue.Text = row.Error.Length > 0 ? row.Error : row.Plugin.ManifestVersion == 2 ? "Manifest V2 兼容性受限，建议检查插件更新。" : "";
            IssueBar.Visibility = Issue.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            IssueBar.SetResourceReference(Border.BackgroundProperty, row.Error.Length > 0 ? "DangerPaleBrush" : "UpdatePaleBrush");
            Issue.SetResourceReference(TextBlock.ForegroundProperty, row.Error.Length > 0 ? "DangerBrush" : "UpdateTextBrush");
            SensitiveNote.Visibility = row.Permissions.Any(PluginMetadata.Sensitive) ? Visibility.Visible : Visibility.Collapsed;
            Permissions.Children.Clear();
            foreach (var permission in row.Permissions.DefaultIfEmpty(row.Error.Length > 0 ? "权限读取失败" : "未声明权限"))
            {
                var chip = new Border { Style = (Style)FindResource("WorkspaceChip"), Margin = new Thickness(0,0,5,5),
                    Child = new TextBlock { Text = permission, TextWrapping = TextWrapping.Wrap, MaxWidth = 205 } };
                if (PluginMetadata.Sensitive(permission))
                {
                    chip.SetResourceReference(Border.BackgroundProperty, "UpdatePaleBrush");
                    chip.SetResourceReference(TextBlock.ForegroundProperty, "UpdateTextBrush");
                }
                Permissions.Children.Add(chip);
            }
        }

        private void RefreshUsage()
        {
            if (Selected is not PluginRow row) return;
            var users = _store.RunningInstances.Where(x => x.PluginIDs?.Contains(row.Plugin.Id) == true).Select(x => x.Name);
            Usage.Text = users.Any() ? string.Join("   ·   ", users) : "暂无运行中的身份使用";
        }

        private void Reload_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not PluginRow row || row.Managed) return;
            PluginMetadata.Invalidate(row.Plugin);
            Import(new[] { row.Plugin.Path });
        }

        private void OpenSelectedFolder_Click(object sender, RoutedEventArgs e) { if (Selected is PluginRow row && !row.Managed) OpenFolder(row.Plugin); }
        private void RemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not PluginRow row || row.Managed) return;
            if (!WorkspaceDialog.Confirm(Window.GetWindow(this), "从插件库移除该记录？本地目录将保留。", "移除插件", "移除插件")) return;
            _before.Remove(row.Plugin.Id);
            _store.RemovePlugin(row.Plugin);
        }

        private void OpenFolder(BrowserPlugin plugin)
        {
            try
            {
                if (!Directory.Exists(plugin.Path)) throw new DirectoryNotFoundException(plugin.Path);
                Process.Start(new ProcessStartInfo { FileName = plugin.Path, UseShellExecute = true });
            }
            catch (Exception error) { WorkspaceDialog.Alert(Window.GetWindow(this), error.Message, "无法打开目录"); }
        }
    }
}
