#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using YTray.Core;
using YTray.Models;
using YTray.Native;

namespace YTray.Views.Pages
{
    public partial class RuntimePage : Page
    {
        private sealed class RuntimeRow
        {
            public BrowserRuntime Runtime { get; set; } = null!;
            public bool IsDefault { get; set; }
            public string SourceTitle => Runtime.Source == RuntimeSource.Managed ? "YTray 托管" : Runtime.Source == RuntimeSource.System ? "系统" : "本地";
            public Visibility ArchVisibility => string.IsNullOrEmpty(Runtime.Architecture) ? Visibility.Collapsed : Visibility.Visible;
            public Visibility SetDefaultVisibility => IsAvailable && !IsDefault ? Visibility.Visible : Visibility.Collapsed;
            public ImageSource? IconSource => BrowserIconSource.ForRuntime(Runtime);
            public Visibility DefaultVisibility => IsDefault ? Visibility.Visible : Visibility.Collapsed;
            public bool IsAvailable => File.Exists(Runtime.ExecutablePath);
            public Visibility InvalidVisibility => IsAvailable ? Visibility.Collapsed : Visibility.Visible;
            public string RemoveTooltip => Runtime.Source == RuntimeSource.Managed
                ? "卸载 Chrome for Testing" : "移除此浏览器记录";
        }

        private readonly InstanceStore _store;
        private readonly ObservableCollection<MirrorVersion> _versions = new ObservableCollection<MirrorVersion>();
        private bool _subscribed;
        private bool _loadingManifest;
        private bool _refreshScheduled;
        private readonly TimedFeedback _feedback = new();
        private RuntimeRow? _selectedRow;
        private string? _runtimeSignature;

        public RuntimePage(InstanceStore store)
        {
            InitializeComponent();
            _store = store;
            VersionCombo.ItemsSource = _versions;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            Refresh();
            if (_store.AvailableVersions.Count == 0)
                CrashGuard.Observe(LoadManifestAsync(), "load-runtime-manifest");
            else RefreshVersions();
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
            if (e.PropertyName == nameof(InstanceStore.Activities)) return;
            ScheduleRefresh();
        }

