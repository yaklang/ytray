using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core;

namespace YTray.Tests
{
    [TestClass]
    public class McpConfigurationTests
    {
        [TestMethod]
        [DataRow(McpClient.Cursor, "mcpServers")]
        [DataRow(McpClient.CodexCli, "http_headers")]
        [DataRow(McpClient.VSCode, "servers")]
        public void PreviewRedactsCredentialsAndCopyPreservesThem(McpClient client, string expected)
        {
            var server = ProtectedService("http://127.0.0.1:51374/browser/mcp", "Bearer test-only");
            var config = McpConfiguration.Combine(false, null, ClientConfiguration("ytray-browser", server)).Configuration;
            var preview = McpConfiguration.ForClient(config, client, true);
            Assert.IsFalse(preview.Contains("test-only"));
            StringAssert.Contains(preview, expected);
            StringAssert.Contains(McpConfiguration.ForClient(config, client, false), "Bearer test-only");
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(true, false, false)]
        [DataRow(false, true, false)]
        [DataRow(false, false, true)]
        [DataRow(true, true, false)]
        [DataRow(true, false, true)]
        [DataRow(false, true, true)]
        [DataRow(true, true, true)]
        public void CombinedImportMatchesRunningServicesAndPreservesTheirCredentials(
            bool ytrayOn, bool computerOn, bool browserOn)
        {
            var computer = ProtectedService("http://127.0.0.1:51373/system/mcp", "Bearer computer-fixture");
            var browser = ProtectedService("http://127.0.0.1:51374/browser/mcp", "Bearer browser-fixture");
            var (configuration, count) = McpConfiguration.Combine(ytrayOn,
                computerOn ? ClientConfiguration("ytray-system", computer) : null,
                browserOn ? ClientConfiguration("ytray-browser", browser) : null);

            Assert.AreEqual((ytrayOn ? 1 : 0) + (computerOn ? 1 : 0) + (browserOn ? 1 : 0), count);
            if (count == 0)
            {
                Assert.IsNull(configuration);
                return;
            }

            var services = (JObject)JObject.Parse(configuration)["mcpServers"];
            Assert.AreEqual(count, services.Count);
            var ytray = ytrayOn ? new JObject { ["type"] = "http", ["url"] = McpServer.Endpoint } : null;
            Assert.IsTrue(JToken.DeepEquals(ytray, services["ytray"]), "YTray instance orchestration entry");
            Assert.IsTrue(JToken.DeepEquals(computerOn ? computer : null, services["ytray-system"]), "Computer control entry");
            Assert.IsTrue(JToken.DeepEquals(browserOn ? browser : null, services["ytray-browser"]), "Browser control entry");
        }

        [TestMethod]
        public void PreviewAndTomlPreserveCustomHeadersAndEscapeKeys()
        {
            const string name = "dev.box \"one\"";
            var service = ProtectedService("https://localhost", "Basic secret");
            var headers = (JObject)service["headers"];
            headers["X-Trace.Id"] = "value\"\\\n";
            headers["x-API-key"] = "private";
            headers["X-Access-TOKEN"] = "sensitive";
            var config = ClientConfiguration(name, service);
            var preview = JObject.Parse(McpConfiguration.ForClient(config, McpClient.Cursor, true))["mcpServers"][name]["headers"];
            Assert.AreEqual("Basic ••••••••", (string)preview["Authorization"]);
            Assert.AreEqual("••••••••", (string)preview["x-API-key"]);
            Assert.AreEqual("••••••••", (string)preview["X-Access-TOKEN"]);
            Assert.IsTrue(JToken.DeepEquals(headers["X-Trace.Id"], preview["X-Trace.Id"]));
            foreach (var redact in new[] { false, true })
            {
                var toml = McpConfiguration.ForClient(config, McpClient.CodexCli, redact);
                StringAssert.Contains(toml, "[mcp_servers.\"dev.box \\\"one\\\"\"]");
                StringAssert.Contains(toml, "\"X-Trace.Id\" = \"value\\\"\\\\\\n\"");
                StringAssert.Contains(toml, "\"x-API-key\" = \"" + (redact ? "••••••••" : "private") + "\"");
                StringAssert.Contains(toml, "\"X-Access-TOKEN\" = \"" + (redact ? "••••••••" : "sensitive") + "\"");
                Assert.AreEqual(!redact, toml.Contains("Basic secret"));
            }
        }

        private static JObject ProtectedService(string url, string authorization) => new JObject
        {
            ["type"] = "http",
            ["url"] = url,
            ["headers"] = new JObject { ["Authorization"] = authorization },
        };

        private static string ClientConfiguration(string name, JObject service) =>
            new JObject { ["mcpServers"] = new JObject { [name] = service } }.ToString();
    }
}
