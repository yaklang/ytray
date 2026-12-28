#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    public class ExtensionFallbackTests
    {
        private const string ID = "abcdefghijklmnopabcdefghijklmnop";
        private static readonly string PluginPath = Path.GetFullPath("plugin");
        private static JObject List(bool enabled = true) => new JObject { ["extensions"] = new JArray(
            new JObject { ["id"] = ID, ["path"] = PluginPath, ["enabled"] = enabled }) };

        [TestMethod]
        public void OnlyTheManagedStartupTabCountsAsPendingForItsInstance()
        {
            var id = Guid.NewGuid();
            const string extension = "mcnaombmlombekhbonfndagbcfhmoail";
            var url = BrowserLauncher.ManagedBrowserBootstrapURL(extension, id, "A", "https://example.test", true);
            Assert.IsTrue(ScreenshotService.IsBrowserUseBootstrap(url, id));
            Assert.IsFalse(ScreenshotService.IsBrowserUseBootstrap(url, Guid.NewGuid()));
            Assert.IsFalse(ScreenshotService.IsBrowserUseBootstrap(url.Replace(extension, ID), id));
            Assert.IsFalse(ScreenshotService.IsBrowserUseBootstrap(url + "&connectionOnly=1", id));
            Assert.IsFalse(ScreenshotService.IsBrowserUseBootstrap("https://example.test/?" + url, id));
            Assert.IsFalse(ScreenshotService.IsBrowserUseBootstrap(null, id));
        }

        [TestMethod]
        public void OnlyAnExplicitDeveloperSwitchAllowsAutomaticReload()
        {
            var profile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var root = Path.Combine(profile, "Default");
            Directory.CreateDirectory(root);
            try
            {
                Assert.IsFalse(BrowserLauncher.DeveloperModeEnabled(profile));
                const string enabled = @"{""extensions"":{""ui"":{""developer_mode"":true}}}";
                File.WriteAllText(Path.Combine(root, "Preferences"), enabled);
                Assert.IsTrue(BrowserLauncher.DeveloperModeEnabled(profile));
                var secure = Path.Combine(root, "Secure Preferences");
                File.WriteAllText(secure, enabled.Replace("true", "false"));
                Assert.IsFalse(BrowserLauncher.DeveloperModeEnabled(profile));
                File.WriteAllText(secure, enabled);
                Assert.IsTrue(BrowserLauncher.DeveloperModeEnabled(profile));
                Assert.AreEqual(enabled, File.ReadAllText(secure));
            }
            finally { Directory.Delete(profile, true); }
        }

        [TestMethod]
        public async Task RestoredAgentChecksRunningWorkerAndReloadsAtMostOnce()
        {
            int reloads = 0;
            Task Reload() { reloads++; return Task.CompletedTask; }
            const string expected = "0.2.35";
            await BrowserEngineControl.VerifyWorkerAsync(expected, false, () => Task.FromResult<string?>(expected), Reload);
            await Assert.ThrowsExactlyAsync<ExtensionLoadingException>(() =>
                BrowserEngineControl.VerifyWorkerAsync(expected, false, () => Task.FromResult<string?>(null), Reload));
            Assert.AreEqual(0, reloads);
            await BrowserEngineControl.VerifyWorkerAsync(expected, true, () => Task.FromResult<string?>(reloads == 0 ? null : expected), Reload);
            Assert.AreEqual(1, reloads);
            await Assert.ThrowsExactlyAsync<ExtensionLoadingException>(() =>
                BrowserEngineControl.VerifyWorkerAsync(expected, true, () => Task.FromResult<string?>("0.2.34"), Reload));
            Assert.AreEqual(2, reloads);
        }

        [TestMethod]
        public async Task ExistingEnabledPluginDoesNotGetReloaded()
        {
            var calls = 0;
            await BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath }, false, (method, args) =>
            {
                calls++; Assert.AreEqual("Extensions.getExtensions", method);
                return Task.FromResult(List());
            });
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task MissingOrDisabledPluginsUseNewApiAndVerifyEnabledState(bool disabled)
        {
            var calls = 0;
            await BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath, PluginPath }, false, (method, args) =>
            {
                calls++;
                if (calls == 1) return Task.FromResult(disabled ? List(false) : new JObject { ["extensions"] = new JArray() });
                if (calls == 2)
                {
                    Assert.AreEqual("Extensions.loadUnpacked", method);
                    Assert.AreEqual(PluginPath, args["path"]!.Value<string>());
                    return Task.FromResult(new JObject { ["id"] = ID });
                }
                return Task.FromResult(List());
            });
            Assert.AreEqual(3, calls);
        }

        [TestMethod]
        [DataRow("invalid-id")]
        [DataRow("disabled")]
        [DataRow("wrong-path")]
        [DataRow("malformed-manifest")]
        public async Task LoadFailureCannotBeReportedAsSuccess(string failure)
        {
            var calls = 0;
            var error = await Assert.ThrowsExactlyAsync<ExtensionLoadingException>(() => BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath }, false, (method, args) =>
            {
                calls++;
                if (calls == 1) return Task.FromResult(new JObject { ["extensions"] = new JArray() });
                if (calls == 2)
                {
                    if (failure == "malformed-manifest") throw new DevToolsCommandException(-32602, "Invalid manifest");
                    return Task.FromResult(new JObject { ["id"] = failure == "invalid-id" ? "bad" : ID });
                }
                var list = List(failure != "disabled");
                if (failure == "wrong-path") list["extensions"]![0]!["path"] = Path.GetFullPath("different-plugin");
                return Task.FromResult(list);
            }));
            Assert.AreEqual(failure == "disabled", error.Disabled);
        }

        [TestMethod]
        public async Task OlderApiWithoutListingCanStillLoadAndReturnAnId()
        {
            await BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath }, false, (method, args) =>
            {
                if (method == "Extensions.getExtensions") throw new DevToolsCommandException(-32601, "Unknown method");
                return Task.FromResult(new JObject { ["id"] = ID });
            });
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task UnavailableApiOnlyRetainsLegacyWhenSupported(bool legacy)
        {
            var task = BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath }, legacy,
                (method, args) => throw new DevToolsCommandException(-32601, "Unknown method"));
            if (legacy) await task;
            else await Assert.ThrowsExactlyAsync<ExtensionLoadingException>(() => task);
        }

        [TestMethod]
        public async Task ObservedMissingPluginCannotSilentlyFallBackToLegacy()
        {
            await Assert.ThrowsExactlyAsync<ExtensionLoadingException>(() => BrowserExtensionService.EnsureLoadedAsync(new[] { PluginPath }, true,
                (method, args) => method == "Extensions.getExtensions"
                    ? Task.FromResult(new JObject { ["extensions"] = new JArray() })
                    : throw new DevToolsCommandException(-32601, "Unknown method")));
        }

        [TestMethod]
        [DataRow("136.0.1", true)]
        [DataRow("137.0.1", false)]
        [DataRow("152.0.7977.83", false)]
        [DataRow("", false)]
        public void LegacyChromeVersionBoundary(string version, bool supported)
        {
            Assert.AreEqual(supported, BrowserExtensionService.LegacyLoadingExpected(new BrowserRuntime
                { BrowserKind = BrowserKind.Chrome, Version = version }));
        }

        [TestMethod]
        [DataRow("user", "")]
        [DataRow("", "password")]
        [DataRow("user", "password")]
        public void FailedProxyAuthenticationCannotBeSkipped(string username, string password)
        {
            var prompt = new ExtensionLaunchPrompt(new BrowserRuntime(), new LaunchSettings
                { ProxyUsername = username, ProxyPassword = password }, 1, "Manifest invalid");
            Assert.IsFalse(prompt.CanSkipPlugins);
            StringAssert.Contains(prompt.Message, "Manifest invalid");
            StringAssert.Contains(prompt.Message, "代理认证");
        }
    }
}
