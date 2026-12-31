#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using YTray.Models;

namespace YTray.Core
{
    public partial class InstanceStore
    {
        public void RememberPresetProxy(ProxyPreset preset, string checkTarget)
        {
            preset.Server = HTTPProxyAddress.Normalize(preset.Server);
            preset.Username = preset.Username.Trim();
            preset.Remark = preset.Remark.Trim();
            var recent = Settings.RecentProxyPresets;
            var existing = recent.FirstOrDefault(p => string.Equals(p.Server, preset.Server,
                StringComparison.OrdinalIgnoreCase) && p.Username == preset.Username);
            SetCheckTarget(checkTarget);
            if (existing != null)
            {
                if (existing.Password != preset.Password) InvalidateProxy(existing.Id);
                preset.Id = existing.Id;
                recent.Remove(existing);
            }
            recent.Insert(0, preset);
            SelectProxyPreset(preset);
        }

        internal ProxyCheckReport? ReportFor(ProxyPreset preset) =>
            _proxyReports.TryGetValue(preset.Id, out var report) ? report : null;

        internal ProxyCheckReport? ReportFor(LaunchSettings snapshot)
        {
            var preset = Settings.RecentProxyPresets.FirstOrDefault(item =>
                (snapshot.ProxyPresetId == null || item.Id == snapshot.ProxyPresetId) &&
                string.Equals(item.Server, snapshot.ProxyServer, StringComparison.OrdinalIgnoreCase) &&
                item.Username == snapshot.ProxyUsername && item.Password == snapshot.ProxyPassword);
            return preset == null ? null : ReportFor(preset);
        }

        // A persisted snapshot carries a reference, never a copy of the preset secret.
        // Do not send credentials to a new endpoint if the preset was edited or removed.
        internal string ProxyPasswordFor(LaunchSettings snapshot)
        {
            if (string.IsNullOrWhiteSpace(snapshot.ProxyServer)) return "";
            if (string.IsNullOrEmpty(snapshot.ProxyUsername) || !string.IsNullOrEmpty(snapshot.ProxyPassword))
                return snapshot.ProxyPassword;
            var id = snapshot.ProxyPresetId ?? snapshot.Environment?.ProxyPresetId;
            var preset = Settings.RecentProxyPresets.FirstOrDefault(item => item.Id == id &&
                string.Equals(item.Server, snapshot.ProxyServer, StringComparison.OrdinalIgnoreCase) &&
                item.Username == snapshot.ProxyUsername);
            return preset?.Password ?? throw new YTrayException(YTrayError.InvalidProxy, "找不到对应代理凭据，请重新选择代理。");
        }

        internal Task<ProxyCheckResult> CheckExitAsync(LaunchSettings snapshot) =>
            CheckExitAsync(snapshot.ProxyServer, snapshot.ProxyUsername, ProxyPasswordFor(snapshot));

        internal Task<ProxyCheckResult> CheckExitAsync(string? server, string username, string password) =>
            ProxyConnectivityChecker.CheckExitAsync(string.IsNullOrWhiteSpace(server) ? null : HTTPProxyAddress.Split(server),
                username, password);

        public Task<ProxyCheckReport?> CheckPresetProxyAsync() =>
            CheckProxyAsync(Settings.DefaultProxy, Settings.PresetProxyCheckTarget, true);

        internal async Task<ProxyCheckReport?> CheckProxyAsync(ProxyPreset proxy, string target, bool saved)
        {
            var id = proxy.Id;
            var server = proxy.Server;
            var username = proxy.Username;
            var password = proxy.Password;
            bool Current() => !_disposed && Settings.PresetProxyCheckTarget == target &&
                Settings.RecentProxyPresets.Any(p => p.Id == id && p.Server == server &&
                    p.Username == username && p.Password == password);
            var cache = saved && Current();
            var request = new object();
            if (cache)
            {
                _activeProbes[id] = request;
                _proxyReports.Remove(id);
                UpdateProxyStatus();
            }
            ProxyCheckReport report;
            try
            {
                report = await ProxyConnectivityChecker.CheckDefaultTargetsAsync(HTTPProxyAddress.Split(server),
                    username, password, target, ProxyConnectivityChecker.DefaultTimeout, _probeTargets);
            }
            catch (Exception error)
            {
                CrashGuard.Record("proxy-check", error);
                report = new ProxyCheckReport { Details = { new ProxyCheckDetail { Target = server, Message = error.Message } } };
            }
            if (_disposed) return null;
            RecordProxyCheck(report.IsSuccess);
            if (cache)
            {
                if (!_activeProbes.TryGetValue(id, out var active) || active != request) return null;
                _activeProbes.Remove(id);
                if (!Current()) { UpdateProxyStatus(); return null; }
                _proxyReports[id] = report;
                UpdateProxyStatus();
            }
            return report;
        }

