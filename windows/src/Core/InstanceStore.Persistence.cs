#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using YTray.Models;

namespace YTray.Core
{
    public partial class InstanceStore
    {
        private void Load()
        {
            var state = StatePersistence.Load(ApplicationDirectory);
            if (state == null) return;
            Runtimes.Clear();
            foreach (var r in state.Runtimes ?? Enumerable.Empty<BrowserRuntime>())
                if (r != null) Runtimes.Add(r);
            Plugins.Clear();
            foreach (var p in state.Plugins ?? Enumerable.Empty<BrowserPlugin>())
                if (p != null) Plugins.Add(p);
            Instances.Clear();
            foreach (var i in state.Instances ?? Enumerable.Empty<BrowserInstance>())
                if (i != null) Instances.Add(i);
            Activities.Clear();
            foreach (var activity in (state.Activities ?? Enumerable.Empty<IdentityActivity>()).Take(500))
                if (activity != null) Activities.Add(activity);
            Settings = state.Settings ?? new LaunchSettings();
            BrowserEnvironments.Clear();
            foreach (var environment in state.BrowserEnvironments ?? Enumerable.Empty<BrowserEnvironment>())
                if (environment != null) BrowserEnvironments.Add(environment);
            NormalizeLoadedState();
            Save(nameof(Settings));
        }

        private Task<bool> _stateWriter = Task.FromResult(true);

        private void Save(string property)
        {
            if (_disposed) return;
            _stateDirty = true;
            PersistPendingState();
            OnPropertyChanged(property);
        }

        private void SaveDeferred(string property)
        {
            if (_disposed) return;
            _stateDirty = true;
            // A continuous event stream must still reach disk within a bounded interval.
            if (!_persistenceTimer.IsEnabled) _persistenceTimer.Start();
            OnPropertyChanged(property);
        }

        private void PersistPendingState(bool background = false)
        {
            // Explicit saves and disposal drain the previous write, so an old snapshot
            // can never replace a newer state. Only the dispatcher reads live models.
            if (!_stateWriter.GetAwaiter().GetResult()) _stateDirty = true;
            if (!_stateDirty) return;
            var snapshot = new PersistedState
            {
                BrowserEnvironments = BrowserEnvironments.Select(x => x.Clone()).ToList(),
                Runtimes = Runtimes.Select(x => x.PersistenceCopy()).ToList(),
                Plugins = Plugins.Select(x => x.PersistenceCopy()).ToList(),
                Instances = Instances.Select(x => x.PersistenceCopy()).ToList(),
                Activities = Activities.Select(x => x.PersistenceCopy()).ToList(),
                Settings = Settings.Clone(),
            };
            _stateDirty = false;
            _stateWriter = background ? Task.Run(() => WriteState(snapshot)) : Task.FromResult(WriteState(snapshot));
            if (background) CrashGuard.Observe(RetryFailedWriteAsync(_stateWriter), "state-save-retry");
        }

        private async Task RetryFailedWriteAsync(Task<bool> pending)
        {
            // Resume on the timer dispatcher. A later save or disposal may have already
            // drained this write and persisted a newer snapshot while it was in flight.
            if (await pending || _disposed || !ReferenceEquals(_stateWriter, pending)) return;
            _stateDirty = true;
            if (!_persistenceTimer.IsEnabled) _persistenceTimer.Start();
        }

        private bool WriteState(PersistedState snapshot)
        {
            try
            {
                StatePersistence.Save(ApplicationDirectory, snapshot);
                return true;
            }
            catch (Exception ex)
            {
                CrashGuard.Record("state-save", ex);
                return false;
            }
        }

