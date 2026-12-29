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
        private async Task RefreshRunningPageTitlesAsync()
        {
            if (_disposed || _pageRefreshInFlight) return;
            var targets = RunningInstances.Select(i => (i.Id, i.DebugPort)).ToList();
            if (targets.Count == 0) return;
            _pageRefreshInFlight = true;
            try
            {
                var requests = targets.Select(async target =>
                {
                    var state = await ScreenshotService.CurrentPageStateAsync(target.DebugPort);
                    return (target.Id, State: state);
                }).ToArray();
                var results = await Task.WhenAll(requests);
                if (_disposed) return;
                var changed = false;
                foreach (var result in results)
                {
                    if (!result.State.HasValue) continue;
                    var state = result.State.Value;
                    var i = Instances.FirstOrDefault(x => x.Id == result.Id);
                    if (i == null) continue;
                    if (!string.IsNullOrEmpty(state.Title) && i.LastPageTitle != state.Title) { i.LastPageTitle = state.Title; changed = true; }
                    var url = ScreenshotService.PageUrlForHistory(state.URL);
                    if (!string.IsNullOrEmpty(url) && i.LastPageURL != url) { i.LastPageURL = url; changed = true; }
                }
                if (changed) SaveDeferred(nameof(Instances));
            }
            catch (Exception ex)
            {
                CrashGuard.Record("refresh-page-state", ex);
            }
            finally { _pageRefreshInFlight = false; }
        }

        private async Task RefreshPageTitleAsync(BrowserInstance instance)
        {
            var state = await ScreenshotService.CurrentPageStateAsync(instance.DebugPort, 5);
            if (_disposed || !state.HasValue) return;
            var s = state.Value;
            var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
            if (i == null || !ReferenceEquals(i, instance)) return;
            if (!string.IsNullOrEmpty(s.Title)) i.LastPageTitle = s.Title;
            var url = ScreenshotService.PageUrlForHistory(s.URL);
            if (!string.IsNullOrEmpty(url)) i.LastPageURL = url;
            SaveDeferred(nameof(Instances));
        }

        internal void RefreshVisiblePreview(BrowserInstance instance)
        {
            if (_disposed || !_timer.IsEnabled || instance.IsStopping || instance.Status != InstanceStatus.Running
                || LaunchingInstanceID == instance.Id || !_thumbnailInFlight.Add(instance.Id)) return;
            _lastThumbnailAttempt[instance.Id] = DateTime.UtcNow;
            CrashGuard.Observe(CaptureAutomaticThumbnailAsync(instance), "workspace-preview");
        }

        private void ScheduleAutomaticThumbnailRefresh(Guid? forceInstanceID = null)
        {
            var now = DateTime.UtcNow;
            foreach (var instance in RunningInstances)
            {
                var isForced = instance.Id == forceInstanceID;
                var last = _lastThumbnailAttempt.TryGetValue(instance.Id, out var t)
                    ? t : (instance.ThumbnailUpdatedAt ?? DateTime.MinValue);
                if (!isForced && now - last < ThumbnailRefreshInterval) continue;
                if (_thumbnailInFlight.Contains(instance.Id)) continue;
                _thumbnailInFlight.Add(instance.Id);
                _lastThumbnailAttempt[instance.Id] = now;
                CrashGuard.Observe(CaptureAutomaticThumbnailAsync(instance), "automatic-thumbnail");
            }
        }

        private async Task CaptureAutomaticThumbnailAsync(BrowserInstance instance)
        {
            try { await CaptureAndStoreThumbnailAsync(instance); }
            finally
            {
                if (!_disposed) _thumbnailInFlight.Remove(instance.Id);
            }
        }

        private async Task CaptureAndStoreThumbnailAsync(BrowserInstance instance)
        {
            if (!Instances.Any(i => i.Id == instance.Id && i.Status == InstanceStatus.Running)) return;
            var output = InstanceThumbnailStorage.ThumbnailURL(instance.Id, ApplicationDirectory);
            try
            {
                var captured = await ScreenshotService.CaptureThumbnailAsync(instance.DebugPort, instance.Id, output);
                var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
                if (!_disposed && i != null)
                {
                    i.ThumbnailPath = captured;
                    i.ThumbnailUpdatedAt = DateTime.Now;
                    i.PreviewError = null;
                    SaveDeferred(nameof(Instances));
                }
            }
            catch
            {
                var i = Instances.FirstOrDefault(x => x.Id == instance.Id);
                if (i != null && string.IsNullOrWhiteSpace(i.ThumbnailPath))
                {
                    i.PreviewError = "页面预览暂不可用";
                    OnPropertyChanged(nameof(Instances));
                }
            }
        }
    }
}
