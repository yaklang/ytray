#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using YTray.Models;

namespace YTray.Core
{
    public partial class InstanceStore
    {
        internal ObservableCollection<IdentityActivity> Activities { get; } = new ObservableCollection<IdentityActivity>();

        private readonly Dictionary<(Guid Instance, Guid Client), BrowserSession> _sessions = new();

        private void RecordActivity(BrowserInstance instance, string action, ActivityCategory category = ActivityCategory.Other,
            ActivitySource source = ActivitySource.User)
        {
            PublishActivity(new IdentityActivity
            {
                InstanceId = instance.Id, Badge = instance.DockBadge ?? "–", Action = action, Category = category, Source = source
            });
        }

        private void PublishActivity(IdentityActivity entry)
        {
            Activities.Insert(0, entry);
            if (Activities.Count > 500) Activities.RemoveAt(Activities.Count - 1);
        }

        internal void RecordProxyCheck(bool success)
        {
            if (_disposed) return;
            PublishActivity(new IdentityActivity { Category = ActivityCategory.Network, Succeeded = success,
                Action = success ? "代理检测成功" : "代理检测失败" });
            SaveDeferred(nameof(Activities));
        }

        internal bool MaintenanceEnabled => _timer.IsEnabled;

        private void ExpireSessions(DateTime now)
        {
            var cutoff = now.AddMinutes(-1);
            foreach (var item in _sessions.Where(pair => pair.Value.Timestamp <= cutoff ||
                !Instances.Any(i => i.Id == pair.Key.Instance && i.Status == InstanceStatus.Running &&
                    i.StartedAt <= pair.Value.Timestamp)).ToArray())
                _sessions.Remove(item.Key);
        }

        internal BrowserSession[] RecentBrowserActions()
        {
            ExpireSessions(DateTime.Now);
            return _sessions.Values.OrderByDescending(a => a.Timestamp).ToArray();
        }

        internal void RecordBrowserActivity(Guid? id, Guid clientId, string clientName, string action, bool succeeded = true)
        {
            if (_disposed) return;
            var instance = Instances.FirstOrDefault(x => x.Id == id && x.Status == InstanceStatus.Running);
            var entry = new IdentityActivity
            {
                InstanceId = instance?.Id, Badge = instance?.DockBadge ?? "", Action = action,
                Source = ActivitySource.Mcp, Category = ActivityCategory.Browser, Succeeded = succeeded,
                ClientId = clientId, ClientName = clientName
            };
            ExpireSessions(entry.Timestamp);
            if (instance != null)
            {
                var key = (instance.Id, clientId);
                _sessions.TryGetValue(key, out var previous);
                entry.Step = (previous?.Step ?? 0) + 1;
                _sessions[key] = new BrowserSession(instance.Id, clientId, clientName, action, entry.Timestamp, entry.Step);
            }
            PublishActivity(entry);
            SaveDeferred(nameof(Activities));
        }

        internal void RecordIdentityTool(Guid? id, string name, bool succeeded)
        {
            if (_disposed) return;
            var instance = Instances.FirstOrDefault(i => i.Id == id);
            PublishActivity(new IdentityActivity { InstanceId = instance?.Id, Badge = instance?.DockBadge ?? "",
                Action = McpToolTitles.Title(name), Source = ActivitySource.Mcp, Succeeded = succeeded,
                Category = name switch { "open_browser_instance" => ActivityCategory.Launch,
                    "stop_browser_instance" => ActivityCategory.Sleep, _ => ActivityCategory.Other } });
            SaveDeferred(nameof(Activities));
        }
    }
}