        private void ScheduleRefresh()
        {
            if (!IsLoaded || _refreshScheduled) return;
            _refreshScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _refreshScheduled = false;
                if (IsLoaded) Refresh();
            }), DispatcherPriority.Background);
        }

        private void Refresh()
        {
            if (RuntimeList == null) return;
            var defaultId = _store.Settings.DefaultRuntimeID;
            // OrderByDescending is stable, so only the selected default moves to the first row;
            // every other browser keeps the discovery/install order the user already recognizes.
            var rows = _store.Runtimes.OrderByDescending(runtime => runtime.Id == defaultId).Select(runtime => new RuntimeRow
            {
                Runtime = runtime,
                IsDefault = runtime.Id == defaultId,
            }).ToList();
            var signature = string.Join("|", rows.Select(r => $"{r.Runtime.Id}:{r.IsDefault}:{r.Runtime.Version}:{r.IsAvailable}:{r.Runtime.ExecutablePath}"));
            if (signature != _runtimeSignature)
            {
                _runtimeSignature = signature;
                RuntimeList.Children.RemoveRange(0, RuntimeList.Children.Count - 2);
                var template = (DataTemplate)FindResource("RuntimeTile");
                for (var index = 0; index < rows.Count; index++)
                    RuntimeList.Children.Insert(index, new ContentPresenter { Content = rows[index], ContentTemplate = template });
                RuntimeEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                _selectedRow = rows.FirstOrDefault(row => row.Runtime.Id == _selectedRow?.Runtime.Id);
                RefreshDetails();
            }
            var profileRoot = _store.ResolveProfileRoot();
            ProfileRootText.Text = profileRoot.Length > 48 ? "…" + profileRoot.Substring(profileRoot.Length - 46) : profileRoot;
            ProfileRootButton.ToolTip = profileRoot;
            ResetProfileRootButton.Visibility = string.IsNullOrWhiteSpace(_store.Settings.ProfileRootPath)
                ? Visibility.Collapsed : Visibility.Visible;

            InstallBtn.IsEnabled = !_store.IsInstalling && VersionCombo.SelectedItem != null;
            RefreshManifestBtn.IsEnabled = !_store.IsInstalling && !_loadingManifest;
            VersionCombo.IsEnabled = !_store.IsInstalling;
            InstallBtn.Content = _store.IsInstalling ? $"安装中 {_store.InstallProgressPercent}%" : "安装";

            var showProgress = _store.IsInstalling || _store.InstallProgressPercent > 0 || !string.IsNullOrEmpty(_store.ErrorMessage);
            InstallProgressPanel.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            InstallProgressBar.Value = _store.InstallProgressPercent;
            InstallStatus.Text = !string.IsNullOrEmpty(_store.ActivityMessage)
                ? InstallPhase(_store.ActivityMessage)
                : (_store.ErrorMessage ?? "");
            InstallStatus.Foreground = (Brush)FindResource(string.IsNullOrEmpty(_store.ErrorMessage)
                ? (_store.IsInstalling ? "TextSecondaryBrush" : "SuccessBrush")
                : "DangerBrush");
            InstallBytesLabel.Text = FormatInstallProgress(
                _store.InstallBytesReceived,
                _store.InstallBytesTotal,
                _store.InstallProgressPercent,
                showProgress);
        }

        private static string InstallPhase(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "";
            var separator = message.IndexOf(" · ", StringComparison.Ordinal);
            return separator > 0 ? message.Substring(0, separator) : message;
        }

        internal static string FormatInstallProgress(long received, long? total, int percent, bool showProgress)
        {
            if (!showProgress) return "";
            if (received > 0 && total.HasValue && total.Value > 0)
                return $"{RuntimeInstaller.FormatBytes(received)} / {RuntimeInstaller.FormatBytes(total.Value)} ({percent}%)";
            if (received > 0)
                return $"{RuntimeInstaller.FormatBytes(received)} ({percent}%)";
            return percent > 0 ? percent + "%" : "";
        }

        private async System.Threading.Tasks.Task LoadManifestAsync()
        {
            if (_loadingManifest) return;
            _loadingManifest = true;
            RefreshManifestBtn.IsEnabled = false;
            ManifestStatus.Text = "正在获取可安装版本…";
            try
            {
                await _store.RefreshManifestAsync();
                RefreshVersions();
            }
            catch (Exception ex)
            {
                ManifestStatus.Text = ex.Message;
            }
            finally
            {
                _loadingManifest = false;
                RefreshManifestBtn.IsEnabled = true;
            }
        }

        private void RefreshVersions()
        {
            var selection = VersionCombo.SelectedItem as MirrorVersion;
            _versions.Clear();
            foreach (var version in _store.AvailableVersions.Where(RuntimeInstaller.IsCompatible).Take(20))
                _versions.Add(version);
            if (selection != null)
                VersionCombo.SelectedItem = _versions.FirstOrDefault(v => v.Version == selection.Version);
            else if (_versions.Count > 0)
                VersionCombo.SelectedIndex = 0;
            ManifestStatus.Text = _versions.Count == 0
                ? (_store.ErrorMessage ?? $"没有适用于 {RuntimeInstaller.Platform} 的可安装版本")
                : $"{_versions.Count} 个版本 · {RuntimeInstaller.Platform}";
            Refresh();
        }

        private void Rescan_Click(object sender, RoutedEventArgs e)
        {
            _store.RefreshSystemBrowsers();
            ShowFeedback("已重新扫描本机浏览器");
        }

        private void Choose_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 Chrome 可执行文件",
                Filter = "可执行文件 (*.exe)|*.exe|所有文件|*.*",
            };
            if (dialog.ShowDialog() == true && _store.AddLocalRuntime(dialog.FileName) is BrowserRuntime runtime)
            {
                Refresh();
                ShowFeedback($"已添加 {runtime.DisplayTitle}");
            }
        }

        private void LaunchRuntime_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (!(((FrameworkElement)sender).Tag is BrowserRuntime runtime)) return;
            var settings = new LaunchSettings(runtime.Id)
            {
                HomeURL = _store.Settings.HomeURL,
                DebugPort = _store.Settings.DebugPort,
                RestrictWebRTC = _store.Settings.RestrictWebRTC,
                DisableNotifications = _store.Settings.DisableNotifications,
                IgnoreCertificateErrors = _store.Settings.IgnoreCertificateErrors,
                UseTestType = _store.Settings.UseTestType,
                ColorizeBrowserInstances = _store.Settings.ColorizeBrowserInstances,
                AdditionalFlags = _store.Settings.AdditionalFlags,
                ProfileRootPath = _store.Settings.ProfileRootPath,
                DefaultPluginIDs = _store.Settings.DefaultPluginIDs.ToList(),
            };
            if (!_store.Launch(LaunchMode.Quick, settings, settings.DefaultPluginIDs, launchUsesProxy: false)
                && !_store.LaunchWasCancelled)
                ShowFeedback(_store.ErrorMessage ?? "无法启动该浏览器");
            else if (!_store.LaunchWasCancelled)
                ShowFeedback($"已使用 {runtime.DisplayTitle} 启动新实例");
        }

        private void SetDefault_Click(object sender, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)sender).Tag is BrowserRuntime runtime)) return;
            if (!File.Exists(runtime.ExecutablePath))
            {
                ShowFeedback("浏览器路径已经失效");
                return;
            }
            _store.SelectDefaultRuntime(runtime);
            Refresh();
            ShowFeedback($"{runtime.DisplayTitle} 已设为默认");
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)sender).Tag is BrowserRuntime runtime)) return;
            if (runtime.Source == RuntimeSource.Managed)
            {
                if (!WorkspaceDialog.Confirm(Window.GetWindow(this), $"卸载 Chrome for Testing {runtime.VersionLabel}？\n\n浏览器程序文件会被删除，实例历史和用户数据不会删除。",
                        "卸载浏览器", "卸载浏览器")) return;
                ShowFeedback(_store.UninstallRuntime(runtime)
                    ? $"Chrome for Testing {runtime.VersionLabel} 已卸载"
                    : (_store.ErrorMessage ?? "卸载失败"));
            }
            else
            {
                if (!WorkspaceDialog.Confirm(Window.GetWindow(this), $"移除 {runtime.DisplayTitle}？\n\n只会移除 YTray 中的浏览器记录，不会删除浏览器文件、实例历史或用户数据。",
                        "移除浏览器", "移除浏览器")) return;
                ShowFeedback(_store.RemoveRuntime(runtime)
                    ? $"{runtime.DisplayTitle} 记录已移除"
                    : (_store.ErrorMessage ?? "移除失败"));
            }
            Refresh();
        }

        private void ChooseProfileRoot_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var path = FolderPicker.PickSingle(Window.GetWindow(this),
                    "选择浏览器实例数据的父目录（YTray 会为每个实例创建独立子目录）",
                    _store.ResolveProfileRoot());
                if (path == null) return;
                if (!_store.SetProfileRoot(path, out var error))
                {
                    WorkspaceDialog.Alert(Window.GetWindow(this), error, "无法使用数据目录");
                    return;
                }
            }
            catch (Exception ex)
            {
                CrashGuard.Record("pick-profile-root", ex);
                WorkspaceDialog.Alert(Window.GetWindow(this), "无法打开目录选择器：" + ex.Message,
                    "YTray");
                return;
            }
            Refresh();
            ShowFeedback("新实例数据位置已更新");
        }

        private void ResetProfileRoot_Click(object sender, RoutedEventArgs e)
        {
            if (!_store.SetProfileRoot(null, out var error))
            {
                WorkspaceDialog.Alert(Window.GetWindow(this), error, "无法恢复默认目录");
                return;
            }
            Refresh();
            ShowFeedback("已恢复默认数据位置");
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: BrowserRuntime runtime }) OpenFolder(runtime);
        }

        private void OpenFolder(BrowserRuntime runtime)
        {
            var directory = Path.GetDirectoryName(runtime.ExecutablePath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                ShowFeedback("浏览器所在文件夹不存在");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = directory,
                    UseShellExecute = true,
                });
                ShowFeedback($"已打开 {runtime.DisplayTitle} 所在文件夹");
            }
            catch (Exception ex)
            {
                ShowFeedback("无法打开所在文件夹：" + ex.Message);
            }
        }

        private void Tiles_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var width = e.NewSize.Width;
            if (width > 0) RuntimeList.ItemWidth = Math.Floor(width / WorkspaceLayout.TileColumns(width));
        }

        private void More_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.DataContext is not RuntimeRow row) return;
            var menu = new ContextMenu { PlacementTarget = button };
            void Item(string title, RoutedEventHandler click, bool enabled = true)
            {
                var item = new MenuItem { Header = title, Tag = row.Runtime, IsEnabled = enabled };
                item.Click += click;
                menu.Items.Add(item);
            }
            Item("启动新身份", LaunchRuntime_Click, row.IsAvailable && !_store.IsLaunching);
            Item("打开所在文件夹", OpenFolder_Click);
            Item(_selectedRow?.Runtime.Id == row.Runtime.Id ? "收起详情" : "查看详情", (_, __) =>
            {
                _selectedRow = _selectedRow?.Runtime.Id == row.Runtime.Id ? null : row;
                RefreshDetails();
                if (_selectedRow != null) RuntimeDetails.BringIntoView();
            });
            if (row.Runtime.Source != RuntimeSource.System) Item(row.RemoveTooltip + "…", Remove_Click);
            menu.IsOpen = true;
        }

        private void RefreshDetails()
        {
            if (DetailBrowser == null) return;
            var runtime = _selectedRow?.Runtime;
            DetailBrowser.Text = runtime?.DisplayTitle ?? "—";
            DetailSource.Text = runtime?.Source.Title() ?? "—";
            DetailVersion.Text = runtime == null ? "—" : $"{runtime.VersionLabel} ({runtime.Architecture})";
            DetailPath.Text = runtime?.ExecutablePath ?? "—";
            DetailCommand.Text = runtime == null ? "—" : $"\"{runtime.ExecutablePath}\" --remote-debugging-port={_store.Settings.DebugPort}";
            var show = runtime == null ? Visibility.Collapsed : Visibility.Visible;
            RuntimeDetails.Visibility = show;
        }

        private void OpenSelectedFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRow != null) OpenFolder(_selectedRow.Runtime);
        }

        private void ShowFeedback(string text) =>
            _feedback.Show(DefaultFeedbackBorder, DefaultFeedbackText, text, 2400);

        private void RefreshManifest_Click(object sender, RoutedEventArgs e) =>
            CrashGuard.Observe(LoadManifestAsync(), "refresh-runtime-manifest");
        private void VersionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Refresh();

        private void VersionCombo_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!(sender is ComboBox combo) || !combo.IsEnabled) return;
            var source = e.OriginalSource as DependencyObject;
            if (source != null && ItemsControl.ContainerFromElement(combo, source) is ComboBoxItem) return;
            var shouldOpen = !combo.IsDropDownOpen;
            combo.Focus();
            e.Handled = true;
            Dispatcher.BeginInvoke(new Action(() => combo.IsDropDownOpen = shouldOpen), DispatcherPriority.Input);
        }

        private async void Install_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(VersionCombo.SelectedItem is MirrorVersion version)) return;
                InstallProgressPanel.Visibility = Visibility.Visible;
                await _store.InstallAsync(version);
                Refresh();
                if (string.IsNullOrEmpty(_store.ErrorMessage))
                    ShowFeedback($"Chrome for Testing {version.Version} 安装完成");
            }
            catch (Exception ex)
            {
                CrashGuard.Record("runtime-install-click", ex);
                ShowFeedback("安装失败 · " + ex.Message);
            }
        }
    }
}
