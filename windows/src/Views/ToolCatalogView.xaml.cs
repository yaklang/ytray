#nullable enable
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Core.BrowserUse;

namespace YTray.Views
{
    public partial class ToolCatalogView : UserControl
    {
        private static readonly (McpService Kind, string Title)[] Services =
            { (McpService.Identity, "身份管理"), (McpService.Browser, "浏览器控制"), (McpService.Computer, "电脑控制") };
        private readonly JArray[] _groups;
        private int _filter;

        internal static JArray[] GetTools(InstanceStore store) =>
            new[] { McpServer.ToolDescriptions, BrowserUseTools.Definitions, store.SystemControl.ReferenceTools() };

        internal ToolCatalogView(JArray[] groups, McpService? service)
        {
            InitializeComponent();
            _groups = groups;
            for (var i = -1; i < Services.Length; i++)
            {
                var index = i;
                var label = i < 0 ? "全部" : Services[i].Title;
                var count = index < 0 ? groups.Sum(g => g.Count) : groups[index].Count;
                var button = new RadioButton { Tag = i < 0 ? (McpService?)null : Services[i].Kind, Content = $"{label}  {count}", Style = (Style)FindResource("NetworkSegment") };
                button.Checked += (_, __) => { _filter = index; Filter(); };
                Filters.Children.Add(button);
                if (Equals(button.Tag, service)) button.IsChecked = true;
            }
        }

        private static string Description(JObject tool)
        {
            var summary = McpToolTitles.Lookup((string?)tool["name"]).Summary;
            return summary.Length > 0 ? summary : (string?)tool["description"] ?? "";
        }

        private void Filter()
        {
            var query = ToolSearch.Text.Trim();
            Hint.Visibility = ToolSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var results = _groups.SelectMany((tools, i) => tools.OfType<JObject>()
                .Where(t => _filter < 0 || _filter == i)
                .Select(t => new
                {
                    Service = Services[i].Title,
                    Name = (string?)t["name"] ?? "",
                    Description = Description(t),
                    Summary = McpToolTitles.Title((string?)t["name"] ?? ""),
                    Parameters = (t["inputSchema"]?["properties"] as JObject)?.Properties().Select(p => new
                    {
                        p.Name,
                        Type = p.Value["type"]?.ToString(),
                        Description = (string?)p.Value["description"],
                        Required = t["inputSchema"]?["required"]?.Values<string>().Contains(p.Name) == true ? "必填" : "可选"
                    }),
                    ParametersTitle = t["inputSchema"]?["properties"]?.HasValues == true ? "输入参数" : "无输入参数"
                })).Where(t => (t.Service + " " + t.Name + " " + t.Summary + " " + t.Description)
                    .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            ToolList.ItemsSource = results;
            Count.Text = $"{results.Count} 个工具";
            Empty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Detail.Visibility = ToolList.Visibility = results.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (results.Count == 0) return;
            ToolList.SelectedIndex = 0;
            ToolList.ScrollIntoView(results[0]);
        }

        private void Search_Changed(object sender, TextChangedEventArgs e) { if (_groups != null) Filter(); }
        private void Selection_Changed(object sender, SelectionChangedEventArgs e)
        {
            CopyName.Content = "复制名称";
            Detail.ScrollToHome();
        }

        private async void Copy_Click(object sender, RoutedEventArgs e)
        {
            var tool = ToolList.SelectedItem;
            var name = ToolList.SelectedValue as string;
            if (name != null && await McpClipboard.TryCopyAsync(this, () => name) is bool copied && ToolList.SelectedItem == tool)
                CopyName.Content = copied ? "已复制" : "复制失败";
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            var host = Window.GetWindow(this);
            if (host is ManagerView manager) manager.CloseSheet();
        }
    }
}
