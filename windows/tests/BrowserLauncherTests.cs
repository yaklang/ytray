using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Models;
using YTray.Native;
using YTray.Views.Pages;

namespace YTray.Tests
{
    [TestClass]
    public class BrowserLauncherTests
    {
        private const string BundledExtensionKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA1bj9d0jEOY87aT9nk4Ov7svZVnrFPD0dJsS39exzqMIJGMkGmqQ7J4TfFLlAV3Ckm9uszkMyw1oKKM/5ejd662B2uTcolHcSzmEVKLTGLvwUylWE6YJWcb3b5G88bzkcQepnNdz3gg3JvMhwPBNMk4qeSAHtX7u6S5zjoX4AyvQg5/qs29zViUTZoPcSEprJidaMilKwGxsJ5VpgtUXCE7JoKgadm/CK4iwJF5yCmKrkCi6xFwrt/qfrLAd6qXae7d5PDztxNyU+KSHX6FUHFfvJx9cmeIjIIJiZ35RHV78oT2beATSrU70uxg6in2JMy0z9SnpoV4euJ4Xyh6f/cwIDAQAB";

        [TestMethod]
        public void StoppedAndReplacedLaunchesCannotResumeOldBrowserInitialization()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-launch-continuation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try {
                using var store = new InstanceStore(directory, discoverSystemBrowsers: false, runMaintenance: false);
                var instance = new BrowserInstance { Status = InstanceStatus.Running, DebugPort = 19221 };
                using var launch = new BrowserLauncher.LaunchResult(new Process(), instance, null,
                    new FileStream(Path.Combine(directory, "first.log"), FileMode.Create));
                var launches = (Dictionary<Guid, BrowserLauncher.LaunchResult>)typeof(InstanceStore)
                    .GetField("_launches", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
                var token = Guid.NewGuid();
                typeof(InstanceStore).GetProperty(nameof(InstanceStore.LaunchToken))!.SetValue(store, token);
                launches[instance.Id] = launch;
                Assert.IsTrue(store.IsCurrentLaunch(launch, token));

                instance.IsStopping = true;
                Assert.IsFalse(store.IsCurrentLaunch(launch, token), "Stop must revoke delayed initialization before its cleanup finishes");
                instance.IsStopping = false;
                using var restored = new BrowserLauncher.LaunchResult(new Process(), new BrowserInstance {
                    Id = instance.Id, DebugPort = instance.DebugPort, Status = InstanceStatus.Running }, null,
                    new FileStream(Path.Combine(directory, "restored.log"), FileMode.Create));
                launches[instance.Id] = restored;
                Assert.IsFalse(store.IsCurrentLaunch(launch, token), "A reused instance ID/port must not admit the old continuation");
                Assert.IsTrue(store.IsCurrentLaunch(restored, token));
                typeof(InstanceStore).GetProperty(nameof(InstanceStore.LaunchToken))!.SetValue(store, Guid.NewGuid());
                Assert.IsFalse(store.IsCurrentLaunch(restored, token));
                launches.Clear();
            } finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void ProxyAuthenticationIsBoundToLaunchEndpoint()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-proxy-auth-test-" + Guid.NewGuid());
            try
            {
                var path = ProxyAuthenticationExtension.Write(Guid.NewGuid(), "test-user", "test-password", directory, "http://PROXY.EXAMPLE:8083");
                var script = File.ReadAllText(Path.Combine(path!, "background.js"));
                StringAssert.Contains(script, "const proxyHost = \"proxy.example\"");
                StringAssert.Contains(script, "const proxyPort = 8083");
                StringAssert.Contains(script, "details.challenger?.port !== proxyPort");
                StringAssert.Contains(script, "!== proxyHost");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void InstanceNetworkLabelsDescribeLaunchSnapshotOnly()
        {
            var startup = BrowserLauncher.ManagedBrowserBootstrapURL("extension", Guid.NewGuid(), "A", "chrome://newtab/", false, "http://127.0.0.1:8083");
            StringAssert.Contains(Uri.UnescapeDataString(startup), "startupProxy=http://127.0.0.1:8083");
            StringAssert.Contains(BrowserLauncher.ManagedBrowserBootstrapURL("extension", Guid.NewGuid(), "A", "chrome://newtab/", true), "startupProxy=direct");
            var instance = new BrowserInstance { Mode = LaunchMode.Quick, SettingsSnapshot = new LaunchSettings { ProxyServer = "http://127.0.0.1:8083" } };
            var view = new BrowserInstancePresentation(instance);
            Assert.AreEqual("启动代理", view.NetworkMode);
            instance.SettingsSnapshot.ProxyServer = "";
            Assert.AreEqual("启动配置：直连", view.NetworkMode);
            instance.Mode = LaunchMode.Isolated;
            Assert.AreEqual("启动网络：默认", view.NetworkMode);
        }

        [TestMethod]
        public void LaunchAtLoginDefaultsOnOnceAndCanBeDisabled()
        {
            var backend = new TestLaunchAtLoginBackend();
            var manager = new LaunchAtLoginManager(backend);
            var settings = new LaunchSettings();
            var saveCount = 0;

            Assert.AreEqual(FirstLaunchAtLoginOutcome.Enabled,
                manager.EnableOnFirstLaunchIfNeeded(settings, () => saveCount++));
            Assert.IsTrue(manager.IsEnabled);
            Assert.AreEqual(1, backend.EnableCount);
            Assert.AreEqual(1, saveCount);
            Assert.AreEqual(FirstLaunchAtLoginOutcome.None,
                manager.EnableOnFirstLaunchIfNeeded(settings, () => saveCount++));
            Assert.AreEqual(1, backend.EnableCount);
            Assert.AreEqual(1, saveCount);

            Assert.IsTrue(manager.SetEnabled(false));
            Assert.IsFalse(manager.IsEnabled);
            Assert.AreEqual(1, backend.DisableCount);
        }

        private sealed class TestLaunchAtLoginBackend : ILaunchAtLoginBackend
        {
            public bool IsEnabled { get; private set; }
            public int EnableCount { get; private set; }
            public int DisableCount { get; private set; }

            public void Enable() { EnableCount++; IsEnabled = true; }
            public void Disable() { DisableCount++; IsEnabled = false; }
        }

        [TestMethod]
        public void DockBadgeSequenceAndValidation()
        {
            Assert.AreEqual("A", DockBadgeLabel.DefaultLabel(1));
            Assert.AreEqual("Z", DockBadgeLabel.DefaultLabel(26));
            Assert.AreEqual("AA", DockBadgeLabel.DefaultLabel(27));
            Assert.AreEqual("AB", DockBadgeLabel.DefaultLabel(28));
            Assert.AreEqual("AZ", DockBadgeLabel.DefaultLabel(52));
            Assert.AreEqual("BA", DockBadgeLabel.DefaultLabel(53));
            Assert.AreEqual("ZZ", DockBadgeLabel.DefaultLabel(702));
            Assert.AreEqual("AB", DockBadgeLabel.Normalize(" ab "));
            Assert.ThrowsExactly<YTrayException>(() => DockBadgeLabel.Normalize(""));
            Assert.ThrowsExactly<YTrayException>(() => DockBadgeLabel.Normalize("ABC"));
            Assert.ThrowsExactly<YTrayException>(() => DockBadgeLabel.Normalize("A1"));
            Assert.ThrowsExactly<YTrayException>(() => DockBadgeLabel.Normalize("中"));
        }

        [TestMethod]
        public void BrowserKindInference()
        {
            Assert.AreEqual(BrowserKind.ChromeForTesting, BrowserKindExtensions.Infer("Google Chrome for Testing", "/tmp/chrome"));
            Assert.AreEqual(BrowserKind.Edge, BrowserKindExtensions.Infer("Microsoft Edge", @"C:\Applications\Microsoft Edge.app"));
            Assert.AreEqual(BrowserKind.Edge, BrowserKindExtensions.Infer("Microsoft Edge Beta", @"C:\Applications\Microsoft Edge Beta.app"));
            Assert.AreEqual(BrowserKind.ChromeBeta, BrowserKindExtensions.Infer("Google Chrome Beta", "/tmp/chrome"));
            Assert.AreEqual(BrowserKind.ChromeCanary, BrowserKindExtensions.Infer("Google Chrome Canary", "/tmp/chrome"));
            Assert.AreEqual(BrowserKind.Chromium, BrowserKindExtensions.Infer("Chromium", "/tmp/chromium"));
            Assert.AreEqual(BrowserKind.Chrome, BrowserKindExtensions.Infer("Google Chrome", "/tmp/chrome"));
        }

        [TestMethod]
        public void RunningInstanceAdoptsTheProcessListeningOnItsDebugPort()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayProcessTransferTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var process = Process.GetCurrentProcess();
            var runtime = new BrowserRuntime
            {
                Id = Guid.NewGuid(), Name = "Test Browser", ExecutablePath = process.MainModule!.FileName,
            };
            var instance = new BrowserInstance
            {
                RuntimeID = runtime.Id,
                ProcessID = int.MaxValue,
                DebugPort = ((IPEndPoint)listener.LocalEndpoint).Port,
                StartedAt = process.StartTime,
                Status = InstanceStatus.Running,
            };
            try
            {
                StatePersistence.Save(directory, new PersistedState
                {
                    Runtimes = new List<BrowserRuntime> { runtime },
                    Instances = new List<BrowserInstance> { instance },
                });

                using var store = new InstanceStore(directory, discoverSystemBrowsers: false, runMaintenance: false);

                Assert.AreEqual(InstanceStatus.Running, store.Instances.Single().Status);
                Assert.AreEqual(process.Id, store.Instances.Single().ProcessID);
            }
            finally
            {
                listener.Stop();
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void ChromeForTestingIdentityComesFromWindowsProductMetadata()
        {
            const string testingPath = @"C:\Users\yak\Downloads\chrome-win64\chrome.exe";

            Assert.AreEqual(BrowserKind.ChromeForTesting, BrowserKindExtensions.Infer(
                "chrome", testingPath,
                "Google Chrome for Testing", "Google Chrome for Testing"),
                "The official archive path does not contain 'for testing'; its executable metadata must win.");
            Assert.AreEqual(BrowserKind.ChromeForTesting, BrowserKindExtensions.Infer(
                "Google Chrome", testingPath,
                "Google Chrome for Testing", "Google Chrome for Testing", BrowserKind.Chrome),
                "Product metadata must override the regular-Chrome scanner candidate.");
            Assert.AreEqual(BrowserKind.Chrome, BrowserKindExtensions.Infer(
                "chrome", testingPath,
                "Google Chrome", "Google Chrome"),
                "A regular Chrome executable must not be upgraded merely because of its folder name.");
            Assert.AreEqual(BrowserKind.ChromeBeta, BrowserKindExtensions.Infer(
                "Google Chrome Beta", @"C:\Program Files\Google\Chrome Beta\Application\chrome.exe",
                "Google Chrome", "Google Chrome", BrowserKind.ChromeBeta));
        }

        [TestMethod]
        public void PersistedMisclassifiedTestingRuntimeAndHistoryAreMigrated()
        {
            var runtime = new BrowserRuntime
            {
                Id = Guid.NewGuid(),
                Name = "Google Chrome",
                ExecutablePath = @"C:\Browsers\chrome-win64\chrome.exe",
                Source = RuntimeSource.Local,
                BrowserKind = BrowserKind.Chrome,
            };
            var matchingLegacy = new BrowserInstance
            {
                RuntimeID = runtime.Id,
                RuntimeName = "Google Chrome",
                RuntimeKind = BrowserKind.Chrome,
            };
            var matchingKindless = new BrowserInstance
            {
                RuntimeID = runtime.Id,
                RuntimeName = "Google Chrome",
                RuntimeKind = null,
            };
            var conflicting = new BrowserInstance
            {
                RuntimeID = runtime.Id,
                RuntimeName = "Microsoft Edge",
                RuntimeKind = BrowserKind.Edge,
            };
            var unrelated = new BrowserInstance
            {
                RuntimeID = Guid.NewGuid(),
                RuntimeName = "Google Chrome",
                RuntimeKind = BrowserKind.Chrome,
            };

            Assert.IsTrue(SystemBrowserDiscovery.NormalizeIdentity(runtime,
                "Google Chrome for Testing", "Google Chrome for Testing"));
            Assert.AreEqual(BrowserKind.ChromeForTesting, runtime.BrowserKind);
            Assert.AreEqual("Chrome for Testing", runtime.Name);

            var migrated = InstanceStore.MigrateAssociatedInstanceRuntimeIdentity(runtime,
                BrowserKind.Chrome, new[] { matchingLegacy, matchingKindless, conflicting, unrelated });

            Assert.AreEqual(2, migrated);
            Assert.AreEqual(BrowserKind.ChromeForTesting, matchingLegacy.RuntimeKind);
            Assert.AreEqual("Chrome for Testing", matchingLegacy.RuntimeName);
            Assert.AreEqual(BrowserKind.ChromeForTesting, matchingKindless.RuntimeKind);
            Assert.AreEqual(BrowserKind.Edge, conflicting.RuntimeKind);
            Assert.AreEqual(BrowserKind.Chrome, unrelated.RuntimeKind);
            Assert.IsFalse(SystemBrowserDiscovery.NormalizeIdentity(runtime,
                "Google Chrome for Testing", "Google Chrome for Testing"),
                "The migration must be idempotent on every later startup.");
        }

        [TestMethod]
        public void BrowserExecutableArchitectureComesFromPeHeader()
        {
            var executable = typeof(BrowserLauncherTests).Assembly.Location;
            var architecture = SystemBrowserDiscovery.ReadArchitecture(executable);

            Assert.IsTrue(architecture == "x86" || architecture == "x64" || architecture == "arm64",
                "A valid Windows assembly should expose a concrete PE architecture.");
        }

        [TestMethod]
        public void RuntimeInstallProgressCombinesBytesAndPercent()
        {
            Assert.AreEqual("45.3 MB / 124.6 MB (36%)",
                RuntimePage.FormatInstallProgress(47448064, 130652570, 36, true));
            Assert.AreEqual("36%", RuntimePage.FormatInstallProgress(0, null, 36, true));
            Assert.AreEqual("", RuntimePage.FormatInstallProgress(0, null, 0, false));
        }

        [TestMethod]
        public void HttpProxyNormalization()
        {
            Assert.AreEqual("http://127.0.0.1:8083", HTTPProxyAddress.Normalize("127.0.0.1:8083"));
            Assert.AreEqual("https://proxy.example:8443", HTTPProxyAddress.Normalize(" HTTPS://proxy.example:8443/ "));
            Assert.ThrowsExactly<YTrayException>(() => HTTPProxyAddress.Normalize(""));
            Assert.ThrowsExactly<YTrayException>(() => HTTPProxyAddress.Normalize("socks5://127.0.0.1:1080"));
            Assert.AreEqual("https://proxy.example:8443", HTTPProxyAddress.Build(ProxyScheme.Https, "proxy.example", 8443));
            var ep = HTTPProxyAddress.Split("http://[::1]:8083");
            Assert.AreEqual(ProxyScheme.Http, ep.Scheme);
            Assert.AreEqual("::1", ep.Host);
            Assert.AreEqual(8083, ep.Port);
        }

        [TestMethod]
        public void RemovingRecentProxyPresetKeepsTheOtherEntries()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayProxyPresetTests", Guid.NewGuid().ToString("N"));
            try
            {
                using (var store = new InstanceStore(directory, discoverSystemBrowsers: false))
                {
                    var first = new ProxyPreset("http://127.0.0.1:8083", "first");
                    var second = new ProxyPreset("https://10.0.0.2:3128", "second");
                    store.Settings.RecentProxyPresets.Add(first);
                    store.Settings.RecentProxyPresets.Add(second);

                    store.RemoveProxyPreset(first);

                    Assert.AreEqual(1, store.Settings.RecentProxyPresets.Count);
                    Assert.AreEqual(second.Id, store.Settings.RecentProxyPresets[0].Id);
                }
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void CachedRuntimeSelectorCannotOverwriteANewerPersistedDefault()
        {
            var testingId = Guid.NewGuid();
            var staleChromeId = Guid.NewGuid();

            Assert.AreEqual(
                testingId,
                RuntimeSelectionPolicy.TargetRuntimeId(testingId, staleChromeId),
                "A page refresh must use the default selected on the browser page, not its cached ComboBox value.");
            Assert.IsFalse(RuntimeSelectionPolicy.ShouldPersistUserSelection(
                isRebinding: true,
                selectedRuntimeId: staleChromeId,
                configuredDefaultId: testingId),
                "Programmatic ComboBox changes while rebinding must not be treated as user input.");
            Assert.IsTrue(RuntimeSelectionPolicy.ShouldPersistUserSelection(
                isRebinding: false,
                selectedRuntimeId: staleChromeId,
                configuredDefaultId: testingId),
                "A real user selection must still be persisted.");
        }

        [TestMethod]
        public void SelectedDefaultRuntimeSurvivesStoreReload()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayDefaultRuntimeTests", Guid.NewGuid().ToString("N"));
            var testingId = Guid.NewGuid();
            try
            {
                using (var store = new InstanceStore(directory, discoverSystemBrowsers: false))
                {
                    store.Runtimes.Add(new BrowserRuntime
                    {
                        Id = Guid.NewGuid(),
                        Name = "Google Chrome",
                        ExecutablePath = @"C:\Browsers\Chrome\chrome.exe",
                        Source = RuntimeSource.System,
                        BrowserKind = BrowserKind.Chrome,
                    });
                    var testing = new BrowserRuntime
                    {
                        Id = testingId,
                        Name = "Chrome for Testing",
                        ExecutablePath = @"C:\YTray\Runtimes\chrome.exe",
                        Source = RuntimeSource.Managed,
                        BrowserKind = BrowserKind.ChromeForTesting,
                    };
                    store.Runtimes.Add(testing);
                    store.SelectDefaultRuntime(testing);
                }

                using (var reloaded = new InstanceStore(directory, discoverSystemBrowsers: false))
                {
                    Assert.AreEqual(testingId, reloaded.Settings.DefaultRuntimeID);
                    Assert.AreEqual(testingId, reloaded.DefaultRuntime?.Id);
                    Assert.AreEqual(BrowserKind.ChromeForTesting, reloaded.DefaultRuntime?.BrowserKind);
                }
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void CustomProfileRootPersistsAndStillCreatesIsolatedInstanceDirectories()
        {
            var applicationDirectory = Path.Combine(Path.GetTempPath(), "YTrayProfileRootTests", Guid.NewGuid().ToString("N"));
            var profileRoot = Path.Combine(Path.GetTempPath(), "YTrayCustomProfiles", Guid.NewGuid().ToString("N"));
            try
            {
                using (var store = new InstanceStore(applicationDirectory, discoverSystemBrowsers: false))
                {
                    Assert.IsTrue(store.SetProfileRoot(profileRoot, out var error), error);
                    Assert.AreEqual(Path.GetFullPath(profileRoot), store.ResolveProfileRoot());
                    var first = Guid.NewGuid();
                    var second = Guid.NewGuid();
                    Assert.AreEqual(Path.Combine(profileRoot, "InstA", first.ToString()),
                        BrowserLauncher.NewProfilePath(applicationDirectory, store.ResolveProfileRoot(), "A", first));
                    Assert.AreEqual(Path.Combine(profileRoot, "InstB", second.ToString()),
                        BrowserLauncher.NewProfilePath(applicationDirectory, store.ResolveProfileRoot(), "B", second));
                }

                using (var reloaded = new InstanceStore(applicationDirectory, discoverSystemBrowsers: false))
                    Assert.AreEqual(Path.GetFullPath(profileRoot), reloaded.ResolveProfileRoot());
            }
            finally
            {
                if (Directory.Exists(applicationDirectory)) Directory.Delete(applicationDirectory, true);
                if (Directory.Exists(profileRoot)) Directory.Delete(profileRoot, true);
            }
        }

        [TestMethod]
        public void RemovingLocalRuntimeKeepsExternalBrowserFiles()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayLocalRuntimeRemovalTests", Guid.NewGuid().ToString("N"));
            try
            {
                var systemExecutable = Path.Combine(directory, "system", "chrome.exe");
                var localExecutable = Path.Combine(directory, "local", "chrome.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(systemExecutable));
                Directory.CreateDirectory(Path.GetDirectoryName(localExecutable));
                File.WriteAllText(systemExecutable, "system");
                File.WriteAllText(localExecutable, "local");
                using (var store = new InstanceStore(directory, discoverSystemBrowsers: false))
                {
                    var system = store.Upsert(new BrowserRuntime
                    {
                        Name = "Google Chrome",
                        ExecutablePath = systemExecutable,
                        Source = RuntimeSource.System,
                    });
                    var local = store.Upsert(new BrowserRuntime
                    {
                        Name = "Chrome for Testing",
                        ExecutablePath = localExecutable,
                        Source = RuntimeSource.Local,
                    });
                    store.SelectDefaultRuntime(local);

                    Assert.IsTrue(store.RemoveRuntime(local));
                    Assert.IsTrue(File.Exists(localExecutable));
                    Assert.IsFalse(store.Runtimes.Any(runtime => runtime.Id == local.Id));
                    Assert.AreEqual(system.Id, store.Settings.DefaultRuntimeID);
                }
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void ProxyProbeBuildsBasicAuthAndInterpretsResponses()
        {
            var req = ProxyConnectivityChecker.ProbeRequest(new Uri("https://example.com/"), "yak", "secret");
            var text = System.Text.Encoding.UTF8.GetString(req);
            Assert.IsTrue(text.StartsWith("CONNECT example.com:443 HTTP/1.1"));
            Assert.IsTrue(text.Contains("Proxy-Authorization: Basic eWFrOnNlY3JldA=="));

            var ok = ProxyConnectivityChecker.InterpretResponse(System.Text.Encoding.UTF8.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), true);
            Assert.IsTrue(ok.IsSuccess);
            Assert.IsTrue(ok.Message.Contains("代理和认证可用"));

            var fail = ProxyConnectivityChecker.InterpretResponse(System.Text.Encoding.UTF8.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"), true);
            Assert.IsFalse(fail.IsSuccess);
            Assert.IsTrue(fail.Message.Contains("认证失败"));
        }

        [TestMethod]
        public void StartUrlsCannotInjectBrowserArguments()
        {
            foreach (var url in new[]
            {
                "chrome://x/\" --remote-allow-origins=* \"",
                "chrome://newtab/\" --no-sandbox",
                "about:blank\" --disable-web-security",
                "https://example.com/a b",
                "https://example.com/?q=\"x\"",
                "https://example.com\\path",
            })
            {
                var settings = new LaunchSettings { HomeURL = url };
                Assert.ThrowsExactly<YTrayException>(() =>
                    BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/profile", 9333, new List<BrowserPlugin>()),
                    "不应接受启动地址：" + url);
            }

            var retry = new LaunchSettings
            {
                HomeURL = "chrome://x/\" --remote-allow-origins=* \"",
                AdditionalFlags = "--disable-extensions",
            };
            Assert.ThrowsExactly<YTrayException>(() =>
                BrowserLauncher.BuildArguments(LaunchMode.Quick, retry, "/tmp/profile", 9333, new List<BrowserPlugin>()));

            var safe = new LaunchSettings { HomeURL = "chrome://newtab/" };
            Assert.AreEqual("chrome://newtab/", BrowserLauncher.BuildArguments(
                LaunchMode.Quick, safe, "/tmp/profile", 9333, new List<BrowserPlugin>()).Last());

            var internalPage = new LaunchSettings { HomeURL = "data:text/html,%3Ctitle%3EYTray%3C/title%3E" };
            Assert.AreEqual(internalPage.HomeURL, BrowserLauncher.BuildArguments(
                LaunchMode.Isolated, internalPage, "/tmp/profile", 9333, new List<BrowserPlugin>()).Last());
        }

        [TestMethod]
        public void CommandLineArgumentsCannotEscapeTheirBoundary()
        {
            var arguments = new List<string>
            {
                @"--user-data-dir=C:\Users\Test User\profile",
                "chrome://x/\" --remote-allow-origins=* --no-sandbox \"",
                @"C:\trailing\",
                @"C:\trailing space\",
                "quote\"inside",
                "backslash-before-quote\\\"tail",
                "two-backslashes\\\\\"quote",
                "",
                "--flag=value with spaces",
                "--lang=zh-CN",
            };

            var parsed = SplitWindowsCommandLine("chrome.exe " + BrowserLauncher.BuildCommandLine(arguments));
            CollectionAssert.AreEqual(arguments, parsed.Skip(1).ToArray());
        }

        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private static string[] SplitWindowsCommandLine(string commandLine)
        {
            var argv = CommandLineToArgvW(commandLine, out var count);
            try
            {
                var arguments = new string[count];
                for (var index = 0; index < count; index++)
                    arguments[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size))!;
                return arguments;
            }
            finally { LocalFree(argv); }
        }

        [TestMethod]
        public void QuickArgumentsKeepInstanceIsolatedAndDebugLocal()
        {
            var settings = new LaunchSettings { ProxyServer = "http://127.0.0.1:8080" };
            var args = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, @"C:\tmp\profile", 9333, new List<BrowserPlugin>());
            Assert.IsTrue(args.Contains(@"--user-data-dir=C:\tmp\profile"));
            Assert.IsTrue(args.Contains("--remote-debugging-address=127.0.0.1"));
            Assert.IsTrue(args.Contains("--remote-debugging-port=9333"));
            Assert.IsTrue(args.Contains("--hide-crash-restore-bubble"));
            Assert.IsTrue(args.Contains("--remote-allow-origins=http://127.0.0.1:9333"));
            Assert.IsTrue(args.Contains("--no-first-run"));
            Assert.IsTrue(args.Contains("--no-default-browser-check"));
            Assert.IsTrue(args.Contains("--proxy-server=http://127.0.0.1:8080"));
            Assert.IsFalse(args.Contains("--no-proxy-server"));
            Assert.IsTrue(args.Contains("--force-webrtc-ip-handling-policy=disable_non_proxied_udp"));
            Assert.IsTrue(args.Contains("--ignore-certificate-errors"));
            Assert.IsTrue(args.Contains("--test-type"));
        }

        [TestMethod]
        public void TestTypeDefaultsOnButCanBeDisabledAcrossLaunchSettingsSnapshots()
        {
            var settings = new LaunchSettings { UseTestType = false };
            Assert.IsTrue(new LaunchSettings().UseTestType);
            Assert.IsFalse(settings.Clone().UseTestType);
            Assert.IsFalse(BrowserLauncher.BuildArguments(LaunchMode.Quick, settings,
                "/tmp/profile", 9333, new List<BrowserPlugin>()).Contains("--test-type"));
            Assert.IsFalse(Newtonsoft.Json.JsonConvert.DeserializeObject<LaunchSettings>(
                Newtonsoft.Json.JsonConvert.SerializeObject(settings))?.UseTestType ?? true);
        }

        [TestMethod]
        public void NoProxyAndHttpProxyLaunchesAreExclusive()
        {
            var direct = new LaunchSettings { ProxyServer = "" };
            var directArgs = BrowserLauncher.BuildArguments(LaunchMode.Quick, direct, "/tmp/direct", 9336, new List<BrowserPlugin>());
            Assert.IsTrue(directArgs.Contains("--no-proxy-server"));
            Assert.IsFalse(directArgs.Any(a => a.StartsWith("--proxy-server=")));

            var proxy = new LaunchSettings { ProxyServer = "http://127.0.0.1:8083" };
            var proxyArgs = BrowserLauncher.BuildArguments(LaunchMode.Quick, proxy, "/tmp/proxy", 9337, new List<BrowserPlugin>());
            Assert.IsTrue(proxyArgs.Contains("--proxy-server=http://127.0.0.1:8083"));
            Assert.IsFalse(proxyArgs.Contains("--no-proxy-server"));
        }

        [TestMethod]
        public void IsolatedModeDoesNotCopyProxyPluginsOrExtraFlags()
        {
            var settings = new LaunchSettings { ProxyServer = "socks5://127.0.0.1:1080", AdditionalFlags = "--incognito" };
            var plugin = new BrowserPlugin { Name = "T", Version = "1", Path = "/tmp/plugin", ManifestVersion = 3 };
            var args = BrowserLauncher.BuildArguments(LaunchMode.Isolated, settings, "/tmp/profile", 9444, new List<BrowserPlugin> { plugin });
            Assert.IsFalse(args.Any(a => a.StartsWith("--proxy-server")));
            Assert.IsFalse(args.Any(a => a.StartsWith("--load-extension")));
            Assert.IsFalse(args.Contains("--incognito"));
            Assert.IsTrue(args.Contains("--user-data-dir=/tmp/profile"));
            Assert.IsTrue(args.Contains("--ignore-certificate-errors"));
        }

        [TestMethod]
        public void CustomFlagsCannotOverrideIsolationBoundary()
        {
            var settings = new LaunchSettings { AdditionalFlags = "--user-data-dir=/tmp/shared" };
            Assert.ThrowsExactly<YTrayException>(() =>
                BrowserLauncher.BuildArguments(LaunchMode.Custom, settings, "/tmp/isolated", 9555, new List<BrowserPlugin>()));

            foreach (var flag in new[]
            {
                "--proxy-server=http://127.0.0.1:9999",
                "--no-proxy-server",
                "--proxy-pac-url=http://127.0.0.1/proxy.pac",
                "--proxy-auto-detect",
                "--proxy-bypass-list=localhost",
            })
            {
                settings.AdditionalFlags = flag;
                Assert.ThrowsExactly<YTrayException>(() =>
                    BrowserLauncher.BuildArguments(LaunchMode.Custom, settings, "/tmp/isolated", 9555, new List<BrowserPlugin>()),
                    "代理边界不应被附加参数覆盖：" + flag);
            }
        }

        [TestMethod]
        public void UnpackedPluginsUseBothChromeFlags()
        {
            var settings = new LaunchSettings();
            var plugin = new BrowserPlugin { Name = "Local", Version = "1.0", Path = "/tmp/local-extension", ManifestVersion = 3 };
            var args = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/profile", 9666, new List<BrowserPlugin> { plugin });
            Assert.IsTrue(args.Contains("--load-extension=/tmp/local-extension"));
            Assert.IsTrue(args.Contains("--disable-extensions-except=/tmp/local-extension"));
        }

        [TestMethod]
        public void ToolbarPinsUseChromiumIdsAndPreserveUnrelatedPreferences()
        {
            var root = Path.Combine(Path.GetTempPath(), "YTrayPinTests", Guid.NewGuid().ToString("N"));
            var extension = Path.Combine(root, "extension");
            var profile = Path.Combine(root, "profile");
            var preferences = Path.Combine(profile, "Default", "Preferences");
            try
            {
                Directory.CreateDirectory(extension);
                Directory.CreateDirectory(Path.GetDirectoryName(preferences));
                File.WriteAllText(Path.Combine(extension, "manifest.json"),
                    $"{{\"name\":\"Pinned\",\"version\":\"1\",\"manifest_version\":3,\"key\":\"{BundledExtensionKey}\"}}");
                File.WriteAllText(preferences,
                    "{\"browser\":{\"check_default_browser\":false},\"extensions\":{\"pinned_extensions\":[\"unrelated\"]}}");
                var plugin = new BrowserPlugin { Path = extension, PinToToolbar = true };

                Assert.AreEqual("mcnaombmlombekhbonfndagbcfhmoail", ExtensionInstaller.ChromiumExtensionId(plugin));
                Assert.AreEqual("kehclgnhmijdkcociffpmmnfhimpjolo",
                    ExtensionInstaller.ChromiumExtensionId(@"C:\YTray\Extension", null));
                BrowserLauncher.PreparePinnedExtensions(profile, new[] { plugin });
                var written = JObject.Parse(File.ReadAllText(preferences));
                Assert.AreEqual("unrelated,mcnaombmlombekhbonfndagbcfhmoail", string.Join(",",
                    written["extensions"]!["pinned_extensions"]!.Values<string>()));
                Assert.AreEqual(false, written["browser"]!["check_default_browser"]!.Value<bool>());

                plugin.PinToToolbar = false;
                BrowserLauncher.PreparePinnedExtensions(profile, Array.Empty<BrowserPlugin>(), new[] { plugin });
                written = JObject.Parse(File.ReadAllText(preferences));
                Assert.AreEqual("unrelated", string.Join(",",
                    written["extensions"]!["pinned_extensions"]!.Values<string>()));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void ManagedBrowserPreservesConfiguredFeaturesWhenEnablingBackgroundPreviews()
        {
            var extension = Path.Combine(Path.GetTempPath(), "ytray-preview-flags-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(extension);
            try
            {
                File.WriteAllText(Path.Combine(extension, "manifest.json"), new JObject
                {
                    ["key"] = BundledExtensionKey,
                }.ToString());
                var plugins = new List<BrowserPlugin> { new BrowserPlugin { Name = ExtensionInstaller.ExtensionName, Path = extension } };
                var settings = new LaunchSettings { AdditionalFlags = "--enable-features=ExistingFeature<Trial\n--disable-features=OtherFeature" };
                var instanceId = Guid.NewGuid();
                List<string> Arguments(LaunchMode mode) => BrowserLauncher.BuildArguments(mode, settings, "/tmp/profile", 9667,
                    plugins, BrowserKind.ChromeForTesting, managedInstanceId: instanceId, deferExtensionStartup: true);

                var args = Arguments(LaunchMode.Quick);
                Assert.AreEqual("--enable-features=ExistingFeature<Trial,CDPScreenshotNewSurface",
                    args.Single(argument => argument.StartsWith("--enable-features=", StringComparison.Ordinal)));
                Assert.IsTrue(args.Contains("--disable-features=OtherFeature"));
                Assert.IsFalse(Arguments(LaunchMode.Isolated).Any(argument => argument.Contains("CDPScreenshotNewSurface")));

                const string configured = "--enable-features=CDPScreenshotNewSurface<PreviewTrial";
                settings.AdditionalFlags = configured;
                Assert.AreEqual(configured, Arguments(LaunchMode.Quick)
                    .Single(argument => argument.StartsWith("--enable-features=", StringComparison.Ordinal)));
            }
            finally
            {
                Directory.Delete(extension, true);
            }
        }

        [TestMethod]
        public void ManagedExtensionReceivesTheYTrayInstanceBadgeAtStartup()
        {
            var instanceId = Guid.Parse("00000000-0000-4000-8000-000000000003");
            var settings = new LaunchSettings { HomeURL = "https://example.test/account" };
            var plugin = new BrowserPlugin { Name = ExtensionInstaller.ExtensionName, Path = "/tmp/yakit-extension" };
            var args = BrowserLauncher.BuildArguments(
                LaunchMode.Quick, settings, "/tmp/profile-c", 9667, new List<BrowserPlugin> { plugin },
                BrowserKind.ChromeForTesting, managedInstanceId: instanceId, instanceBadge: "C",
                runtimeVersion: "152.0.7977.82");

            var bootstrap = args.Single(arg => arg.Contains("/ytray-bootstrap.html"));
            StringAssert.Contains(bootstrap, "manager=ytray");
            StringAssert.Contains(bootstrap, "instanceId=00000000-0000-4000-8000-000000000003");
            StringAssert.Contains(bootstrap, "badge=C");
            StringAssert.Contains(bootstrap, "browserName=Chrome%20for%20Testing");
            StringAssert.Contains(bootstrap, "browserVersion=152.0.7977.82");
            StringAssert.Contains(bootstrap, "target=https%3A%2F%2Fexample.test%2Faccount");
            Assert.IsFalse(args.Contains(settings.HomeURL));
        }

        [TestMethod]
        public void PluginManifestIconUsesTheLargestSafeDeclaredBitmap()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayPluginIconTests", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(directory, "icons"));
                File.WriteAllText(Path.Combine(directory, "manifest.json"),
                    "{\"name\":\"Local\",\"version\":\"1\",\"manifest_version\":3," +
                    "\"icons\":{\"16\":\"icons/16.png\",\"128\":\"icons/128.png\"}}");
                using (var bitmap = new System.Drawing.Bitmap(16, 16))
                    bitmap.Save(Path.Combine(directory, "icons", "16.png"), System.Drawing.Imaging.ImageFormat.Png);
                using (var bitmap = new System.Drawing.Bitmap(128, 128))
                    bitmap.Save(Path.Combine(directory, "icons", "128.png"), System.Drawing.Imaging.ImageFormat.Png);

                Assert.AreEqual(Path.Combine(directory, "icons", "128.png"),
                    PluginIconSource.ResolveIconPath(directory));
                Assert.IsNotNull(PluginIconSource.FromDirectory(directory));
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void EnabledPluginsAreDefaultedForEveryQuickLaunch()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayPluginSelectionTests", Guid.NewGuid().ToString("N"));
            var extension = Path.Combine(directory, "extension");
            try
            {
                Directory.CreateDirectory(extension);
                File.WriteAllText(Path.Combine(extension, "manifest.json"),
                    "{\"name\":\"Local\",\"version\":\"1.0\",\"manifest_version\":3}");
                using (var store = new InstanceStore(directory, discoverSystemBrowsers: false))
                {
                    store.AddPlugin(extension);
                    var original = store.Plugins.Single();
                    Assert.AreEqual(false, original.PinToToolbar);
                    Assert.AreEqual(1, store.Settings.DefaultPluginIDs.Count);
                    Assert.AreEqual(original.Id, store.Settings.DefaultPluginIDs[0]);
                    var quick = store.QuickLaunchConfiguration(usePresetProxy: false);
                    Assert.IsNotNull(quick);
                    Assert.IsTrue(quick!.DefaultPluginIDs.Contains(original.Id));

                    File.WriteAllText(Path.Combine(extension, "manifest.json"),
                        "{\"name\":\"Local renamed\",\"version\":\"1.1\",\"manifest_version\":3}");
                    store.AddPlugin(extension);

                    Assert.AreEqual(1, store.Plugins.Count);
                    Assert.AreEqual(original.Id, store.Plugins[0].Id);
                    Assert.AreEqual("Local renamed", store.Plugins[0].Name);
                    Assert.IsTrue(store.Settings.DefaultPluginIDs.Contains(original.Id));

                    store.Plugins[0].Enabled = false;
                    store.UpdatePlugin(store.Plugins[0]);
                    Assert.AreEqual(0, store.Settings.DefaultPluginIDs.Count);

                    store.Plugins[0].Enabled = true;
                    store.UpdatePlugin(store.Plugins[0]);
                    Assert.AreEqual(original.Id, store.Settings.DefaultPluginIDs.Single());

                    var managedDirectory = ExtensionInstaller.PluginDirectory(directory, "1.0");
                    Directory.CreateDirectory(managedDirectory);
                    File.WriteAllText(Path.Combine(managedDirectory, "manifest.json"),
                        "{\"name\":\"Yakit Browser Agent\",\"version\":\"1.0\",\"manifest_version\":3}");
                    store.AddPlugin(managedDirectory);
                    var managed = store.ManagedExtension!;
                    Assert.AreEqual(true, managed.PinToToolbar);
                    store.RemovePlugin(managed);
                    Assert.IsTrue(store.Plugins.Any(plugin => plugin.Id == managed.Id));

                    managed.Enabled = false;
                    store.UpdatePlugin(managed);
                    Assert.IsFalse(store.Settings.DefaultPluginIDs.Contains(managed.Id));
                }
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void PluginRootScanFindsDirectAndBrowserProfileExtensions()
        {
            var root = Path.Combine(Path.GetTempPath(), "YTrayPluginScanTests", Guid.NewGuid().ToString("N"));
            try
            {
                var direct = Path.Combine(root, "direct");
                var nested = Path.Combine(root, "Default", "Extensions", "extension-id", "1.0_0");
                Directory.CreateDirectory(direct);
                Directory.CreateDirectory(nested);
                File.WriteAllText(Path.Combine(direct, "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(nested, "manifest.json"), "{}");

                var found = PluginDiscovery.FindDirectories(new[] { root });

                CollectionAssert.AreEquivalent(new[] { direct, nested }, found.ToArray());
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void ManagedRuntimeUninstallOnlyDeletesItsValidatedInstallDirectory()
        {
            var root = Path.Combine(Path.GetTempPath(), "YTrayRuntimeUninstallTests", Guid.NewGuid().ToString("N"));
            try
            {
                var installation = Path.Combine(root, "Runtimes", "1.2.3", RuntimeInstaller.Platform);
                var executable = Path.Combine(installation, "chrome-win64", "chrome.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(executable));
                File.WriteAllText(executable, "test");
                using (var store = new InstanceStore(root, discoverSystemBrowsers: false))
                {
                    var runtime = store.Upsert(new BrowserRuntime
                    {
                        Name = "Chrome for Testing 1.2.3",
                        Version = "1.2.3",
                        Architecture = RuntimeInstaller.Platform,
                        ExecutablePath = executable,
                        Source = RuntimeSource.Managed,
                        BrowserKind = BrowserKind.ChromeForTesting,
                    });

                    Assert.IsTrue(store.UninstallRuntime(runtime));
                    Assert.IsFalse(Directory.Exists(installation));
                    Assert.IsFalse(store.Runtimes.Any(item => item.Id == runtime.Id));
                }
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void ChromeForTestingBannerDisabledOnlyForTestingRuntime()
        {
            var settings = new LaunchSettings();
            var testing = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/cft", 9334, new List<BrowserPlugin>(), BrowserKind.ChromeForTesting);
            Assert.IsTrue(testing.Contains("--disable-infobars"));
            var regular = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/chrome", 9335, new List<BrowserPlugin>(), BrowserKind.Chrome);
            Assert.IsFalse(regular.Contains("--disable-infobars"));
        }

        [TestMethod]
        public void RestoreUsesExistingProfileAndRestoresSession()
        {
            var settings = new LaunchSettings { HomeURL = "https://should-not-open.example/" };
            var args = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/existing", 9445, new List<BrowserPlugin>(), restoreLastSession: true);
            Assert.IsTrue(args.Contains("--user-data-dir=/tmp/existing"));
            Assert.IsTrue(args.Contains("--restore-last-session"));
            Assert.IsFalse(args.Contains("https://should-not-open.example/"));
        }

        [TestMethod]
        public void OfficialChromeAndTestingExtensionCapabilities()
        {
            Assert.IsFalse(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.Chrome));
            Assert.IsFalse(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.ChromeBeta));
            Assert.IsFalse(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.ChromeCanary));
            Assert.IsTrue(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.ChromeForTesting));
            Assert.IsTrue(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.Chromium));
            Assert.IsTrue(BrowserLauncher.SupportsCommandLineExtensions(BrowserKind.Edge));
        }

        [TestMethod]
        public void ExtensionStartupWaitsOnBlankPageWhileRetainingSessionRestore()
        {
            var settings = new LaunchSettings { HomeURL = "https://example.com/", ProxyServer = "http://127.0.0.1:8083" };
            var args = BrowserLauncher.BuildArguments(LaunchMode.Quick, settings, "/tmp/profile", 9222,
                new List<BrowserPlugin> { new BrowserPlugin { Enabled = true, Path = "/tmp/plugin" } },
                BrowserKind.Chrome, restoreLastSession: true, deferExtensionStartup: true);
            Assert.AreEqual("about:blank", args.Last());
            Assert.IsFalse(args.Contains(settings.HomeURL));
            Assert.IsTrue(args.Contains("--restore-last-session"));
            Assert.IsTrue(args.Contains("--proxy-server=http://127.0.0.1:8083"));
            Assert.IsTrue(args.Contains("--load-extension=/tmp/plugin"));
        }

        [TestMethod]
        public void MissingExecutableFailsWithoutClaimingChromeCannotLoadPlugins()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayChromeCompatibilityTests", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                var executable = Path.Combine(directory, "chrome.exe");
                var extension = Path.Combine(directory, "extension");
                Directory.CreateDirectory(extension);
                File.WriteAllText(Path.Combine(extension, "manifest.json"),
                    "{\"name\":\"Local\",\"version\":\"1.0\",\"manifest_version\":3}");

                using var store = new InstanceStore(directory, discoverSystemBrowsers: false);
                var chrome = new BrowserRuntime
                {
                    Name = "Google Chrome",
                    ExecutablePath = executable,
                    Source = RuntimeSource.System,
                    BrowserKind = BrowserKind.Chrome,
                };
                store.Runtimes.Add(chrome);
                store.Settings.DefaultRuntimeID = chrome.Id;
                store.AddPlugin(extension);

                Assert.IsFalse(store.LaunchConfigured(usePresetProxy: false));
                Assert.IsNotNull(store.ErrorMessage);
                Assert.IsFalse(store.ErrorMessage.Contains("不支持由 YTray"));
                Assert.IsFalse(store.IsLaunching);
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void AumidProfileIdRuleMatchesChromiumFormat()
        {
            // Default profile -> empty profile_id
            var defaultProfile = Path.Combine(AumidResolver.DefaultChromeUserDataDir, "Default");
            Assert.AreEqual("", AumidResolver.ComputeProfileId(defaultProfile));

            // Custom user-data-dir -> parentbasename.profilebasename, alnum+dot only
            var profileA = Path.Combine(@"C:\YTray\InstA", "Default");
            Assert.AreEqual("InstA.Default", AumidResolver.ComputeProfileId(profileA));
            Assert.AreEqual("Chrome.InstA.Default", AumidResolver.BuildExpectedAumid("Chrome", AumidResolver.ComputeProfileId(profileA)));

            // Spaces stripped: "Profile 1" -> "Profile1"
            var profile1 = Path.Combine(@"C:\YTray\InstB", "Profile 1");
            Assert.AreEqual("InstB.Profile1", AumidResolver.ComputeProfileId(profile1));
        }

        [TestMethod]
        public void InstanceAumidIsStableUniqueAndUsesCanonicalIconPropertyKey()
        {
            var id = Guid.Parse("492bec6a-f532-4d92-b6ef-4213dd1239ff");
            var same = AumidResolver.BuildInstanceAumid(BrowserKind.Chrome, "A", id);
            Assert.AreEqual("YTray.Chrome.InstA.492bec6af5324d92b6ef4213dd1239ff", same);
            Assert.AreEqual(same, AumidResolver.BuildInstanceAumid(BrowserKind.Chrome, "A", id));
            Assert.AreNotEqual(same, AumidResolver.BuildInstanceAumid(BrowserKind.Chrome, "B", id));
            Assert.IsTrue(same.Length <= 128);
            Assert.IsFalse(same.Contains(" "));

            // propkey.h: RelaunchIconResource = PID 3; RelaunchDisplayNameResource = PID 4.
            Assert.AreEqual(3, Win32.PKEY_AppUserModel_RelaunchIconResource.pid);
            Assert.AreEqual(4, Win32.PKEY_AppUserModel_RelaunchDisplayNameResource.pid);
        }

        [TestMethod]
        public void PropVariantUsesComAllocatorAndClearsSafely()
        {
            var value = PROPVARIANT.FromString("YTray.Chrome.InstA.test");
            Assert.AreEqual("YTray.Chrome.InstA.test", value.AsString());
            value.Dispose();
            Assert.AreEqual(PROPVARIANT.VT_EMPTY, value.vt);
            Assert.AreEqual(IntPtr.Zero, value.pwszVal);
        }

        [TestMethod]
        public void ProxyReportAggregatesSuccessAcrossTargets()
        {
            var report = new ProxyCheckReport
            {
                Details = new List<ProxyCheckDetail>
                {
                    new ProxyCheckDetail { Target = "https://example.com/", IsSuccess = false, Message = "超时" },
                    new ProxyCheckDetail { Target = "https://baidu.com/", IsSuccess = true, Message = "检测成功" },
                    new ProxyCheckDetail { Target = "https://google.com/", IsSuccess = false, Message = "连接失败" },
                },
            };
            Assert.IsTrue(report.IsSuccess);
            Assert.AreEqual(1, report.SuccessCount);
            Assert.IsTrue(report.Message.Contains("1/3"));
        }

        [TestMethod]
        public void StatePersistenceCreatesFirstStateFileAndKeepsEdgeDockPreferences()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayTests", Guid.NewGuid().ToString("N"));
            try
            {
                var state = new PersistedState
                {
                    Settings = new LaunchSettings
                    {
                        EdgeDockEnabled = false,
                        EdgeDockOnLeft = true,
                        EdgeDockYPercent = 37,
                        ThemePreference = AppThemePreference.Dark,
                    },
                };

                StatePersistence.Save(directory, state);

                Assert.IsTrue(File.Exists(StatePersistence.StatePath(directory)));
                var loaded = StatePersistence.Load(directory);
                Assert.IsNotNull(loaded);
                Assert.IsFalse(loaded.Settings.EdgeDockEnabled);
                Assert.IsTrue(loaded.Settings.EdgeDockOnLeft);
                Assert.AreEqual(37, loaded.Settings.EdgeDockYPercent);
                Assert.AreEqual(AppThemePreference.Dark, loaded.Settings.ThemePreference);
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void StatePersistenceNormalizesNullCollectionsFromLegacyOrDamagedJson()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayNullStateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(StatePersistence.StatePath(directory),
                    "{\"Runtimes\":null,\"Plugins\":null,\"Instances\":null,\"Settings\":null}");
                var loaded = StatePersistence.Load(directory);
                Assert.IsNotNull(loaded);
                Assert.IsNotNull(loaded.Runtimes);
                Assert.IsNotNull(loaded.Plugins);
                Assert.IsNotNull(loaded.Instances);
                Assert.IsNotNull(loaded.Settings);
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void LaunchSettingsCloneDoesNotAliasMutableCollectionsOrSecrets()
        {
            var pluginId = Guid.NewGuid();
            var presetId = Guid.NewGuid();
            var original = new LaunchSettings
            {
                ProxyPassword = "secret",
                DefaultPluginIDs = new List<Guid> { pluginId },
                RecentProxyPresets = new List<ProxyPreset>
                {
                    new ProxyPreset("http://127.0.0.1:8080", "local", "user", "pass") { Id = presetId },
                },
            };

            var clone = original.Clone();
            clone.DefaultPluginIDs.Clear();
            clone.RecentProxyPresets[0].Remark = "changed";
            clone.ProxyPassword = "changed";

            Assert.AreEqual(1, original.DefaultPluginIDs.Count);
            Assert.AreEqual("local", original.RecentProxyPresets[0].Remark);
            Assert.AreEqual(presetId, clone.RecentProxyPresets[0].Id);
            Assert.AreEqual("secret", original.ProxyPassword);
        }

        [TestMethod]
        public void MirrorVersionDisplaysItsVersionAndFiltersForCurrentWindowsArchitecture()
        {
            var compatible = new MirrorVersion
            {
                Version = "150.0.7339.2",
                Artifacts = new List<MirrorArtifact>
                {
                    new MirrorArtifact { OS = "windows", Arch = RuntimeInstaller.Architecture, Format = "zip" },
                },
            };
            var incompatible = new MirrorVersion
            {
                Version = "149.0.7000.1",
                Artifacts = new List<MirrorArtifact>
                {
                    new MirrorArtifact { OS = "linux", Arch = "x64", Format = "zip" },
                },
            };

            Assert.AreEqual("150.0.7339.2", compatible.ToString());
            Assert.IsTrue(RuntimeInstaller.IsCompatible(compatible));
            Assert.IsFalse(RuntimeInstaller.IsCompatible(incompatible));
        }

        [TestMethod]
        public void InstallProgressFormatsBytesForUserFacingStatus()
        {
            Assert.AreEqual("512 B", RuntimeInstaller.FormatBytes(512));
            Assert.AreEqual("1.5 KB", RuntimeInstaller.FormatBytes(1536));
            Assert.AreEqual("2.0 MB", RuntimeInstaller.FormatBytes(2L * 1024 * 1024));
        }

        [TestMethod]
        public void ThemePaletteMutatesLiveBrushesAndUsesGrayDarkBorders()
        {
            var background = new SolidColorBrush(Colors.White);
            var hairline = new SolidColorBrush(Colors.White);
            var windowBorder = new SolidColorBrush(Colors.White);
            var resources = new ResourceDictionary
            {
                ["AppBackgroundColor"] = Colors.White,
                ["AppBackgroundBrush"] = background,
                ["HairlineColor"] = Colors.White,
                ["HairlineBrush"] = hairline,
                ["WindowBorderColor"] = Colors.White,
                ["WindowBorderBrush"] = windowBorder,
            };

            ThemeManager.ApplyPalette(resources, dark: true);

            Assert.AreSame(background, resources["AppBackgroundBrush"]);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#121417"), background.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#2A3038"), hairline.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#363D47"), windowBorder.Color);
            Assert.IsTrue(hairline.Color.R < 64 && hairline.Color.G < 64 && hairline.Color.B < 64,
                "Dark-theme separators must stay gray instead of becoming white.");

            var floatingBorder = new SolidColorBrush(Colors.White);
            var floatingHairline = new SolidColorBrush(Colors.White);
            var floatingSurface = new LinearGradientBrush(Colors.White, Colors.White, 90);
            var floatingResources = new ResourceDictionary
            {
                ["WidgetBorderBrush"] = floatingBorder,
                ["WidgetHairlineBrush"] = floatingHairline,
                ["WidgetSurfaceBrush"] = floatingSurface,
            };
            ThemeManager.ApplyLocalPalette(floatingResources, dark: true);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FF343B46"), floatingBorder.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FF282E37"), floatingHairline.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FF1D2127"), floatingSurface.GradientStops[0].Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FF171A1F"), floatingSurface.GradientStops[1].Color);

            ThemeManager.ApplyPalette(resources, dark: false);
            ThemeManager.ApplyLocalPalette(floatingResources, dark: false);

            Assert.AreSame(background, resources["AppBackgroundBrush"]);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#F5F6F8"), background.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#E3E6EB"), hairline.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#D0D5DD"), windowBorder.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FFD4D8E0"), floatingBorder.Color);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FFE4E7EC"), floatingHairline.Color);
        }

        [TestMethod]
        public void BadgedProcessIconRendersAVisibleOverlay()
        {
            using (var icon = BrowserProcessIcon.RenderIcon(null, "A", 64))
            {
                Assert.AreEqual(64, icon.Width);
                Assert.AreEqual(64, icon.Height);
                Assert.IsTrue(icon.GetPixel(12, 12).A > 0, "A badge should occupy the top-left icon area");
                var center = icon.GetPixel(18, 18);
                Assert.IsTrue(center.R < 90 && center.G < 90 && center.B < 90,
                    "The instance letter should use a dark high-contrast foreground on orange");
                Assert.AreEqual(0, icon.GetPixel(58, 58).A,
                    "The bottom-right corner must remain available for Chrome for Testing's T badge");
            }
        }

        [TestMethod]
        public void BadgedBrowserImageSourceUsesTheTaskbarComposite()
        {
            var executable = typeof(BrowserLauncherTests).Assembly.Location;
            var source = BrowserIconSource.FromExecutableWithBadge(executable, "B")
                as System.Windows.Media.Imaging.BitmapSource;

            Assert.IsNotNull(source, "Instance tables should render a single composited browser icon.");
            Assert.IsTrue(source!.PixelWidth >= 32 && source.PixelHeight >= 32);
            Assert.IsTrue(source.IsFrozen, "The composited image must be safe to reuse across WPF views.");
            Assert.AreSame(source, BrowserIconSource.FromExecutableWithBadge(executable, "B"),
                "Composited list icons should be cached instead of rendered during every refresh.");
        }

        [TestMethod]
        public void CdpThumbnailLoadsFromStreamWithoutUriCacheFailure()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayThumbnailTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "preview.jpg");
            try
            {
                using (var bitmap = new System.Drawing.Bitmap(124, 76))
                using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                {
                    graphics.Clear(System.Drawing.Color.CornflowerBlue);
                    bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Jpeg);
                }

                var source = InstanceThumbnailImageSource.LoadNowForTests(path) as System.Windows.Media.Imaging.BitmapSource;
                Assert.IsNotNull(source, "A valid CDP JPEG must not fall back to the loading placeholder");
                Assert.IsTrue(source.PixelWidth > 0 && source.PixelHeight > 0);
                Assert.IsTrue(source.IsFrozen, "The decoded preview must be safe to reuse across WPF refreshes");
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void ProcessIconWritesNativeTaskbarSizes()
        {
            var directory = Path.Combine(Path.GetTempPath(), "YTrayIconTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var id = Guid.NewGuid();
                var path = BrowserProcessIcon.Write(typeof(BrowserLauncherTests).Assembly.Location, "B", id, directory);
                using (var stream = File.OpenRead(path))
                using (var reader = new BinaryReader(stream))
                {
                    Assert.AreEqual((ushort)0, reader.ReadUInt16());
                    Assert.AreEqual((ushort)1, reader.ReadUInt16());
                    Assert.AreEqual((ushort)8, reader.ReadUInt16());
                    var sizes = new List<int>();
                    for (var index = 0; index < 8; index++)
                    {
                        var width = reader.ReadByte();
                        reader.ReadBytes(15);
                        sizes.Add(width == 0 ? 256 : width);
                    }
                    CollectionAssert.AreEqual(new[] { 16, 20, 24, 32, 40, 48, 64, 256 }, sizes);
                }
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }
    }
}
