#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace YTray.Models
{
    public enum RuntimeSource
    {
        Managed,
        Local,
        System
    }

    public static class RuntimeSourceExtensions
    {
        public static string Title(this RuntimeSource s) => s switch
        {
            RuntimeSource.Managed => "YTray 安装",
            RuntimeSource.Local => "自定义路径",
            RuntimeSource.System => "系统环境",
            _ => s.ToString(),
        };
    }

    public enum BrowserKind
    {
        Chrome,
        ChromeBeta,
        ChromeCanary,
        ChromeForTesting,
        Chromium,
        Edge,
    }

    public static class BrowserKindExtensions
    {
        public static string Title(this BrowserKind k) => k switch
        {
            BrowserKind.Chrome => "Google Chrome",
            BrowserKind.ChromeBeta => "Chrome Beta",
            BrowserKind.ChromeCanary => "Chrome Canary",
            BrowserKind.ChromeForTesting => "Chrome for Testing",
            BrowserKind.Chromium => "Chromium",
            BrowserKind.Edge => "Microsoft Edge",
            _ => k.ToString(),
        };

        public static BrowserKind Infer(string? name, string? path) =>
            Infer(name, path, null, null, null);

        public static BrowserKind Infer(string? name, string? path,
            string? productName, string? fileDescription, BrowserKind? fallbackKind = null)
        {
            // The official Chrome for Testing Windows archive is normally extracted as
            // chrome-win64\chrome.exe. Neither component contains "for testing", while
            // the executable's ProductName and FileDescription both do. Prefer those
            // embedded version-resource fields before falling back to path heuristics.
            var metadata = ((productName ?? "") + " " + (fileDescription ?? "")).ToLowerInvariant();
            if (metadata.Contains("chrome for testing")) return BrowserKind.ChromeForTesting;
            if (metadata.Contains("microsoft edge")) return BrowserKind.Edge;
            if (metadata.Contains("chromium")) return BrowserKind.Chromium;
            if (metadata.Contains("canary")) return BrowserKind.ChromeCanary;
            if (metadata.Contains("beta")) return BrowserKind.ChromeBeta;

            var value = ((name ?? "") + " " + (path ?? "")).ToLowerInvariant();
            // A known regular Google Chrome product resource is authoritative for the
            // testing-vs-stable distinction. Keep an explicit channel supplied by the
            // scanner, otherwise treat it as stable Chrome.
            if (metadata.Contains("google chrome"))
            {
                if (fallbackKind == BrowserKind.ChromeBeta || fallbackKind == BrowserKind.ChromeCanary)
                    return fallbackKind.Value;
                if (value.Contains("canary")) return BrowserKind.ChromeCanary;
                if (value.Contains("beta")) return BrowserKind.ChromeBeta;
                return BrowserKind.Chrome;
            }
            if (value.Contains("for testing")) return BrowserKind.ChromeForTesting;
            if (value.Contains("microsoft edge") || value.Contains("\\edge") || value.Contains("/edge")) return BrowserKind.Edge;
            if (value.Contains("canary")) return BrowserKind.ChromeCanary;
            if (value.Contains("beta")) return BrowserKind.ChromeBeta;
            if (value.Contains("chromium")) return BrowserKind.Chromium;
            return fallbackKind ?? BrowserKind.Chrome;
        }
    }

    public class BrowserRuntime : IEquatable<BrowserRuntime>
    {
        internal BrowserRuntime PersistenceCopy() => (BrowserRuntime)MemberwiseClone();

        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Architecture { get; set; } = "";
        public string ExecutablePath { get; set; } = "";
        public RuntimeSource Source { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public BrowserKind? BrowserKind { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        [JsonIgnore]
        public BrowserKind Kind => BrowserKind ?? BrowserKindExtensions.Infer(Name, ExecutablePath);
        [JsonIgnore]
        public string DisplayTitle => Kind.Title();
        [JsonIgnore]
        public string VersionLabel => string.IsNullOrEmpty(Version) ? "版本未知" : Version;
        [JsonIgnore]
        public bool IsSystemEnvironment =>
            Source == RuntimeSource.System
            || ExecutablePath.StartsWith(@"C:\Program Files\", StringComparison.OrdinalIgnoreCase)
            || ExecutablePath.StartsWith(@"C:\Program Files (x86)\", StringComparison.OrdinalIgnoreCase);

        public bool Equals(BrowserRuntime? other) => other != null && Id == other.Id;
        public override bool Equals(object? obj) => obj is BrowserRuntime r && Equals(r);
        public override int GetHashCode() => Id.GetHashCode();
        public override string ToString() => $"{DisplayTitle} {VersionLabel}";
    }

    public class BrowserPlugin : IEquatable<BrowserPlugin>, INotifyPropertyChanged
    {
        internal BrowserPlugin PersistenceCopy()
        {
            var copy = (BrowserPlugin)MemberwiseClone();
            copy.PropertyChanged = null;
            return copy;
        }

        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Path { get; set; } = "";
        public string IconPath { get; set; } = "";
        public int ManifestVersion { get; set; }
        private bool _enabled = true;
        private bool? _pinned;
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                if (!value) PinToToolbar = false;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
            }
        }

        public bool? PinToToolbar
        {
            get => _pinned;
            set
            {
                var pinned = Enabled ? value : false;
                if (_pinned == pinned) return;
                _pinned = pinned;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PinToToolbar)));
            }
        }

        public void SetPinned(bool pinned)
        {
            if (pinned) Enabled = true;
            PinToToolbar = pinned;
        }
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public bool Equals(BrowserPlugin? other) => other != null && Id == other.Id;
        public override bool Equals(object? obj) => obj is BrowserPlugin plugin && Equals(plugin);
        public override int GetHashCode() => Id.GetHashCode();
    }

    public class ProxyPreset : IEquatable<ProxyPreset>
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Server { get; set; } = "";
        public string Remark { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public DateTime LastUsedAt { get; set; } = DateTime.Now;


        [JsonIgnore] public string MenuTitle => string.IsNullOrWhiteSpace(Remark) ? Server : $"{Remark} · {Server}";

        public ProxyPreset() { }

        public ProxyPreset(string? server, string? remark, string? username = "", string? password = "", DateTime? lastUsedAt = null)
        {
            Id = Guid.NewGuid();
            Server = server ?? "";
            Remark = remark ?? "";
            Username = username ?? "";
            Password = password ?? "";
            LastUsedAt = lastUsedAt ?? DateTime.Now;
        }

        public bool Equals(ProxyPreset? other) => other != null && Id == other.Id;
        public override bool Equals(object? obj) => obj is ProxyPreset preset && Equals(preset);
        public override int GetHashCode() => Id.GetHashCode();
    }

    public enum ProxyScheme
    {
        Http,
        Https,
    }

    public static class ProxySchemeExtensions
    {
        public static string Title(this ProxyScheme s) => s switch
        {
            ProxyScheme.Http => "HTTP",
            ProxyScheme.Https => "HTTPS",
            _ => s.ToString(),
        };
        public static int DefaultPort(this ProxyScheme s) => s == ProxyScheme.Https ? 443 : 80;
        public static string Raw(this ProxyScheme s) => s == ProxyScheme.Https ? "https" : "http";
    }

    public struct ProxyEndpoint
    {
        public ProxyScheme Scheme;
        public string Host;
        public int Port;
        public string Server;
    }

    public static class HTTPProxyAddress
    {
        public static string Build(ProxyScheme scheme, string? host, int port)
        {
            var normalizedHost = (host ?? "").Trim();
            if (normalizedHost.StartsWith("[") && normalizedHost.EndsWith("]"))
            {
                normalizedHost = normalizedHost.Substring(1, normalizedHost.Length - 2);
            }
            if (string.IsNullOrEmpty(normalizedHost)
                || normalizedHost.Contains("://")
                || normalizedHost.Contains("/")
                || normalizedHost.Contains("@")
                || port < 1 || port > 65535)
                throw new YTrayException(YTrayError.InvalidProxy, $"{scheme.Raw()}://{host}:{port}");
            return $"{scheme.Raw()}://{normalizedHost}:{port}";
        }

        public static ProxyEndpoint Split(string? value)
        {
            var normalized = Normalize(value);
            var uri = new Uri(normalized);
            var rawScheme = uri.Scheme.ToLowerInvariant();
            ProxyScheme scheme = rawScheme == "https" ? ProxyScheme.Https : ProxyScheme.Http;
            var host = uri.Host;
            if (host.StartsWith("[") && host.EndsWith("]"))
                host = host.Substring(1, host.Length - 2);
            return new ProxyEndpoint
            {
                Scheme = scheme,
                Host = host,
                Port = uri.Port == -1 ? scheme.DefaultPort() : uri.Port,
                Server = normalized,
            };
        }

        public static string Normalize(string? value)
        {
            var candidate = (value ?? "").Trim();
            if (string.IsNullOrEmpty(candidate)) throw new YTrayException(YTrayError.InvalidProxy, value);
            if (!candidate.Contains("://")) candidate = "http://" + candidate;
            var uri = new Uri(candidate);
            var scheme = uri.Scheme.ToLowerInvariant();
            if (scheme != "http" && scheme != "https")
                throw new YTrayException(YTrayError.InvalidProxy, value);
            if (string.IsNullOrEmpty(uri.Host))
                throw new YTrayException(YTrayError.InvalidProxy, value);
            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw new YTrayException(YTrayError.InvalidProxy, value);
            if (uri.Port != -1 && (uri.Port < 1 || uri.Port > 65535))
                throw new YTrayException(YTrayError.InvalidProxy, value);
            var rebuilt = $"{scheme}://{uri.Host}";
            if (!uri.IsDefaultPort) rebuilt += ":" + uri.Port;
            return rebuilt;
        }
    }

    public enum LaunchMode
    {
        Quick,
        Isolated,
        Custom,
    }

    public enum AppThemePreference
    {
        System,
        Light,
        Dark,
    }

    public enum IdentityNetwork { Direct, Proxy, Ask }

    public class LaunchSettings
    {
        public bool CheckForAppUpdates { get; set; } = true;
        public const int CurrentConfigurationVersion = 6;
        public const int CertificateDefaultMigrationVersion = 2;
        public const string DefaultPresetProxyServer = "http://127.0.0.1:8083";

        public int ConfigurationVersion { get; set; } = CurrentConfigurationVersion;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Guid? DefaultRuntimeID { get; set; }
        public string HomeURL { get; set; } = "chrome://newtab";
        public string ProxyServer { get; set; } = "";
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string ProxyUsername { get; set; } = "";
        [JsonIgnore]
        public string ProxyPassword { get; set; } = "";
        // Launch snapshots keep the selected endpoint, never the preset library or its secrets.
        public Guid? ProxyPresetId { get; set; }
        // The tray's quick launch editor can change independently of the new identity form.
        public Guid? DefaultProxyId { get; set; }
        public Guid? NewIdentityProxyId { get; set; }
        [JsonIgnore] public ProxyPreset? NewIdentityProxy => NewIdentityNetwork == IdentityNetwork.Proxy
            ? RecentProxyPresets.FirstOrDefault(item => item.Id == NewIdentityProxyId) : null;
        [JsonIgnore] public IdentityNetwork NewIdentityNetwork { get; set; }

        [JsonProperty("NewIdentityNetwork")]
        private string NetworkPreference
        {
            get => NewIdentityNetwork.ToString();
            set => NewIdentityNetwork = Enum.TryParse<IdentityNetwork>(value, true, out var parsed)
                && Enum.IsDefined(typeof(IdentityNetwork), parsed) ? parsed : IdentityNetwork.Direct;
        }

        private readonly ProxyPreset _localProxy = new ProxyPreset(DefaultPresetProxyServer, "");
        [JsonIgnore] public ProxyPreset DefaultProxy =>
            RecentProxyPresets.FirstOrDefault(p => p.Id == DefaultProxyId) ?? _localProxy;
        [JsonIgnore] public string PresetProxyServer => DefaultProxy.Server;
        [JsonIgnore] public ProxyScheme PresetProxyScheme => HTTPProxyAddress.Split(PresetProxyServer).Scheme;
        [JsonIgnore] public string PresetProxyHost => HTTPProxyAddress.Split(PresetProxyServer).Host;
        [JsonIgnore] public int PresetProxyPort => HTTPProxyAddress.Split(PresetProxyServer).Port;
        [JsonIgnore] public string PresetProxyUsername => DefaultProxy.Username;
        [JsonIgnore] public string PresetProxyPassword => DefaultProxy.Password;
        [JsonIgnore] public string PresetProxyRemark => DefaultProxy.Remark;
        public string PresetProxyCheckTarget { get; set; } = "";
        public List<ProxyPreset> RecentProxyPresets { get; set; } = new List<ProxyPreset>();
        public int DebugPort { get; set; } = 9222;
        public bool RestrictWebRTC { get; set; } = true;
        public bool DisableNotifications { get; set; } = true;
        public bool IgnoreCertificateErrors { get; set; } = true;
        public bool UseTestType { get; set; } = true;
        public bool ColorizeBrowserInstances { get; set; } = true;
        public bool AutoConnectYakit { get; set; } = true;
        public YTray.Core.BrowserEngineTarget? EngineTarget { get; set; }
        public string AdditionalFlags { get; set; } = "";
        public BrowserEnvironment? Environment { get; set; }
        public string ProfileRootPath { get; set; } = "";
        public List<Guid> DefaultPluginIDs { get; set; } = new List<Guid>();
        public string DockBadge { get; set; } = "";
        public bool EdgeDockEnabled { get; set; } = true;
        public bool EdgeDockOnLeft { get; set; }
        public int EdgeDockYPercent { get; set; } = 58;
        public AppThemePreference ThemePreference { get; set; } = AppThemePreference.System;
        public bool LaunchAtLoginSetupCompleted { get; set; }
        public bool McpAutoStart { get; set; } = true;
        public bool ComputerControlEnabled { get; set; }
        public bool ShowControlBanner { get; set; } = true;
        public bool BrowserUseEnabled { get; set; }

        public static readonly string[] BlockedCustomPrefixes =
        {
            "--user-data-dir", "--remote-debugging-address", "--remote-debugging-port",
            "--load-extension", "--disable-extensions-except",
            "--proxy-server", "--no-proxy-server", "--proxy-pac-url",
            "--proxy-auto-detect", "--proxy-bypass-list",
        };

        [JsonConstructor]
        public LaunchSettings() { }

        public LaunchSettings(Guid? defaultRuntimeID)
        {
            DefaultRuntimeID = defaultRuntimeID;
        }

        /// <summary>
        /// Returns an ownership-safe snapshot. Launch workflows may edit this copy without
        /// mutating the global settings or a historical instance through a shared reference.
        /// </summary>
        public LaunchSettings Snapshot()
        {
            var copy = Clone();
            copy.RecentProxyPresets.Clear();
            copy.DefaultProxyId = null;
            copy.NewIdentityProxyId = null;
            return copy;
        }

        public LaunchSettings Clone()
        {
            return new LaunchSettings
            {
                ConfigurationVersion = ConfigurationVersion,
                DefaultRuntimeID = DefaultRuntimeID,
                HomeURL = HomeURL ?? "chrome://newtab",
                ProxyServer = ProxyServer ?? "",
                ProxyUsername = ProxyUsername ?? "",
                ProxyPassword = ProxyPassword ?? "",
                NewIdentityNetwork = NewIdentityNetwork,
                ProxyPresetId = ProxyPresetId,
                DefaultProxyId = DefaultProxyId,
                NewIdentityProxyId = NewIdentityProxyId,
                PresetProxyCheckTarget = PresetProxyCheckTarget ?? "",
                RecentProxyPresets = (RecentProxyPresets ?? new List<ProxyPreset>())
                    .Where(preset => preset != null)
                    .Select(preset => new ProxyPreset(preset.Server ?? "", preset.Remark ?? "",
                        preset.Username ?? "", preset.Password ?? "", preset.LastUsedAt)
                    {
                        Id = preset.Id,
                    })
                    .ToList(),
                DebugPort = DebugPort,
                RestrictWebRTC = RestrictWebRTC,
                DisableNotifications = DisableNotifications,
                IgnoreCertificateErrors = IgnoreCertificateErrors,
                UseTestType = UseTestType,
                ColorizeBrowserInstances = ColorizeBrowserInstances,
                AutoConnectYakit = AutoConnectYakit,
                EngineTarget = EngineTarget?.Clone(),
                AdditionalFlags = AdditionalFlags ?? "",
                Environment = Environment?.Clone(),
                ProfileRootPath = ProfileRootPath ?? "",
                DefaultPluginIDs = (DefaultPluginIDs ?? new List<Guid>()).ToList(),
                DockBadge = DockBadge ?? "",
                EdgeDockEnabled = EdgeDockEnabled,
                EdgeDockOnLeft = EdgeDockOnLeft,
                EdgeDockYPercent = EdgeDockYPercent,
                ThemePreference = ThemePreference,
                LaunchAtLoginSetupCompleted = LaunchAtLoginSetupCompleted,
                McpAutoStart = McpAutoStart,
                ComputerControlEnabled = ComputerControlEnabled,
                ShowControlBanner = ShowControlBanner,
                BrowserUseEnabled = BrowserUseEnabled,
                CheckForAppUpdates = CheckForAppUpdates,
            };
        }

        // Migration hook: if loaded JSON lacks IgnoreCertificateErrors and the saved version
        // is below the certificate migration threshold, default it to true (matches macOS behavior).
        public void ApplyCertificateMigration(int savedVersion, bool? savedIgnore)
        {
            IgnoreCertificateErrors = savedVersion < CertificateDefaultMigrationVersion
                ? true
                : (savedIgnore ?? true);
        }
    }

    public enum InstanceStatus
    {
        Running,
        Stopped,
        Failed,
    }

    public static class InstanceStatusExtensions
    {
        public static string Title(this InstanceStatus s) => s switch
        {
            InstanceStatus.Running => "运行中",
            InstanceStatus.Stopped => "休眠",
            InstanceStatus.Failed => "启动失败",
            _ => s.ToString(),
        };
    }

    public enum BrowserLaunchPhase
    {
        Idle,
        Preparing,
        Waiting,
        Succeeded,
    }

    public enum ProxyCheckPhase
    {
        Idle,
        Checking,
        Success,
        Failure,
    }

    public class BrowserInstance : IEquatable<BrowserInstance>
    {
        internal BrowserInstance PersistenceCopy()
        {
            var copy = (BrowserInstance)MemberwiseClone();
            copy.SettingsSnapshot = SettingsSnapshot?.Snapshot();
            copy.Tags = Tags?.ToList() ?? new List<string>();
            copy.PluginIDs = PluginIDs?.ToList() ?? new List<Guid>();
            copy.NextPluginIDs = NextPluginIDs?.ToList();
            return copy;
        }

        [JsonIgnore]
        public string EngineTargetSummary => SettingsSnapshot?.EngineTarget == null || SettingsSnapshot.EngineTarget.Mode == "legacy" ? "接入：原有连接设置"
            : SettingsSnapshot.EngineTarget.Mode == "auto" ? "待选择接入应用"
            : SettingsSnapshot.EngineTarget.Mode == "none" ? "仅浏览器"
            : "接入：" + SettingsSnapshot.EngineTarget.FrontendName;
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public Guid RuntimeID { get; set; }
        public string RuntimeName { get; set; } = "";
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? RuntimeVersion { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public BrowserKind? RuntimeKind { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public RuntimeSource? RuntimeSource { get; set; }
        public LaunchMode Mode { get; set; }
        public int ProcessID { get; set; }
        public int DebugPort { get; set; }
        public string ProfilePath { get; set; } = "";
        public string StartURL { get; set; } = "";
        public DateTime StartedAt { get; set; } = DateTime.Now;
        public InstanceStatus Status { get; set; } = InstanceStatus.Running;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? LastScreenshotPath { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? ThumbnailPath { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public DateTime? ThumbnailUpdatedAt { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? LastPageTitle { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? LastPageURL { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? DockBadge { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public LaunchSettings? SettingsSnapshot { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<string> Tags { get; set; } = new List<string>();
        // Null keeps the current launch configuration. Guid.Empty explicitly selects a direct connection.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Guid? NextProxyId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<Guid>? NextPluginIDs { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? NextFlags { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<Guid> PluginIDs { get; set; } = new List<Guid>();
        /// <summary>Windows-specific: resolved AppUserModelID used for taskbar grouping.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? AppUserModelId { get; set; }

        // Transient interaction state. These fields intentionally stay out of state.json; they
        // let both the manager and the floating panel show immediate, consistent action feedback.
        [JsonIgnore]
        public bool IsCapturing { get; set; }
        [JsonIgnore]
        public bool IsStopping { get; set; }
        [JsonIgnore]
        public string? PreviewError { get; set; }

        public bool Equals(BrowserInstance? other) => other != null && Id == other.Id;
        public override bool Equals(object? obj) => obj is BrowserInstance instance && Equals(instance);
        public override int GetHashCode() => Id.GetHashCode();
    }

    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum ActivitySource { User, Mcp, System }

    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum ActivityCategory { Other, Launch, Sleep, Network, Screenshot, SystemControl, Browser }

    internal sealed class BrowserSession
    {
        public Guid InstanceId { get; }
        public Guid ClientId { get; }
        public string ClientName { get; }
        public string Action { get; }
        public DateTime Timestamp { get; }
        public int Step { get; }

        internal BrowserSession(Guid identity, Guid client, string name, string action, DateTime timestamp, int step)
        {
            InstanceId = identity;
            ClientId = client;
            ClientName = name;
            Action = action;
            Timestamp = timestamp;
            Step = step;
        }
    }

    public sealed class IdentityActivity
    {
        internal IdentityActivity PersistenceCopy() => (IdentityActivity)MemberwiseClone();

        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid? InstanceId { get; set; }
        public ActivitySource Source { get; set; }
        public ActivityCategory Category { get; set; }
        public bool Succeeded { get; set; } = true;
        public string Badge { get; set; } = "";
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string Action { get; set; } = "";
        // Browser session identity and step numbering share the same in-memory lifetime.
        [JsonIgnore] public Guid? ClientId { get; set; }
        [JsonIgnore] public string? ClientName { get; set; }
        [JsonIgnore] public int Step { get; set; }
    }

    public class PersistedState
    {
        public List<IdentityActivity> Activities { get; set; } = new List<IdentityActivity>();
        public List<BrowserEnvironment> BrowserEnvironments { get; set; } = new List<BrowserEnvironment>();
        public List<BrowserRuntime> Runtimes { get; set; } = new List<BrowserRuntime>();
        public List<BrowserPlugin> Plugins { get; set; } = new List<BrowserPlugin>();
        public List<BrowserInstance> Instances { get; set; } = new List<BrowserInstance>();
        public LaunchSettings Settings { get; set; } = new LaunchSettings();
    }

    public class MirrorManifest
    {
        [JsonProperty("schema_version")]
        public int SchemaVersion { get; set; }
        public string Product { get; set; } = "";
        public string Channel { get; set; } = "";
        [JsonProperty("generated_at")]
        public string GeneratedAt { get; set; } = "";
        public List<MirrorVersion> Versions { get; set; } = new List<MirrorVersion>();
    }

    public class MirrorVersion
    {
        public string Version { get; set; } = "";
        public List<MirrorArtifact> Artifacts { get; set; } = new List<MirrorArtifact>();

        public override string ToString() => string.IsNullOrWhiteSpace(Version) ? "未知版本" : Version;
    }

    public class MirrorArtifact
    {
        public string OS { get; set; } = "";
        [JsonProperty("arch")]
        public string Arch { get; set; } = "";
        public string Format { get; set; } = "";
        public string Url { get; set; } = "";
        public long? Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    public class PluginManifest
    {
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string? Key { get; set; }
        [JsonProperty("manifest_version")]
        public int ManifestVersion { get; set; }
    }

    public class ExtensionManifest
    {
        public string Latest { get; set; } = "";
        [JsonProperty("updated_at")]
        public string UpdatedAt { get; set; } = "";
        public List<ExtensionReleaseVersion> Versions { get; set; } = new List<ExtensionReleaseVersion>();
    }

    public class ExtensionReleaseVersion
    {
        public string Version { get; set; } = "";
        public List<string> Notes { get; set; } = new List<string>();
        [JsonProperty("published_at")]
        public string PublishedAt { get; set; } = "";
        public string Commit { get; set; } = "";
        public List<ExtensionArtifact> Artifacts { get; set; } = new List<ExtensionArtifact>();

        public override string ToString() => string.IsNullOrWhiteSpace(Version) ? "未知版本" : Version;
    }

    public class ExtensionArtifact
    {
        public string Variant { get; set; } = "";
        public string Browser { get; set; } = "";
        public string Mode { get; set; } = "";
        public string Filename { get; set; } = "";
        public string Url { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long? Size { get; set; }
        [JsonProperty("checksum_url")]
        public string ChecksumUrl { get; set; } = "";
    }

    public enum YTrayError
    {
        NoRuntime,
        InvalidExecutable,
        InvalidPlugin,
        InvalidURL,
        InvalidProxy,
        InvalidFlag,
        LaunchFailed,
        RuntimeManifestFailed,
        DownloadFailed,
        ExtensionInstallFailed,
        ScreenshotFailed,
    }

    public class YTrayException : Exception
    {
        public YTrayError Error { get; }
        public YTrayException(YTrayError error, string? message) : base(Message(error, message)) { Error = error; }
        public YTrayException(YTrayError error, string? message, Exception innerException)
            : base(Message(error, message), innerException) { Error = error; }

        public static new string Message(YTrayError error, string? detail) => error switch
        {
            YTrayError.NoRuntime => "没有可用浏览器；请选择本机浏览器，或安装一个 Chrome for Testing 版本",
            YTrayError.InvalidExecutable => $"找不到可执行的 Chrome：{detail}",
            YTrayError.InvalidPlugin => $"插件目录无效：{detail}（所选目录或其子目录中必须包含 manifest.json）",
            YTrayError.InvalidURL => $"启动地址无效：{detail}",
            YTrayError.InvalidProxy => $"HTTP 代理地址无效：{detail}（例如 http://127.0.0.1:8083）",
            YTrayError.InvalidFlag => $"不允许覆盖实例隔离或调试参数：{detail}",
            YTrayError.LaunchFailed => $"浏览器启动失败：{detail}",
            YTrayError.RuntimeManifestFailed => $"获取浏览器版本失败：{detail}",
            YTrayError.DownloadFailed => $"运行时安装失败：{detail}",
            YTrayError.ExtensionInstallFailed => $"插件下载失败：{detail}",
            YTrayError.ScreenshotFailed => $"快速截图失败：{detail}",
            _ => detail ?? "",
        };
    }
}