        private void NormalizeLoadedState()
        {
            Settings.HomeURL = Settings.HomeURL ?? "chrome://newtab";
            Settings.ConfigurationVersion = LaunchSettings.CurrentConfigurationVersion;
            if (!Enum.IsDefined(typeof(IdentityNetwork), Settings.NewIdentityNetwork))
                Settings.NewIdentityNetwork = IdentityNetwork.Direct;
            // Endpoint fields are per-launch values. Only the preset reference is global.
            ApplyProxy(Settings, null);
            Settings.PresetProxyCheckTarget = Settings.PresetProxyCheckTarget ?? "";
            Settings.AdditionalFlags = Settings.AdditionalFlags ?? "";
            Settings.ProfileRootPath = Settings.ProfileRootPath ?? "";
            Settings.DockBadge = Settings.DockBadge ?? "";
            Settings.DefaultPluginIDs = Settings.DefaultPluginIDs ?? new List<Guid>();
            Settings.RecentProxyPresets = (Settings.RecentProxyPresets ?? new List<ProxyPreset>())
                .Where(p => p != null).GroupBy(p => p.Id).Select(group => group.First()).ToList();
            foreach (var preset in Settings.RecentProxyPresets)
            {
                preset.Username ??= "";
                preset.Password ??= "";
                preset.Remark ??= "";
                preset.Server ??= "";
            }
            if (Settings.DefaultProxyId.HasValue)
            {
                var current = Settings.RecentProxyPresets.FirstOrDefault(p => p.Id == Settings.DefaultProxyId);
                if (current == null) Settings.DefaultProxyId = null;
                else
                {
                    try { HTTPProxyAddress.Split(current.Server); }
                    catch (YTrayException error) { Settings.DefaultProxyId = null; Report(error); }
                }
            }
            // Older settings used the tray selection for both launch paths.
            if (Settings.NewIdentityNetwork == IdentityNetwork.Proxy)
            {
                Settings.NewIdentityProxyId ??= Settings.DefaultProxyId;
                if (Settings.NewIdentityProxy == null)
                {
                    Settings.NewIdentityProxyId = null;
                    Settings.NewIdentityNetwork = IdentityNetwork.Ask;
                }
            }

            foreach (var runtime in Runtimes)
            {
                runtime.Name = runtime.Name ?? "";
                runtime.Version = runtime.Version ?? "";
                runtime.Architecture = runtime.Architecture ?? "";
                runtime.ExecutablePath = runtime.ExecutablePath ?? "";
                var previousKind = runtime.Kind;
                if (SystemBrowserDiscovery.NormalizeIdentity(runtime) && runtime.Kind != previousKind)
                {
                    var migratedInstances = MigrateAssociatedInstanceRuntimeIdentity(
                        runtime, previousKind, Instances);
                    DiagnosticLog.Info("runtime.identity",
                        $"reclassified {previousKind.Title()} -> {runtime.DisplayTitle}; " +
                        $"path={runtime.ExecutablePath}; history={migratedInstances}");
                }
            }
            foreach (var plugin in Plugins)
            {
                plugin.Name = plugin.Name ?? "";
                plugin.Version = plugin.Version ?? "";
                plugin.Path = plugin.Path ?? "";
                plugin.IconPath = plugin.IconPath ?? "";
            }
            var managedPluginId = ManagedExtension?.Id;
            foreach (var plugin in Plugins.Where(plugin => !plugin.PinToToolbar.HasValue))
                plugin.PinToToolbar = plugin.Id == managedPluginId;
            SynchronizeDefaultPluginIDs();
            foreach (var instance in Instances)
            {
                instance.Name = instance.Name ?? "浏览器实例";
                instance.RuntimeName = instance.RuntimeName ?? "浏览器";
                instance.ProfilePath = instance.ProfilePath ?? "";
                instance.StartURL = instance.StartURL ?? "chrome://newtab";
                instance.LastPageURL = ScreenshotService.PageUrlForHistory(instance.LastPageURL);
                instance.PluginIDs ??= new List<Guid>();
                instance.Tags = (instance.Tags ?? new List<string>()).Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct().ToList();
                if (instance.SettingsSnapshot is LaunchSettings snapshot)
                {
                    snapshot.ConfigurationVersion = LaunchSettings.CurrentConfigurationVersion;
                    snapshot.RecentProxyPresets.Clear();
                    snapshot.DefaultProxyId = null;
                    snapshot.NewIdentityProxyId = null;
                }
                if (instance.Status == InstanceStatus.Running && !IsExpectedInstanceProcess(instance))
                    instance.Status = InstanceStatus.Stopped;
            }
        }
    }
}