        private void UpdateProxyStatus()
        {
            var checking = _activeProbes.ContainsKey(Settings.DefaultProxy.Id);
            var report = ProxyCheckReport;
            ProxyCheckPhase = checking ? ProxyCheckPhase.Checking : report == null ? ProxyCheckPhase.Idle :
                report.IsSuccess ? ProxyCheckPhase.Success : ProxyCheckPhase.Failure;
            ProxyCheckMessage = checking ? "检测中 · 最多 10 秒" : report?.Message ?? "";
            OnPropertyChanged(nameof(ProxyCheckReport));
            OnPropertyChanged(nameof(ProxyCheckPhase));
            OnPropertyChanged(nameof(ProxyCheckMessage));
        }

        internal void SetCheckTarget(string target)
        {
            if (target == Settings.PresetProxyCheckTarget) return;
            if (target.Length > 0) ProxyConnectivityChecker.NormalizeTarget(target);
            Settings.PresetProxyCheckTarget = target;
            _proxyReports.Clear();
            _activeProbes.Clear();
            UpdateProxyStatus();
        }

        private void InvalidateProxy(Guid id)
        {
            _proxyReports.Remove(id);
            _activeProbes.Remove(id);
        }

        internal void SaveProxyPreset(ProxyPreset draft, string checkTarget)
        {
            var recent = Settings.RecentProxyPresets;
            var existing = recent.FirstOrDefault(x => x.Id == draft.Id);
            if (recent.Any(x => x.Id != draft.Id && x.Username == draft.Username &&
                string.Equals(x.Server, draft.Server, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("该地址和用户名已存在，请选择已有代理。");
            HTTPProxyAddress.Split(draft.Server);
            SetCheckTarget(checkTarget);
            if (existing != null && (existing.Server != draft.Server || existing.Username != draft.Username || existing.Password != draft.Password))
                InvalidateProxy(draft.Id);
            var selected = Settings.DefaultProxyId == draft.Id;
            if (existing == null) recent.Insert(0, draft);
            else recent[recent.IndexOf(existing)] = draft;
            if (selected) SelectProxyPreset(draft);
            else Save(nameof(Settings));
        }

        internal void SetNewIdentityNetwork(IdentityNetwork mode, Guid? proxyId = null)
        {
            if (mode == IdentityNetwork.Proxy)
            {
                var proxy = Settings.RecentProxyPresets.FirstOrDefault(item => item.Id == proxyId)
                    ?? throw new InvalidOperationException("请选择已保存的代理。");
                HTTPProxyAddress.Split(proxy.Server);
            }
            Settings.NewIdentityNetwork = mode;
            Settings.NewIdentityProxyId = mode == IdentityNetwork.Proxy ? proxyId : null;
            Save(nameof(Settings));
        }

        public void SelectProxyPreset(ProxyPreset preset)
        {
            var saved = Settings.RecentProxyPresets.FirstOrDefault(item => item.Id == preset.Id);
            if (saved == null) throw new InvalidOperationException("所选代理已移除。");
            HTTPProxyAddress.Split(saved.Server);
            Settings.DefaultProxyId = saved.Id;
            UpdateProxyStatus();
            Save(nameof(Settings));
        }

        public void RemoveProxyPreset(ProxyPreset preset)
        {
            if (preset == null) return;
            var removed = Settings.RecentProxyPresets.RemoveAll(item => item != null && item.Id == preset.Id);
            if (removed == 0) return;
            InvalidateProxy(preset.Id);
            if (Settings.NewIdentityProxyId == preset.Id)
            {
                Settings.NewIdentityProxyId = null;
                Settings.NewIdentityNetwork = IdentityNetwork.Ask;
            }
            if (Settings.DefaultProxyId == preset.Id)
            {
                Settings.DefaultProxyId = null;
                UpdateProxyStatus();
            }
            Save(nameof(Settings));
        }
    }
}
