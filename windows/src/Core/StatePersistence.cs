#nullable enable
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Linq;
using YTray.Models;

namespace YTray.Core
{
    /// <summary>
    /// Persists application state to state.json with ACL restricted to the current user
    /// (mirrors macOS 0600 permissions on state.json).
    /// </summary>
    public static class StatePersistence
    {
        public static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
            DateFormatHandling = DateFormatHandling.IsoDateFormat,
        };

        public static string StatePath(string applicationDirectory) =>
            Path.Combine(applicationDirectory, "state.json");

        public static PersistedState? Load(string applicationDirectory)
        {
            var path = StatePath(applicationDirectory);
            if (!File.Exists(path)) return null;
            try
            {
                var json = File.ReadAllText(path);
                var data = JObject.Parse(json);
                var state = data.ToObject<PersistedState>(JsonSerializer.Create(JsonSettings)) ?? new PersistedState();
                state.Runtimes = state.Runtimes ?? new System.Collections.Generic.List<BrowserRuntime>();
                state.Plugins = state.Plugins ?? new System.Collections.Generic.List<BrowserPlugin>();
                state.Instances = state.Instances ?? new System.Collections.Generic.List<BrowserInstance>();
                if (state.Settings == null) state.Settings = new LaunchSettings();
                if (data["Settings"] is JObject settings && (settings.Value<int?>("ConfigurationVersion") ?? 0) < 6)
                    ImportDefaultProxy(state.Settings, settings);
                return state;
            }
            catch
            {
                return null;
            }
        }

        // Released v5 persisted editable fields separately from the list of recently used endpoints.
        private static void ImportDefaultProxy(LaunchSettings settings, JObject old)
        {
            string server;
            try
            {
                server = old.Value<string>("PresetProxyHost") is string host
                    ? HTTPProxyAddress.Build((ProxyScheme)(old.Value<int?>("PresetProxyScheme") ?? 0), host, old.Value<int?>("PresetProxyPort") ?? 8083)
                    : HTTPProxyAddress.Normalize(old.Value<string>("PresetProxyServer") ?? LaunchSettings.DefaultPresetProxyServer);
            }
            catch (YTrayException error)
            {
                CrashGuard.Record("migrate-default-proxy", error);
                return;
            }
            var preset = new ProxyPreset(server, old.Value<string>("PresetProxyRemark"),
                old.Value<string>("PresetProxyUsername"), old.Value<string>("PresetProxyPassword"));
            var existing = settings.RecentProxyPresets.FirstOrDefault(item => item != null &&
                string.Equals(item.Server, server, StringComparison.OrdinalIgnoreCase) && item.Username == preset.Username);
            if (existing != null)
            {
                preset.Id = existing.Id;
                settings.RecentProxyPresets.Remove(existing);
            }
            settings.RecentProxyPresets.Insert(0, preset);
            settings.DefaultProxyId = preset.Id;
        }

        public static void Save(string applicationDirectory, PersistedState state)
        {
            if (string.IsNullOrWhiteSpace(applicationDirectory))
                throw new ArgumentException("Application directory is required.", nameof(applicationDirectory));
            if (state == null) throw new ArgumentNullException(nameof(state));
            Directory.CreateDirectory(applicationDirectory);
            var path = StatePath(applicationDirectory);
            var json = JsonConvert.SerializeObject(state, JsonSettings);
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, json);
                // File.Replace requires an existing destination. The previous implementation
                // silently failed on first launch, so state.json was never created.
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                RestrictToCurrentUser(path);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>Set the file ACL so only the current user account has read/write access.</summary>
        public static void RestrictToCurrentUser(string path)
        {
            try
            {
                var fileInfo = new FileInfo(path);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(true, false); // disable inheritance
                var sid = WindowsIdentity.GetCurrent().User;
                if (sid == null) return;
                var rule = new FileSystemAccessRule(sid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow);
                security.AddAccessRule(rule);
                fileInfo.SetAccessControl(security);
            }
            catch
            {
                // ACL restriction is best-effort; on some file systems it may not apply.
            }
        }

        /// <summary>Per-build application data under %LOCALAPPDATA%.</summary>
        public static string DefaultApplicationDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), YTrayBuildInfo.ApplicationName);
    }
}
