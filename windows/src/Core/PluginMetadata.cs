#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YTray.Models;

namespace YTray.Core
{
    internal sealed class PluginMetadata
    {
        private static readonly ConditionalWeakTable<BrowserPlugin, Lazy<Task<PluginMetadata>>> Cache = new();
        internal string Directory { get; private set; } = "";
        internal PluginManifest Manifest { get; private set; } = new();
        internal string Description { get; private set; } = "";
        internal string ExtensionId { get; private set; } = "";
        internal string Error { get; private set; } = "";
        internal string IconPath { get; private set; } = "";
        internal ImageSource? Icon { get; private set; }
        internal string[] Permissions { get; private set; } = Array.Empty<string>();
        internal static bool Sensitive(string permission) =>
            permission is "cookies" or "history" or "debugger" or "nativeMessaging" or "webRequest" or
            "webRequestBlocking" or "proxy" or "clipboardRead" or "<all_urls>" || permission.Contains("://*");

        internal static Task<PluginMetadata> ForAsync(BrowserPlugin plugin)
        {
            Lazy<Task<PluginMetadata>> metadata;
            lock (Cache)
                metadata = Cache.GetValue(plugin, key => new Lazy<Task<PluginMetadata>>(() => Task.Run(() => Read(key.Path))));
            return metadata.Value;
        }

        internal static void Invalidate(BrowserPlugin plugin)
        {
            lock (Cache) Cache.Remove(plugin);
        }

        internal void Attach(BrowserPlugin plugin)
        {
            lock (Cache)
            {
                Cache.Remove(plugin);
                Cache.Add(plugin, new Lazy<Task<PluginMetadata>>(() => Task.FromResult(this)));
            }
        }

        internal static PluginMetadata Read(string directory)
        {
            try
            {
                var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
                var manifest = json.ToObject<PluginManifest>();
                if (manifest == null || json["name"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(manifest.Name) ||
                    json["version"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(manifest.Version) ||
                    json["manifest_version"]?.Type != JTokenType.Integer || manifest.ManifestVersion is not (2 or 3))
                    throw new JsonException("清单的名称、版本或 manifest_version 无效。");
                var description = json.Value<string>("description");
                var permissions = new[] { "permissions", "host_permissions", "optional_permissions", "optional_host_permissions" }
                    .Where(key => json[key] != null).SelectMany(key =>
                    {
                        if (json[key] is not JArray values || values.Any(item => item.Type != JTokenType.String))
                            throw new JsonException(key + " 必须为字符串数组。");
                        return values.Values<string>().OfType<string>();
                    }).Distinct().ToArray();
                var path = PluginIconSource.ResolveIconPath(directory, json);
                return new PluginMetadata
                {
                    Directory = directory, Manifest = manifest, IconPath = path,
                    Icon = PluginIconSource.FromResolvedPath(path, directory),
                    ExtensionId = ExtensionInstaller.ChromiumExtensionId(directory, manifest.Key),
                    Description = string.IsNullOrWhiteSpace(description) || description!.StartsWith("__MSG_", StringComparison.Ordinal)
                        ? directory : description,
                    Permissions = permissions
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or FormatException or InvalidCastException or OverflowException or System.Security.SecurityException)
            {
                return new PluginMetadata { Directory = directory, Error = "无法读取插件清单 · " + error.Message };
            }
        }
    }
}
