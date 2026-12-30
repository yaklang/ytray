#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Core.BrowserUse;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    public class BrowserEnvironmentTests
    {
        [TestMethod]
        public void VersionFiveDefaultAndMissingTagsNormalizeWithoutDuplicatingProxySecrets()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                var data = JObject.Parse(@"{
                    'Settings': { 'ConfigurationVersion':5, 'NewIdentityNetwork': 'invalid',
                        'PresetProxyHost':'old.example', 'PresetProxyPort':8888, 'PresetProxyUsername':'test',
                        'PresetProxyPassword':'credential' },
                    'Instances':[{'Tags':null}]
                }");
                File.WriteAllText(StatePersistence.StatePath(directory), data.ToString());
                using var store = new InstanceStore(directory, false, false);
                Assert.AreEqual(6, store.Settings.ConfigurationVersion);
                Assert.AreEqual(IdentityNetwork.Direct, store.Settings.NewIdentityNetwork);
                Assert.AreEqual(0, store.Instances.Single().Tags.Count);
                Assert.AreEqual("http://old.example:8888", store.Settings.DefaultProxy.Server);
                Assert.AreEqual("credential", store.Settings.DefaultProxy.Password);
                var snapshot = store.QuickLaunchConfiguration(true)!.Snapshot();
                Assert.AreEqual(store.Settings.DefaultProxy.Id, snapshot.ProxyPresetId);
                Assert.IsFalse(JObject.FromObject(snapshot).ToString().Contains("credential"));
                Assert.IsNull(JObject.FromObject(store.Settings)["PresetProxyPassword"]);
                store.Settings.NewIdentityNetwork = IdentityNetwork.Ask;
                Assert.AreEqual(IdentityNetwork.Ask, JObject.FromObject(store.Settings).ToObject<LaunchSettings>()!.NewIdentityNetwork);
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void ExistingIdentityProxySurvivesSeparateTrayChoiceAndRestart()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                var saved = new ProxyPreset("http://one.test:8001", "One");
                var other = new ProxyPreset("https://two.test:8002", "Two");
                using (var original = new InstanceStore(directory, false, false))
                {
                    original.Settings.NewIdentityNetwork = IdentityNetwork.Proxy;
                    original.RememberPresetProxy(saved, "");
                }
                using (var migrated = new InstanceStore(directory, false, false))
                {
                    Assert.AreEqual(saved.Id, migrated.Settings.NewIdentityProxyId);
                    migrated.RememberPresetProxy(other, "");
                }
                using var reopened = new InstanceStore(directory, false, false);
                Assert.AreEqual(saved.Id, reopened.Settings.NewIdentityProxy?.Id);
                Assert.AreEqual(other.Id, reopened.Settings.DefaultProxyId);
                reopened.RemoveProxyPreset(other);
                Assert.AreEqual(saved.Id, reopened.Settings.NewIdentityProxy?.Id);
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void PersistedSnapshotOnlyUsesCredentialsForItsOwnProxy()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-proxy-" + Guid.NewGuid());
            try
            {
                using (var store = new InstanceStore(directory, false, false))
                {
                    var saved = new ProxyPreset("http://proxy.example:8080", "", "account", "saved-secret");
                    var other = new ProxyPreset("http://other.example:8080", "", "account", "other-secret");
                    store.RememberPresetProxy(saved, "");
                    var snapshot = store.QuickLaunchConfiguration(true)!.Snapshot();
                    store.Instances.Add(new BrowserInstance { Status = InstanceStatus.Stopped, SettingsSnapshot = snapshot });
                    store.RememberPresetProxy(other, "");
                }
                using var reopened = new InstanceStore(directory, false, false);
                var launch = reopened.Instances.Single().SettingsSnapshot!;
                Assert.AreEqual("", launch.ProxyPassword);
                Assert.AreEqual("saved-secret", reopened.ProxyPasswordFor(launch));
                Assert.AreEqual("", launch.ProxyPassword);
                var preset = reopened.Settings.RecentProxyPresets.Single(x => x.Id == launch.ProxyPresetId);
                preset.Username = "another";
                Assert.ThrowsExactly<YTrayException>(() => reopened.ProxyPasswordFor(launch));
                preset.Username = launch.ProxyUsername;
                preset.Server = "http://changed.example:8080";
                Assert.ThrowsExactly<YTrayException>(() => reopened.ProxyPasswordFor(launch));
                preset.Server = launch.ProxyServer;
                preset.Id = Guid.NewGuid();
                Assert.ThrowsExactly<YTrayException>(() => reopened.ProxyPasswordFor(launch));
                launch.ProxyPassword = "in-memory";
                Assert.AreEqual("in-memory", reopened.ProxyPasswordFor(launch));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void NetworkChoiceUsesExplicitIdWithoutReorderingPresets()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                using var store = new InstanceStore(directory, false, false);
                var a = new ProxyPreset("http://a.example:8888", "");
                var b = new ProxyPreset("http://b.example:8888", "");
                store.RememberPresetProxy(a, "");
                store.RememberPresetProxy(b, "");
                var instance = new BrowserInstance { Mode = LaunchMode.Isolated };
                Assert.IsFalse(store.SetNextNetwork(instance, true, a.Id));
                instance.Mode = LaunchMode.Quick;
                Assert.IsFalse(store.SetNextNetwork(instance, true, Guid.NewGuid()));
                Assert.IsTrue(store.SetNextNetwork(instance, true, a.Id));
                Assert.AreEqual(a.Id, instance.NextProxyId);
                Assert.AreEqual(b.Id, store.Settings.DefaultProxyId);
                CollectionAssert.AreEqual(new[] { b, a }, store.Settings.RecentProxyPresets);
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public async Task MetadataIsSharedUntilReloadAndInvalidManifestIsReported()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                var file = Path.Combine(directory, "manifest.json");
                File.WriteAllText(file, @"{'name':'plugin','version':'1','manifest_version':3,'description':'example',
                    'permissions':['history','storage'],'optional_permissions':['history']}");
                var plugin = new BrowserPlugin { Path = directory };
                var first = await PluginMetadata.ForAsync(plugin);
                Assert.AreEqual("", first.Error);
                Assert.AreEqual("example", first.Description);
                Assert.AreEqual(2, first.Permissions.Length);
                Assert.IsTrue(PluginMetadata.Sensitive("history"));
                Assert.IsFalse(PluginMetadata.Sensitive("storage"));
                File.WriteAllText(file, "{");
                Assert.AreSame(first, await PluginMetadata.ForAsync(plugin));
                PluginMetadata.Invalidate(plugin);
                Assert.IsFalse(string.IsNullOrEmpty((await PluginMetadata.ForAsync(plugin)).Error));
                first.Attach(plugin);
                first.Attach(plugin);
                Assert.AreSame(first, await PluginMetadata.ForAsync(plugin));
                using var store = new InstanceStore(directory, false, false);
                store.Plugins.Add(plugin);
                store.PluginUndo[plugin.Id] = (true, false);
                store.RemovePlugin(null);
                Assert.AreEqual(1, store.Plugins.Count);
                Assert.IsTrue(store.PluginUndo.ContainsKey(plugin.Id));
                store.RemovePlugin(plugin);
                Assert.IsFalse(store.PluginUndo.ContainsKey(plugin.Id));
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void RandomizationUsesOnlySelectedPresetsAndPreservesDraft()
        {
            var draft = new BrowserEnvironment
            {
                Name = "测试", RandomizeOnLaunch = true,
                RegionCandidates = new[] { "Asia/Tokyo" }, WindowCandidates = new[] { new WindowSize(1280, 800) }
            };
            var value = BrowserEnvironmentSettings.Randomized(draft);
            Assert.AreEqual("ja-JP", value.Language);
            Assert.AreEqual(1280, value.WindowWidth);
            Assert.AreEqual(1200, value.ViewportWidth);
            Assert.IsNull(draft.WindowWidth);
            Assert.AreNotSame(value.RegionCandidates, draft.RegionCandidates);
            draft.RegionCandidates = Array.Empty<string>();
            Assert.ThrowsExactly<InvalidOperationException>(() => BrowserEnvironmentSettings.Randomized(draft));
        }

        [TestMethod]
        public void ValidateRejectsEmptyOrUnknownRandomCandidates()
        {
            var draft = new BrowserEnvironment { Name = "pool", RandomizeOnLaunch = true };
            BrowserEnvironmentSettings.Validate(draft);
            foreach (var pool in new[] { Array.Empty<string>(), new[] { "Asia/Tokyo", "invalid" } })
            {
                draft.RegionCandidates = pool;
                Assert.ThrowsExactly<InvalidOperationException>(() => BrowserEnvironmentSettings.Validate(draft));
            }
            draft.RegionCandidates = null;
            foreach (var pool in new[] { Array.Empty<WindowSize>(), new[] { new WindowSize(1280, 800), new WindowSize(1280, 799) } })
            {
                draft.WindowCandidates = pool;
                Assert.ThrowsExactly<InvalidOperationException>(() => BrowserEnvironmentSettings.Validate(draft));
            }
        }

        [TestMethod]
        public void EnvironmentPersistsAndKeepsItsSavedProxy()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-environment-" + Guid.NewGuid().ToString("N"));
            try
            {
                Guid templateId;
                Guid proxyId;
                using (var store = new InstanceStore(directory, false, false))
                {
                    store.RememberPresetProxy(new ProxyPreset("http://first.proxy.test:8121", ""), "");
                    var proxy = store.Settings.RecentProxyPresets[0];
                    proxyId = proxy.Id;
                    var environment = new BrowserEnvironment
                    {
                        Name = "French",
                        Language = "fr-FR",
                        TimeZone = "Asia/Tokyo",
                        Network = BrowserEnvironmentNetwork.SavedProxy,
                        ProxyPresetId = proxyId,
                    };
                    store.SaveBrowserEnvironment(environment);
                    templateId = environment.Id;
                    store.RememberPresetProxy(new ProxyPreset(proxy.Server, ""), "");
                    Assert.AreEqual(proxyId, store.Settings.RecentProxyPresets[0].Id);
                    for (var index = 0; index < 6; index++)
                    {
                        store.RememberPresetProxy(new ProxyPreset($"http://next.proxy.test:{8200 + index}", ""), "");
                    }
                    var saved = store.Settings.RecentProxyPresets.Single(item => item.Id == proxyId);
                    var launch = store.QuickLaunchConfiguration(usePresetProxy: true, saved)!;
                    Assert.AreEqual(proxy.Server, launch.ProxyServer);
                    Assert.AreEqual("http://next.proxy.test:8205", store.Settings.PresetProxyServer);
                    environment.Language = "en-US";
                    Assert.AreEqual("fr-FR", store.BrowserEnvironments.Single().Language);
                }
                using var restored = new InstanceStore(directory, false, false);
                var stored = restored.BrowserEnvironments.Single();
                Assert.AreEqual(templateId, stored.Id);
                Assert.AreEqual("fr-FR", stored.Language);
                Assert.AreEqual(proxyId, stored.ProxyPresetId);
                Assert.IsTrue(restored.Settings.RecentProxyPresets.Any(item => item.Id == proxyId));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void RandomEnvironmentKeepsRegionalAndDisplayPairsAndLeavesTheTemplateUntouched()
        {
            var template = new BrowserEnvironment
            {
                Name = "Random", RandomizeOnLaunch = true, RuntimeId = Guid.NewGuid(), ProxyPresetId = Guid.NewGuid(),
                Network = BrowserEnvironmentNetwork.SavedProxy, PixelRatio = 1.5, Location = BrowserEnvironmentPermission.Block,
            };
            var launch = BrowserEnvironmentSettings.Randomized(template);
            BrowserEnvironmentSettings.Validate(launch);
            Assert.IsTrue(BrowserEnvironmentSettings.Regions.Any(region => region.Language == launch.Language && region.TimeZone == launch.TimeZone));
            var sizeIndex = Array.FindIndex(BrowserEnvironmentSettings.Displays, size => size.Window.Width == launch.WindowWidth && size.Window.Height == launch.WindowHeight);
            Assert.IsTrue(sizeIndex >= 0);
            Assert.AreEqual(BrowserEnvironmentSettings.Displays[sizeIndex].Viewport.Width, launch.ViewportWidth);
            Assert.AreEqual(BrowserEnvironmentSettings.Displays[sizeIndex].Viewport.Height, launch.ViewportHeight);
            Assert.AreEqual(template.RuntimeId, launch.RuntimeId);
            Assert.AreEqual(template.ProxyPresetId, launch.ProxyPresetId);
            Assert.AreEqual(template.Network, launch.Network);
            Assert.AreEqual(template.PixelRatio, launch.PixelRatio);
            Assert.AreEqual(template.Location, launch.Location);
            Assert.AreEqual("", template.Language);
            Assert.IsNull(template.WindowWidth);
        }

        [TestMethod]
        public void PrivacySettingsUpdateTheProfileWithoutClearingSiteExceptions()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-environment-privacy-" + Guid.NewGuid())).FullName;
            try
            {
                var preferences = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "Default")).FullName, "Preferences");
                File.WriteAllText(preferences, "{\"profile\":{\"content_settings\":{\"exceptions\":{}},\"default_content_setting_values\":{\"notifications\":2}}}");
                BrowserEnvironmentSettings.PrepareProfile(directory, new BrowserEnvironment
                {
                    WebRtc = BrowserEnvironmentWebRtc.DisableNonProxiedUdp, Cookies = BrowserEnvironmentCookies.BlockThirdParty,
                    Location = BrowserEnvironmentPermission.Block, Microphone = BrowserEnvironmentPermission.Ask,
                });
                var result = JObject.Parse(File.ReadAllText(preferences));
                Assert.AreEqual("disable_non_proxied_udp", (string?)result.SelectToken("webrtc.ip_handling_policy"));
                Assert.AreEqual(1, (int?)result.SelectToken("profile.cookie_controls_mode"));
                var permissions = result.SelectToken("profile.default_content_setting_values")!;
                Assert.AreEqual(2, (int?)permissions["geolocation"]);
                Assert.AreEqual(3, (int?)permissions["media_stream_mic"]);
                Assert.AreEqual(2, (int?)permissions["notifications"]);
                Assert.IsNull(permissions["media_stream_camera"]);
                Assert.IsNotNull(result.SelectToken("profile.content_settings.exceptions"));
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void EnvironmentIsAcceptedForNewInstancesOnly()
        {
            var environment = Guid.NewGuid().ToString("D");
            var instance = Guid.NewGuid().ToString("D");
            var args = new JObject { ["url"] = "https://example.test/", ["environment_id"] = environment };
            Assert.AreEqual("open", BrowserUseTools.Parse(new JObject { ["name"] = "browser_open", ["arguments"] = args }).Method);
            args["instance_id"] = instance;
            var error = Assert.ThrowsExactly<BrowserUseException>(() =>
                BrowserUseTools.Parse(new JObject { ["name"] = "browser_open", ["arguments"] = args }));
            Assert.AreEqual("invalid_arguments", error.Code);
        }

        [TestMethod]
        public async Task StartupCleanupTargetsOnlyDeclaredExtensionOptions()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-extension-options-" + Guid.NewGuid())).FullName;
            try
            {
                File.WriteAllText(Path.Combine(directory, "manifest.json"), "{\"options_ui\":{\"page\":\"settings.html\"}}");
                var id = ExtensionInstaller.ChromiumExtensionId(directory, null);
                var open = new JArray
                {
                    new JObject { ["targetId"] = "options", ["type"] = "page", ["url"] = $"chrome-extension://{id}/settings.html?install" },
                    new JObject { ["targetId"] = "embedded", ["type"] = "page", ["url"] = $"chrome://extensions/?options={id}" },
                    new JObject { ["targetId"] = "bootstrap", ["type"] = "page", ["url"] = $"chrome-extension://{id}/ytray-bootstrap.html" },
                    new JObject { ["targetId"] = "external", ["type"] = "page", ["url"] = "https://example.test/settings.html" },
                    new JObject { ["targetId"] = "manager", ["type"] = "page", ["url"] = "chrome://extensions/" },
                };
                var closed = new List<string>();
                await BrowserExtensionService.CloseInstallOptionsAsync(new[] { directory }, (method, args) =>
                {
                    if (method == "Target.getTargets") return Task.FromResult(new JObject { ["targetInfos"] = open.DeepClone() });
                    Assert.AreEqual("Target.closeTarget", method);
                    var targetId = (string)args["targetId"]!;
                    closed.Add(targetId);
                    open.OfType<JObject>().Single(item => (string?)item["targetId"] == targetId).Remove();
                    return Task.FromResult(new JObject { ["success"] = true });
                }, CancellationToken.None);
                CollectionAssert.AreEquivalent(new[] { "options", "embedded" }, closed);
            }
            finally { Directory.Delete(directory, true); }
        }
    }
}
