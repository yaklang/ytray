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
        public async Task RefreshManifestAsync()
        {
            ErrorMessage = null;
            try { AvailableVersions = await RuntimeInstaller.FetchVersionsAsync(); }
            catch (Exception ex) { Report(ex); }
            OnPropertyChanged(nameof(AvailableVersions));
        }

        public async Task RefreshExtensionManifestAsync()
        {
            ExtensionStatusMessage = "正在获取插件版本…";
            OnPropertyChanged(nameof(ExtensionStatusMessage));
            try
            {
                ExtensionManifest = await ExtensionInstaller.FetchManifestAsync();
                ExtensionStatusMessage = "";
            }
            catch (Exception ex)
            {
                ExtensionStatusMessage = ex.Message;
                Report(ex);
            }
            OnPropertyChanged(nameof(ExtensionStatusMessage));
        }

        internal ExtensionReleaseVersion? AvailableExtensionUpdate
        {
            get
            {
                var installedVersion = ManagedExtension?.Version;
                var bundledVersion = ExtensionInstaller.BundledExtension?.Version;
                return ExtensionManifest?.Versions.FirstOrDefault(release =>
                    ExtensionInstaller.EnterpriseArtifact(release) != null
                    && ExtensionInstaller.CompareVersions(release.Version, installedVersion) > 0
                    && ExtensionInstaller.CompareVersions(release.Version, bundledVersion) > 0);
            }
        }

        public bool IsExtensionUpdateAvailable => AvailableExtensionUpdate != null;

        public async Task InstallExtensionAsync(ExtensionReleaseVersion? version = null)
        {
            if (IsInstallingExtension) return;
            var target = version ?? AvailableExtensionUpdate;
            if (target == null)
            {
                if (InstallBundledExtensionIfNeeded(force: true))
                {
                    ExtensionInstallPercent = 100;
                    OnPropertyChanged(nameof(ExtensionStatusMessage));
                    return;
                }
                Report(new YTrayException(YTrayError.ExtensionInstallFailed, "没有可安装的插件版本，请先刷新插件清单"));
                return;
            }
            IsInstallingExtension = true;
            ErrorMessage = null;
            ExtensionInstallPercent = 0;
            ExtensionStatusMessage = $"正在准备 Yakit 插件 {target.Version}…";
            var previousId = ManagedExtension?.Id;
            var wasEnabled = ManagedExtension?.Enabled ?? true;
            OnPropertyChanged(nameof(ExtensionStatusMessage));
            try
            {
                var progress = new Progress<RuntimeInstaller.InstallProgress>(value =>
                {
                    ExtensionInstallPercent = value.Percent;
                    ExtensionStatusMessage = value.Message ?? "正在安装…";
                    OnPropertyChanged(nameof(ExtensionStatusMessage));
                });
                var directory = await ExtensionInstaller.InstallAsync(target, ApplicationDirectory, progress);
                RegisterManagedExtension(directory, previousId, wasEnabled);
                ExtensionInstaller.ClearManagedExtensionRemoved(ApplicationDirectory);
                ExtensionInstaller.CleanupOldVersions(ApplicationDirectory, target.Version);
                ExtensionInstallPercent = 100;
                ExtensionStatusMessage = $"Yakit 插件 {target.Version} 安装完成";
            }
            catch (Exception ex)
            {
                Report(ex);
                ExtensionStatusMessage = ErrorMessage ?? "插件安装失败";
            }
            finally
            {
                IsInstallingExtension = false;
                OnPropertyChanged(nameof(ExtensionStatusMessage));
            }
        }

        /// <summary>
        /// Upserts the extracted managed-extension directory. Unlike AddPlugin this keeps the
        /// previous plugin Id on upgrades so Settings.DefaultPluginIDs stays valid, and throws
        /// inward errors to the caller instead of swallowing them.
        /// </summary>
        private void RegisterManagedExtension(string directory, Guid? previousId, bool enabled)
        {
            var metadata = PluginMetadata.Read(directory);
            if (metadata.Error.Length > 0) throw new YTrayException(YTrayError.InvalidPlugin, metadata.Error);
            var manifest = metadata.Manifest;
            var fullDirectory = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var existing = Plugins.FirstOrDefault(p => p.Id == previousId) ?? Plugins.FirstOrDefault(p =>
                string.Equals((p.Path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    fullDirectory, StringComparison.OrdinalIgnoreCase));
            var plugin = new BrowserPlugin
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                Name = manifest.Name, Version = manifest.Version,
                Path = fullDirectory,
                IconPath = metadata.IconPath,
                ManifestVersion = manifest.ManifestVersion,
                Enabled = existing?.Enabled ?? enabled,
                PinToToolbar = existing?.PinToToolbar ?? true,
                CreatedAt = existing?.CreatedAt ?? DateTime.Now,
            };
            metadata.Attach(plugin);
            if (existing != null) Plugins[Plugins.IndexOf(existing)] = plugin;
            else Plugins.Add(plugin);
            SynchronizeDefaultPluginIDs();
            Save(nameof(Plugins));
        }

        public async Task InstallAsync(MirrorVersion version)
        {
            IsInstalling = true;
            ErrorMessage = null;
            InstallProgressPercent = 0;
            InstallBytesReceived = 0;
            InstallBytesTotal = null;
            ActivityMessage = $"正在准备 {version.Version}…";
            OnPropertyChanged(nameof(ActivityMessage));
            try
            {
                var progress = new Progress<RuntimeInstaller.InstallProgress>(value =>
                {
                    InstallProgressPercent = value.Percent;
                    InstallBytesReceived = value.BytesReceived;
                    InstallBytesTotal = value.TotalBytes;
                    ActivityMessage = value.Message ?? "正在安装…";
                    OnPropertyChanged(nameof(ActivityMessage));
                });
                var rt = await RuntimeInstaller.InstallAsync(version, ApplicationDirectory, progress);
                Upsert(rt);
                InstallProgressPercent = 100;
                ActivityMessage = $"已安装 {version.Version}";
                DiagnosticLog.Info("runtime.install", $"installed Chrome for Testing {version.Version}");
            }
            catch (Exception ex)
            {
                Report(ex);
                ActivityMessage = ErrorMessage ?? "安装失败";
            }
            finally
            {
                IsInstalling = false;
                OnPropertyChanged(nameof(ActivityMessage));
            }
        }
    }
}
