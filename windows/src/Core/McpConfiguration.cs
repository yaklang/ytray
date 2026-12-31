#nullable enable
using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YTray.Core
{
    public enum McpClient { Cursor, VSCode, CodexCli, ClaudeDesktop, Json }
    public enum McpService { Identity, Browser, Computer }

    internal static class McpConfiguration
    {
        internal static string YTray => Combine(true, null, null).Configuration!;

        internal static (string? Configuration, int Count) Combine(bool includeYTray,
            string? computerConfiguration, string? browserConfiguration)
        {
            var services = new JObject();
            if (includeYTray)
                services["ytray"] = new JObject { ["type"] = "http", ["url"] = McpServer.Endpoint };
            AddService(services, "ytray-system", computerConfiguration);
            AddService(services, "ytray-browser", browserConfiguration);

            if (services.Count == 0) return (null, 0);
            var configuration = new JObject { ["mcpServers"] = services };
            return (configuration.ToString(Formatting.Indented), services.Count);
        }

        internal static string ForClient(string configuration, McpClient client, bool preview)
        {
            var services = (JObject)JObject.Parse(configuration)["mcpServers"]!;
            var toml = new System.Text.StringBuilder();
            foreach (var entry in services.Properties())
            {
                var service = (JObject)entry.Value;
                var headers = service["headers"] as JObject;
                if (preview && headers != null)
                    foreach (var header in headers.Properties())
                        if (IsCredential(header.Name)) header.Value = MaskCredential(header.Name, (string?)header.Value);
                if (client == McpClient.CodexCli)
                {
                    toml.AppendLine("[mcp_servers." + TomlString(entry.Name) + "]");
                    toml.AppendLine("url = " + TomlString((string?)service["url"] ?? ""));
                    if (headers != null)
                    {
                        var pairs = headers.Properties().Select(header =>
                            TomlString(header.Name) + " = " + TomlString((string?)header.Value ?? ""));
                        toml.AppendLine("http_headers = { " + string.Join(", ", pairs) + " }");
                    }
                    toml.AppendLine();
                }
            }
            if (client == McpClient.CodexCli) return toml.ToString().TrimEnd();
            return new JObject { [client == McpClient.VSCode ? "servers" : "mcpServers"] = services }.ToString(Formatting.Indented);
        }

        private static string TomlString(string value) => JsonConvert.ToString(value).Replace("\u007f", "\\u007f");

        private static bool IsCredential(string name) =>
            new[] { "Authorization", "Token", "Key", "Secret", "Password", "Cookie", "Credential" }
                .Any(part => name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0);

        private static string MaskCredential(string name, string? value)
        {
            const string mask = "••••••••";
            if (!name.EndsWith("Authorization", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value))
                return mask;
            var parts = value!.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2 && parts[0].All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')
                ? parts[0] + " " + mask : mask;
        }

        private static void AddService(JObject services, string name, string? configuration)
        {
            if (configuration != null && JObject.Parse(configuration)["mcpServers"]?[name] is JObject service)
                services[name] = service.DeepClone();
        }
    }
}
