#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.ComponentModel;
using System.Threading;
using System.Windows.Threading;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Newtonsoft.Json;
using YTray.Models;
using YTray.Core;

namespace YTray.Views.Pages
{
    public partial class ActivityPage : Page
    {
        internal sealed class Entry : INotifyPropertyChanged
        {
            public Guid? Id;
            public DateTime Timestamp;
            public string Title { get; set; } = "";
            public string Name { get; set; } = "";
            public string Client { get; set; } = "";
            public string Summary { get; set; } = "";
            public ActivitySource Source;
            public ActivityCategory Category;
            public bool Failed { get; set; }
            public bool IsLaunch => Category == ActivityCategory.Launch;
            public string Key { get; set; } = "";
            public string? CallId { get; set; }
            public Guid? ClientId { get; set; }
            public int Step { get; set; }
            public string? Badge { get; set; }
            public Brush Color => BrowserIdentityColor.Brush(Badge);
            public string Icon { get; set; } = "";
            public string Day { get; set; } = "";
            public string Time => Timestamp.ToString("HH:mm:ss");
            public string Detail => $"{Timestamp:yyyy-MM-dd HH:mm:ss}  ·  {Client}\n{Title}  {Name}\n{Summary}";
            public Visibility DayVisibility => Day.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            public Visibility HasTrace => CallId != null || (Category == ActivityCategory.Browser && Id.HasValue && ClientId.HasValue && Step > 0) ? Visibility.Visible : Visibility.Collapsed;
            public Visibility HasIdentity => Id == null ? Visibility.Collapsed : Visibility.Visible;
            private Visibility _expanded = Visibility.Collapsed;
            public Visibility Expanded
            {
                get => _expanded;
                set
                {
                    if (_expanded == value) return;
                    _expanded = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded)));
                }
            }
            public event PropertyChangedEventHandler? PropertyChanged;
        }

        private readonly InstanceStore _store;
        private ActivitySource? _source;
        private RadioButton? _type;
        private Guid? _filter;
        private string? _expanded;
        private HashSet<string>? _browserTrace;
        private int _scheduled;
        private readonly DispatcherTimer _refreshTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
        private readonly FormUpdate _update = new();
        private List<Entry> _entries = new List<Entry>();

        public ActivityPage(InstanceStore store)
        {
            _store = store;
            InitializeComponent();
            _refreshTimer.Tick += (_, __) =>
            {
                _refreshTimer.Stop();
                Interlocked.Exchange(ref _scheduled, 0);
                if (IsLoaded) Reload();
            };
            Loaded += (_, __) =>
            {
                _store.Activities.CollectionChanged += OnActivity;
                _store.SystemControl.Trace.Changed += TraceChanged;
                Reload();
            };
            Unloaded += (_, __) =>
            {
                _refreshTimer.Stop();
                Interlocked.Exchange(ref _scheduled, 0);
                _store.Activities.CollectionChanged -= OnActivity;
                _store.SystemControl.Trace.Changed -= TraceChanged;
            };
        }

        private void OnActivity(object? sender, NotifyCollectionChangedEventArgs e) => TraceChanged();
        private void TraceChanged()
        {
            if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsLoaded) _refreshTimer.Start();
                else Interlocked.Exchange(ref _scheduled, 0);
            }), DispatcherPriority.Background);
        }

        internal void Filter(BrowserInstance? instance)
        {
            _browserTrace = null;
            _filter = instance?.Id;
            _source = null;
            AnySource.IsChecked = true;
            if (_type != null) _type.IsChecked = false;
            _type = null;
            _update.Run(Query.Clear);
            _expanded = null;
            Reload();
        }

        private void Reload()
        {
            var names = _store.Instances.ToDictionary(i => i.Id, i => i.Name);
            var records = _store.Activities.Select(item =>
            {
                var source = item.Source switch { ActivitySource.Mcp => "MCP", ActivitySource.System => "系统", _ => "我" };
                var summary = item.Category switch
                {
                    ActivityCategory.Launch => "启动 / 恢复", ActivityCategory.Sleep => "休眠 / 停止",
                    ActivityCategory.Network => "网络", ActivityCategory.Screenshot => "截图",
                    ActivityCategory.Browser => "浏览器控制", ActivityCategory.SystemControl => "电脑控制", _ => "身份"
                };
                return new Entry
                {
                    Key = "event-" + item.Id, ClientId = item.ClientId, Step = item.Step,
                    Id = item.InstanceId, Timestamp = item.Timestamp, Source = item.Source,
                    Title = item.Action, Category = item.Category, Failed = !item.Succeeded,
                    Name = item.InstanceId is Guid id ? names.TryGetValue(id, out var name) ? name : "已移除 · " + item.Badge : "",
                    Client = item.ClientName ?? source, Badge = item.Badge,
                    Summary = item.Step > 0 ? $"{summary} · 第 {item.Step} 步" : summary
                };
            });
            var control = _store.SystemControl.Trace.Recent().Select(x => new Entry
            {
                Key = "call-" + x.Id, CallId = x.Id,
                Timestamp = x.StartedAt.LocalDateTime, Title = x.Label, Client = string.IsNullOrWhiteSpace(x.ClientName) ? "MCP" : x.ClientName,
                Category = ActivityCategory.SystemControl, Source = ActivitySource.Mcp, Failed = x.Status == "failed",
                Summary = "电脑控制 · " + (x.Status switch { "failed" => "失败", "completed" => "已完成", "cancelled" => "已取消", _ => "执行中" })
            });
            _entries = records.Concat(control).OrderByDescending(x => x.Timestamp).Take(500).ToList();
            var options = _entries.Where(x => x.Id != null).GroupBy(x => x.Id).Select(group =>
                new { Id = group.Key, group.First().Name }).ToList();
            if (_filter != null && options.All(x => x.Id != _filter))
                options.Add(new { Id = _filter, Name = names.TryGetValue(_filter.Value, out var name) ? name : "已移除的身份" });
            options.Insert(0, new { Id = (Guid?)null, Name = "全部身份" });
            _update.Run(() =>
            {
                Identities.ItemsSource = options;
                Identities.SelectedItem = options.FirstOrDefault(x => x.Id == _filter);
            });
            var today = _entries.Where(x => x.Timestamp.Date == DateTime.Today).ToArray();
            CountAll.Text = today.Length.ToString();
            CountMcp.Text = today.Length == 0 ? "—" : $"{100.0 * today.Count(x => x.Source == ActivitySource.Mcp) / today.Length:0}%";
            CountFailed.Text = today.Count(x => x.Failed).ToString();
            CountIdentity.Text = today.Where(x => x.Id != null).Select(x => x.Id).Distinct().Count().ToString();
            Hours.Children.Clear();
            var peak = Math.Max(1, today.GroupBy(x => x.Timestamp.Hour).Select(g => g.Count()).DefaultIfEmpty().Max());
            for (var h = 0; h < 24; h++)
            {
                var count = today.Count(x => x.Timestamp.Hour == h);
                var mcp = today.Count(x => x.Timestamp.Hour == h && x.Source == ActivitySource.Mcp);
                var bar = new Border { Height = Math.Max(2, count * 34.0 / peak), VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(2,0,2,0), CornerRadius = new CornerRadius(2), ToolTip = $"{h:00}:00 · {count} 次，MCP {mcp} 次" };
                bar.SetResourceReference(Border.BackgroundProperty, "WindowBorderBrush");
                var accent = new Border { Height = mcp * 34.0 / peak, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(2) };
                accent.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
                bar.Child = accent;
                Hours.Children.Add(bar);
            }
            Apply();
        }

        private void Apply()
        {
            if (Events == null || _update.Active) return;
            var query = Query.Text.Trim();
            Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var type = _type?.Tag as ActivityCategory?;
            var rows = _entries.Where(x => (_browserTrace == null || _browserTrace.Contains(x.Key))
                && (_filter == null || _filter == x.Id) && (_source == null || _source == x.Source)
                && (_type == Failures ? x.Failed : type == null || x.Category == type)
                && x.Detail.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            DateTime? previous = null;
            foreach (var row in rows)
            {
                var day = row.Timestamp.Date;
                row.Day = previous == day ? "" : day == DateTime.Today ? "今天" : day == DateTime.Today.AddDays(-1) ? "昨天" : day.ToString("yyyy-MM-dd");
                previous = day;
                row.Expanded = _expanded == row.Key ? Visibility.Visible : Visibility.Collapsed;
                row.Icon = row.Failed ? "\uEA39" : row.Category switch
                {
                    ActivityCategory.Screenshot => "\uE722", ActivityCategory.Network => "\uE774", ActivityCategory.SystemControl => "\uE7F8", ActivityCategory.Sleep => "\uE708",
                    ActivityCategory.Launch => "\uE768", _ => row.Source == ActivitySource.Mcp ? "\uE8CE" : "\uE70F"
                };
            }
            Events.ItemsSource = rows;
            Heading.Text = (_browserTrace != null ? "浏览器控制轨迹" : "筛选结果") + $"  ·  {rows.Count} 条";
            FilterBar.Visibility = _browserTrace != null || _filter != null || _source != null || _type != null || query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Export.IsEnabled = rows.Count > 0;
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) => Apply();
        private void Identity_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_update.Active) return;
            _filter = (Identities.SelectedValue as Guid?);
            Apply();
        }
        private void Source_Click(object sender, RoutedEventArgs e) { _source = ((RadioButton)sender).Tag as ActivitySource?; Apply(); }
        private void Type_Click(object sender, RoutedEventArgs e)
        {
            var choice = (RadioButton)sender;
            if (_type == choice) { choice.IsChecked = false; _type = null; } else _type = choice;
            Apply();
        }
        private void Only_Click(object sender, RoutedEventArgs e) { _filter = ((Entry)((Button)sender).DataContext).Id; Reload(); }
        private void ShowAll_Click(object sender, RoutedEventArgs e) => Filter(null);
        private void Trace_Click(object sender, RoutedEventArgs e)
        {
            var row = (Entry)((Button)sender).DataContext;
            if (row.CallId != null)
            {
                ControlTraceWindow.ShowFor(_store.SystemControl, Window.GetWindow(this), row.CallId);
                return;
            }
            // Browser steps restart at 1 for every client/identity session.
            var steps = _entries.Where(x => x.Category == ActivityCategory.Browser &&
                x.ClientId == row.ClientId && x.Id == row.Id).Reverse().ToList();
            var start = steps.IndexOf(row);
            if (start < 0) return;
            while (start > 0 && steps[start].Step > 1) start--;
            var keys = new HashSet<string> { steps[start].Key };
            for (var i = start + 1; i < steps.Count && steps[i].Step > 1; i++) keys.Add(steps[i].Key);
            Filter(null);
            _browserTrace = keys;
            _expanded = row.Key;
            Apply();
        }

        private void Expand_Click(object sender, RoutedEventArgs e)
        {
            var row = (Entry)((Button)sender).DataContext;
            var close = row.Expanded == Visibility.Visible;
            foreach (var other in _entries.Where(x => x.Expanded == Visibility.Visible))
                other.Expanded = Visibility.Collapsed;
            _expanded = close ? null : row.Key;
            if (!close) row.Expanded = Visibility.Visible;
            Events.ScrollIntoView(row);
        }
        internal string ExportJson()
        {
            var rows = Events.Items.Cast<Entry>().Select(x => new
            {
                x.Timestamp, x.Name, x.Source, x.Category, x.Title, x.Failed, x.Client, x.Summary
            });
            return JsonConvert.SerializeObject(rows, Formatting.Indented);
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "JSON 文件|*.json", FileName = $"YTray-activity-{DateTime.Now:yyyyMMdd}.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, ExportJson());
            }
            catch (Exception ex) { WorkspaceDialog.Alert(Window.GetWindow(this), ex.Message, "导出失败"); }
        }
    }
}
