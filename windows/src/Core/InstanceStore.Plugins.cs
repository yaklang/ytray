#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using YTray.Models;

namespace YTray.Core
{
    public partial class InstanceStore
    {
        internal Dictionary<Guid, (bool Enabled, bool? Pinned)> PluginUndo { get; } = new();

        public void AddPlugin(string directory) => ImportPlugins(new[] { PluginMetadata.Read(directory) });

        internal async Task<int> AddPluginsAsync(IEnumerable<string> roots)
        {
            var paths = roots.ToArray();
            var results = await Task.Run(() => PluginDiscovery.FindDirectories(paths).Select(PluginMetadata.Read).ToArray());
            return ImportPlugins(results);
        }

        private int ImportPlugins(PluginMetadata[] discovered)
        {
            var count = 0;
            foreach (var metadata in discovered)
            {
                var directory = metadata.Directory;
                var manifest = metadata.Manifest;
                if (metadata.Error.Length > 0) continue;
                var existing = Plugins.FirstOrDefault(p => string.Equals(
                    (p.Path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    directory, StringComparison.OrdinalIgnoreCase));
                var plugin = new BrowserPlugin
                {
                    Id = existing?.Id ?? Guid.NewGuid(),
                    Name = manifest.Name, Version = manifest.Version,
                    Path = directory,
                    IconPath = metadata.IconPath,
                    ManifestVersion = manifest.ManifestVersion,
                    Enabled = existing?.Enabled ?? true,
                    PinToToolbar = existing?.PinToToolbar ?? (manifest.Name == ExtensionInstaller.ExtensionName
                        && directory.StartsWith(ExtensionInstaller.PluginsRoot(ApplicationDirectory),
                            StringComparison.OrdinalIgnoreCase)),
                    CreatedAt = existing?.CreatedAt ?? DateTime.Now,
                };
                metadata.Attach(plugin);
                if (existing != null) Plugins[Plugins.IndexOf(existing)] = plugin;
                else Plugins.Add(plugin);
                count++;
            }
            if (count == 0)
            {
                Report(new YTrayException(YTrayError.InvalidPlugin, discovered.FirstOrDefault()?.Error ?? "未发现插件清单"));
                return 0;
            }
            ErrorMessage = null;
            SynchronizeDefaultPluginIDs();
            Save(nameof(Plugins));
            return count;
        }

        public void UpdatePlugin(BrowserPlugin plugin)
        {
            if (plugin == null) return;
            // BrowserPlugin compares by ID and notifies bound switches in place.
            var index = Plugins.IndexOf(plugin);
            if (index >= 0 && !ReferenceEquals(Plugins[index], plugin)) Plugins[index] = plugin;
            SynchronizeDefaultPluginIDs();
            Save(nameof(Plugins));
        }

        public void RemovePlugin(BrowserPlugin? plugin)
        {
            if (plugin == null) return;
            // The bundled Yakit Browser Agent is a managed part of YTray. Users may
            // disable its default loading, but it cannot be removed from the plugin list.
            if (ManagedExtension?.Id == plugin.Id) return;
            PluginUndo.Remove(plugin.Id);
            var p = Plugins.FirstOrDefault(x => x.Id == plugin.Id);
            if (p != null) Plugins.Remove(p);
            SynchronizeDefaultPluginIDs();
            Save(nameof(Plugins));
        }

        private void SynchronizeDefaultPluginIDs()
        {
            // The plugin-page checkbox is the single persistent source of truth.
            // Custom launch may still supply a one-off plugin list without changing it.
            Settings.DefaultPluginIDs = Plugins
                .Where(plugin => plugin.Enabled)
                .Select(plugin => plugin.Id)
                .ToList();
        }
    }
}
