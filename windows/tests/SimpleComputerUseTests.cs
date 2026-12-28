#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;
using YTray.Models;
using YTray.Native;

namespace YTray.Tests
{
    [TestClass]
    public class SimpleComputerUseTests
    {
        [TestMethod, TestCategory("ControlProtocol")]
        public void RefreshedControlMustStillMatchTheValueBeforeMutation()
        {
            var previous = new JObject { ["role"] = "Edit", ["value"] = "draft ", ["element_token"] = "a", ["frame"] = new JObject() };
            var current = (JObject)previous.DeepClone();
            var view = new JObject { ["elements"] = new JArray(current) };
            JObject Match(string action) => SystemControlController.MatchControl(view, previous, action);

            Assert.AreSame(current, Match("type_text"));
            current["value"] = "draft";
            Assert.ThrowsExactly<ControlException>(() => Match("type_text"));
            Assert.AreSame(current, Match("scroll"));
            current["element_token"] = "b";
            current["value"] = "draft ";
            Assert.AreSame(current, Match("type_text"));
            previous["value_truncated"] = true;
            Assert.ThrowsExactly<ControlException>(() => Match("type_text"));

            previous["role"] = current["role"] = "CheckBox";
            previous["checked"] = current["checked"] = false;
            Assert.AreSame(current, Match("click"));
            current["indeterminate"] = true;
            Assert.ThrowsExactly<ControlException>(() => Match("click"));
            current.Remove("indeterminate");
            current["checked"] = true;
            Assert.ThrowsExactly<ControlException>(() => Match("click"));
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void UserInputStopsTheNextBatchWithoutReleasingUnsentKeys()
        {
            uint tick = 1;
            using (var before = new WindowsNativeInput.ForegroundGuard(() => tick)) {
                tick++;
                var stopped = Assert.ThrowsExactly<ControlException>(before.Check);
                Assert.AreEqual("NotStarted", stopped.ExecutionState);
                Assert.AreEqual("UserIntervened", stopped.Code);
            }
            using (var between = new WindowsNativeInput.ForegroundGuard(() => tick)) {
                between.Check();
                tick++;
                between.Submitted();
                between.Check();
                tick++;
                Assert.AreEqual("Unknown", Assert.ThrowsExactly<ControlException>(between.Check).ExecutionState);
            }
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 2, 1, 0 },
                Enumerable.Range(0, 7).Select(n => WindowsNativeInput.PendingKeyUps(n, 6, false)).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1, 0, 1, 0 },
                Enumerable.Range(0, 5).Select(n => WindowsNativeInput.PendingKeyUps(n, 4, true)).ToArray());
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void DiscoveryHasCompactActionsAndNoSessionWorkflow()
        {
            using var controller = new SystemControlController(Path.Combine(Path.GetTempPath(), "ytray-simple-schema-" + Guid.NewGuid().ToString("N")));
            var tools = controller.Tools().OfType<JObject>().ToArray();
            CollectionAssert.AreEquivalent(new[] { "list_apps", "list_windows", "get_window_state", "get_desktop_state", "system_status", "launch_app", "open_folder", "activate_window", "click", "type_text", "press_key", "scroll", "drag", "set_window_bounds" }, tools.Select(t => (string)t["name"]!).ToArray());
            foreach (var tool in tools) {
                var properties = (JObject)tool["inputSchema"]!["properties"]!;
                foreach (var name in new[] { "session_id", "runtime_generation", "observation_id", "request_id", "deadline", "target_ref" }) Assert.IsNull(properties[name]);
            }
            foreach (var name in new[] { "click", "type_text", "press_key", "scroll" })
                Assert.AreEqual("string", (string?)tools.Single(tool => (string?)tool["name"] == name)["inputSchema"]?["properties"]?["state_id"]?["type"]);
            foreach (var name in new[] { "get_window_state", "launch_app", "open_folder", "activate_window", "click", "type_text", "press_key", "scroll", "drag", "set_window_bounds" })
                Assert.AreEqual("background", (string?)tools.Single(tool => (string?)tool["name"] == name)["inputSchema"]?["properties"]?["delivery_mode"]?["default"], name);
            var key = tools.Single(t => (string)t["name"]! == "press_key");
            ControlJson.Validate(new JObject { ["window_id"] = 42, ["key"] = "ctrl+l" }, (JObject)key["inputSchema"]!);
            var folder = tools.Single(t => (string)t["name"]! == "open_folder");
            Assert.IsFalse((bool)folder["annotations"]!["readOnlyHint"]!);
            Assert.ThrowsExactly<ControlException>(() => ControlJson.Validate(new JObject(), (JObject)folder["inputSchema"]!));
            ControlJson.Validate(new JObject { ["path"] = @"C:\Code" }, (JObject)folder["inputSchema"]!);
            var drag = (JObject)tools.Single(t => (string)t["name"]! == "drag")["inputSchema"]!;
            var gesture = new JObject { ["window_id"] = 42, ["from_x"] = 10, ["from_y"] = 20, ["to_x"] = 100, ["to_y"] = 120 };
            Assert.ThrowsExactly<ControlException>(() => ControlJson.Validate(gesture, drag));
            gesture["state_id"] = "latest-image";
            ControlJson.Validate(gesture, drag);
            var resize = (JObject)tools.Single(t => (string)t["name"]! == "set_window_bounds")["inputSchema"]!;
            ControlJson.Validate(new JObject { ["window_id"] = 42, ["x"] = -1200, ["width"] = 1000 }, resize);
            Assert.ThrowsExactly<ControlException>(() => ControlJson.Validate(new JObject { ["window_id"] = 42, ["height"] = -1 }, resize));
            var read = (JObject)tools.Single(t => (string)t["name"]! == "get_window_state")["inputSchema"]!;
            ControlJson.Validate(new JObject { ["window_id"] = 42, ["region"] = new JObject { ["x"] = 10, ["y"] = 20, ["width"] = 300, ["height"] = 100 } }, read);
            Assert.ThrowsExactly<ControlException>(() => ControlJson.Validate(new JObject { ["window_id"] = 42, ["region"] = new JObject { ["x"] = 0, ["y"] = 0, ["width"] = 0, ["height"] = 100 } }, read));
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void OpenFolderPreparesOnlyAnExistingAbsoluteDirectoryForShell()
        {
            var root = Path.Combine(Path.GetTempPath(), "ytray-folder-" + Guid.NewGuid().ToString("N"));
            const string name = "测试 文件夹";
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            try
            {
                var start = WindowsApplicationControl.FolderStartInfo(Path.Combine(root, ".", name));
                Assert.AreEqual(directory, start.FileName);
                Assert.AreEqual("open", start.Verb);
                Assert.IsTrue(start.UseShellExecute);
                Assert.AreEqual("", start.Arguments);

                foreach (var invalid in new[] { "", "relative", @"C:relative", @"\relative", "https://example.test/", @"\\?\C:\" })
                    Assert.AreEqual("InvalidPath", Assert.ThrowsExactly<ControlException>(() => WindowsApplicationControl.FolderStartInfo(invalid)).Code);

                var file = Path.Combine(root, "file.txt");
                File.WriteAllText(file, "fixture");
                foreach (var unavailable in new[] { file, Path.Combine(root, "missing") })
                    Assert.AreEqual("FolderUnavailable", Assert.ThrowsExactly<ControlException>(() => WindowsApplicationControl.FolderStartInfo(unavailable)).Code);
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod, TestCategory("ControlAuthorization")]
        public async Task OpenFolderRequiresEnabledControl()
        {
            using var controller = new SystemControlController(Path.Combine(Path.GetTempPath(), "ytray-folder-auth-" + Guid.NewGuid().ToString("N")));
            var error = await Assert.ThrowsExactlyAsync<ControlException>(() =>
                controller.CallAsync("open_folder", new JObject { ["path"] = Path.GetTempPath() }));
            Assert.AreEqual("ControlDisabled", error.Code);
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void NativeActionFailuresKeepTheirConcreteCauseWithinABoundedMessage()
        {
            var result = new JObject { ["structuredContent"] = new JObject { ["code"] = "tool_invocation_failed" },
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "Cannot establish foreground for target window" }) };
            ((JArray)result["content"]!).Add(new JObject { ["type"] = "text", ["text"] = "{\"session_id\":\"private\",\"runtime_generation\":\"private\"}" });
            Assert.AreEqual("Cannot establish foreground for target window", SystemControlController.ActionErrorMessage(result));
            result["structuredContent"]!["error"] = new JObject { ["message"] = new string('x', 1200) };
            Assert.AreEqual(801, SystemControlController.ActionErrorMessage(result).Length);
        }

        [TestMethod, TestCategory("ControlAuthorization")]
        public async Task QueuedCompactRequestCannotRunAfterTheUserGrantChanges()
        {
            using var controller = new SystemControlController(Path.Combine(Path.GetTempPath(), "ytray-queued-grant-" + Guid.NewGuid().ToString("N")));
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var grant = typeof(SystemControlController).GetField("_grant", flags)!;
            var enabled = typeof(SystemControlController).GetProperty(nameof(SystemControlController.IsEnabled))!;
            var interaction = (SemaphoreSlim)typeof(SystemControlController).GetField("_interaction", flags)!.GetValue(controller)!;
            // Keep this protocol test off the actual desktop: simulate an admitted
            // grant and occupy the queue without starting the native worker.
            grant.SetValue(controller, new ControlSessionOptions());
            enabled.SetValue(controller, true);
            await interaction.WaitAsync();
            var pending = controller.CallAsync("system_status", new JObject(), controller.Generation);
            Assert.IsFalse(pending.IsCompleted, "The public request should be queued");
            grant.SetValue(controller, new ControlSessionOptions());
            interaction.Release();
            var error = await Assert.ThrowsExactlyAsync<ControlException>(async () => await pending);
            Assert.AreEqual("GrantRevoked", error.Code);
            Assert.IsNull(controller.WorkerProcessId, "An old queued request must not start a new worker");
        }

        [TestMethod, TestCategory("ControlAuthorization")]
        public async Task CompactRequestHonorsTheGatewayGenerationBeforeAdmission()
        {
            using var controller = new SystemControlController(Path.Combine(Path.GetTempPath(), "ytray-old-generation-" + Guid.NewGuid().ToString("N")));
            var error = await Assert.ThrowsExactlyAsync<ControlException>(() => controller.CallAsync("system_status", new JObject(), "revoked-generation"));
            Assert.AreEqual("RuntimeGenerationMismatch", error.Code);
            Assert.IsNull(controller.WorkerProcessId);
        }

        [TestMethod, TestCategory("ControlDesktop")]
        public async Task FirstBackgroundClickAndTextReplacementPreserveForegroundAndPointer()
        {
            if (Environment.GetEnvironmentVariable("YTRAY_CONTROL_INTERACTIVE") != "1")
                Assert.Inconclusive("Run the independent desktop fixture with -Interactive");
            var executable = Environment.GetEnvironmentVariable("YTRAY_CONTROL_FIXTURE_EXE") ?? "";
            Assert.IsTrue(File.Exists(executable), "Build the independent ControlFixture first");
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-background-" + Guid.NewGuid().ToString("N"))).FullName;
            var stateFile = Path.Combine(root, "fixture.json");
            using var fixture = Process.Start(new ProcessStartInfo(executable, "\"" + stateFile + "\" --no-activate") {
                UseShellExecute = false, CreateNoWindow = true
            })!;
            using var controller = new SystemControlController(root);
            try {
                var timer = Stopwatch.StartNew();
                var window = IntPtr.Zero;
                while (!fixture.HasExited && timer.ElapsedMilliseconds < 10000) {
                    fixture.Refresh();
                    window = fixture.MainWindowHandle;
                    if (window != IntPtr.Zero && File.Exists(stateFile)) break;
                    await Task.Delay(50);
                }
                Assert.IsTrue(File.Exists(stateFile), "Fixture did not open");
                Assert.AreNotEqual(IntPtr.Zero, window);
                Assert.AreNotEqual(window, GetForegroundWindow(), "The test requires a background fixture");
                await controller.StartAsync(new ControlSessionOptions {
                    Executables = new[] { executable }, AllowDesktop = false, AllowForeground = false
                });
                Assert.IsTrue(controller.IsRunning, controller.LastError);
                using var activity = new BackgroundActivity((uint)controller.WorkerProcessId!.Value, (uint)fixture.Id);
                Assert.IsTrue(await activity.Started, "Could not monitor foreground and pointer");

                async Task<JObject> Target(string pattern) {
                    var observed = await controller.CallAsync("get_window_state", new JObject {
                        ["window_id"] = window.ToInt64(), ["include_screenshot"] = false
                    });
                    AssertOkay(observed);
                    var match = System.Text.RegularExpressions.Regex.Match(Text(observed), pattern);
                    Assert.IsTrue(match.Success, Text(observed));
                    return new JObject { ["window_id"] = window.ToInt64(), ["element_index"] = int.Parse(match.Groups[1].Value),
                        ["state_id"] = observed["structuredContent"]!["state_id"], ["delivery_mode"] = "background" };
                }
                JObject ReadFixture() => JObject.Parse(File.ReadAllText(stateFile));
                var increment = await Target(@"\[(\d+)\] Button.*Increment");
                increment["wait_for"] = "Count: 1";
                var counted = await controller.CallAsync("click", increment);
                AssertOkay(counted);
                Assert.AreEqual("ready", (string?)counted["structuredContent"]!["wait_status"]);
                StringAssert.Contains(Text(counted), "Count: 1");
                Assert.AreNotEqual((string?)increment["state_id"], (string?)counted["structuredContent"]!["state_id"]);
                Assert.AreEqual(1, ReadFixture().Value<int>("count"));
                var again = await Target(@"\[(\d+)\] Button.*Increment");
                again["wait_for"] = "never appears";
                var timedOut = await controller.CallAsync("click", again);
                AssertOkay(timedOut);
                Assert.AreEqual("timeout", (string?)timedOut["structuredContent"]!["wait_status"]);
                Assert.AreEqual("Completed", (string?)timedOut["structuredContent"]!["execution_state"]);
                Assert.AreEqual(false, (bool?)timedOut["structuredContent"]!["automatic_replay_allowed"]);
                StringAssert.Contains(Text(timedOut), "Count: 2");
                Assert.AreEqual(2, ReadFixture().Value<int>("count"));

                async Task<JObject> WriteText(string text, bool replace, bool submit = false) {
                    var arguments = await Target(@"\[(\d+)\] Edit.*Message");
                    arguments["text"] = text;
                    arguments["replace"] = replace;
                    arguments["submit"] = submit;
                    return await controller.CallAsync("type_text", arguments);
                }
                AssertOkay(await WriteText("原有内容", replace: false));
                Assert.AreEqual("原有内容", ReadFixture().Value<string>("text"));
                AssertOkay(await WriteText("替换成功 🚀", replace: true));
                Assert.AreEqual("替换成功 🚀", ReadFixture().Value<string>("text"));
                var denied = await WriteText("应保留原值", replace: true, submit: true);
                Assert.AreEqual("ForegroundRequired", (string?)denied["structuredContent"]?["error"]?["code"]);
                Assert.AreEqual("替换成功 🚀", ReadFixture().Value<string>("text"));
                Assert.AreEqual(0, ReadFixture().Value<int>("submissions"));
                AssertOkay(await WriteText("", replace: true));
                Assert.AreEqual("", ReadFixture().Value<string>("text"));
                // Simulate changes by another actor without changing the label, HWND or bounds.
                async Task Revise() {
                    File.WriteAllText(stateFile + ".revise", "");
                    for (var i = 0; i < 40 && File.Exists(stateFile + ".revise"); ++i) await Task.Delay(50);
                    await Task.Delay(100);
                    Assert.AreEqual("Local revision", ReadFixture().Value<string>("text"));
                }
                var stale = await Target(@"\[(\d+)\] Edit.*Message");
                await Revise();
                stale["replace"] = true;
                stale["text"] = "Outdated";
                var conflict = await controller.CallAsync("type_text", stale);
                Assert.AreEqual("ElementChanged", (string?)conflict["structuredContent"]?["error"]?["code"]);
                Assert.AreEqual("NotStarted", (string?)conflict["structuredContent"]?["execution_state"]);
                Assert.AreEqual("Local revision", ReadFixture().Value<string>("text"));
                StringAssert.Contains(Text(conflict), "Local revision");

                var toggle = await Target(@"\[(\d+)\] CheckBox.*Notify");
                AssertOkay(await controller.CallAsync("click", toggle));
                Assert.IsFalse(ReadFixture().Value<bool>("notify"));
                toggle = await Target(@"\[(\d+)\] CheckBox.*Notify");
                await Revise();
                var changed = await controller.CallAsync("click", toggle);
                Assert.AreEqual("ElementChanged", (string?)changed["structuredContent"]?["error"]?["code"]);
                Assert.IsTrue(ReadFixture().Value<bool>("notify"));

                // An app may silently normalize a write. Its actual value wins.
                File.WriteAllText(stateFile + ".trim", "");
                var normalized = await WriteText("  ticket  ", replace: false);
                Assert.AreEqual("TextNotVerified", (string?)normalized["structuredContent"]?["error"]?["code"]);
                Assert.AreEqual("Unknown", (string?)normalized["structuredContent"]?["execution_state"]);
                Assert.AreEqual(false, (bool?)normalized["structuredContent"]?["automatic_replay_allowed"]);
                Assert.AreEqual("Local revision  ticket", ReadFixture().Value<string>("text"));
                StringAssert.Contains(Text(normalized), "Local revision  ticket");
                File.Delete(stateFile + ".trim");
                // A delayed query may publish its final probe directly. Its state
                // and index must still resolve to the newly labelled button.
                async Task Rename() {
                    await Task.Delay(450);
                    File.WriteAllText(stateFile + ".rename-button", "");
                }
                var rename = Rename();
                var found = await controller.CallAsync("get_window_state", new JObject {
                    ["window_id"] = window.ToInt64(), ["query"] = "Renamed", ["include_screenshot"] = false
                });
                await rename;
                AssertOkay(found);
                var match = System.Text.RegularExpressions.Regex.Match(Text(found), @"\[(\d+)\] Button.*Renamed");
                Assert.IsTrue(match.Success, Text(found));
                AssertOkay(await controller.CallAsync("click", new JObject {
                    ["window_id"] = window.ToInt64(), ["state_id"] = found["structuredContent"]!["state_id"],
                    ["element_index"] = int.Parse(match.Groups[1].Value), ["delivery_mode"] = "background",
                    ["wait_for"] = "Count: 3"
                }));
                Assert.AreEqual(3, ReadFixture().Value<int>("count"));
                await Task.Delay(150); // Observe feedback windows posted after the action response.
                Assert.IsFalse(activity.Activated, "The fixture or control worker temporarily took the foreground");
                Assert.IsFalse(activity.PointerMovedByAutomation, "Background input injected a pointer move or changed the pointer position without mouse input");
            } finally {
                controller.Stop();
                if (!fixture.HasExited) { fixture.Kill(); fixture.WaitForExit(3000); }
            }
        }

        [TestMethod, TestCategory("ControlDesktop")]
        public async Task LaunchActivateInputAndRecoveryReturnFreshStateWithoutClientSessions()
        {
            if (Environment.GetEnvironmentVariable("YTRAY_CONTROL_INTERACTIVE") != "1") Assert.Inconclusive("Run the independent desktop fixture with -Interactive");
            var executable = Environment.GetEnvironmentVariable("YTRAY_CONTROL_FIXTURE_EXE") ?? "";
            var root = Path.Combine(Path.GetTempPath(), "ytray-simple-desktop-" + Guid.NewGuid().ToString("N"));
            Process? fixture = null; Process? secondFixture = null;
            using var controller = new SystemControlController(root);
            try {
                await controller.EnableAsync(); Assert.IsTrue(controller.IsRunning, controller.LastError);
                var configuration = controller.ConfigurationJSON;
                using var gateway = new ControlGateway(controller); gateway.Start(0);
                var endpoint = "http://127.0.0.1:" + gateway.BoundPort + "/system/mcp";
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)JObject.Parse(configuration!)["mcpServers"]!["ytray-system"]!["headers"]!["Authorization"]!);
                var rpcId = 0;
                async Task<JObject> Call(string name, JObject args) {
                    var body = new JObject { ["jsonrpc"] = "2.0", ["id"] = ++rpcId, ["method"] = "tools/call", ["params"] = new JObject { ["name"] = name, ["arguments"] = args } };
                    using var response = await http.PostAsync(endpoint, new StringContent(body.ToString(), Encoding.UTF8, "application/json"));
                    Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
                    var rpc = JObject.Parse(await response.Content.ReadAsStringAsync()); Assert.IsNull(rpc["error"], rpc.ToString());
                    return (JObject)rpc["result"]!;
                }
                var status = await Call("system_status", new JObject()); AssertOkay(status);
                Assert.AreEqual(YTray.Core.YTrayBuildInfo.BuildId, (string?)status["structuredContent"]?["build_id"]);
                Assert.AreEqual((string?)status["structuredContent"]?["build_id"], (string?)status["structuredContent"]?["worker_build_id"], "The MCP host and input worker must run the same build");
                var denied = await Call("launch_app", new JObject { ["app"] = executable });
                Assert.AreEqual("ForegroundRequired", (string?)denied["structuredContent"]?["error"]?["code"]);
                var launched = await Call("launch_app", new JObject { ["app"] = executable, ["delivery_mode"] = "foreground" });
                AssertOkay(launched);
                var state = (JObject)launched["structuredContent"]!;
                var window = state.Value<long>("window_id"); Assert.AreNotEqual(0L, window);
                Assert.IsFalse(state.Value<bool>("reused_window"));
                var item = ((JArray)state["windows"]!).Single(w => w.Value<long>("window_id") == window);
                fixture = Process.GetProcessById(item.Value<int>("pid"));
                var file = Path.Combine(Path.GetTempPath(), "ytray-launched-fixture-" + fixture.Id + ".json");
                Assert.AreEqual(window, GetForegroundWindow().ToInt64());
                AssertFresh(launched, window);
                ShowWindow(new IntPtr(window), 6);
                var reused = await Call("launch_app", new JObject { ["app"] = executable, ["delivery_mode"] = "foreground" });
                AssertOkay(reused); AssertFresh(reused, window);
                Assert.IsTrue(reused["structuredContent"]!.Value<bool>("reused_window"));
                Assert.AreEqual(1, ((JArray)reused["structuredContent"]!["windows"]!).Count);
                Assert.AreEqual(window, GetForegroundWindow().ToInt64());
                var tree = Text(reused);
                var messageRow = System.Text.RegularExpressions.Regex.Match(tree, @"\[(\d+)\] Edit.*Message"); Assert.IsTrue(messageRow.Success, tree);
                var worker = controller.WorkerProcessId;
                var typed = await Call("type_text", new JObject { ["window_id"] = window, ["element_index"] = int.Parse(messageRow.Groups[1].Value), ["text"] = "你好 YTray 🚀", ["delivery_mode"] = "foreground" });
                AssertOkay(typed); AssertFresh(typed, window);
                Assert.AreEqual("你好 YTray 🚀", JObject.Parse(File.ReadAllText(file)).Value<string>("text"));
                Assert.AreEqual(worker, controller.WorkerProcessId, "Reading the caret after typing must keep the input worker alive");
                var selected = await Call("press_key", new JObject { ["window_id"] = window, ["key"] = "ctrl+a", ["include_screenshot"] = false, ["delivery_mode"] = "foreground" });
                AssertOkay(selected);
                Assert.AreEqual("focused", (string?)selected["structuredContent"]!["focus"]?["status"], Text(selected));
                Assert.AreEqual("selected", (string?)selected["structuredContent"]!["focus"]?["selection_state"], Text(selected));
                StringAssert.Contains(Text(selected), "selected: \"你好 YTray 🚀\"");
                Assert.AreEqual(worker, controller.WorkerProcessId, "Reading the selection must keep the input worker alive");
                Assert.AreEqual("你好 YTray 🚀".Length, JObject.Parse(File.ReadAllText(file)).Value<int>("selectionLength"));
                AssertOkay(await Call("type_text", new JObject { ["window_id"] = window, ["text"] = "替换成功", ["delivery_mode"] = "foreground" }));
                Assert.AreEqual("替换成功", JObject.Parse(File.ReadAllText(file)).Value<string>("text"));
                var keyed = await Call("press_key", new JObject { ["window_id"] = window, ["key"] = "enter", ["include_screenshot"] = true, ["delivery_mode"] = "foreground" });
                AssertOkay(keyed); AssertFresh(keyed, window, image: true);
                Assert.AreEqual(1, JObject.Parse(File.ReadAllText(file)).Value<int>("submissions"));
                Assert.AreEqual(window, GetForegroundWindow().ToInt64());
                JObject Region(string boundsName) {
                    var physical = (JObject)JObject.Parse(File.ReadAllText(file))[boundsName]!;
                    var windowBounds = keyed["structuredContent"]!["window_bounds"]!;
                    var scaleX = keyed["structuredContent"]!.Value<double>("image_width") / windowBounds.Value<double>("width");
                    var scaleY = keyed["structuredContent"]!.Value<double>("image_height") / windowBounds.Value<double>("height");
                    return new JObject { ["x"] = (physical.Value<double>("x") - windowBounds.Value<double>("x")) * scaleX,
                        ["y"] = (physical.Value<double>("y") - windowBounds.Value<double>("y")) * scaleY,
                        ["width"] = physical.Value<double>("width") * scaleX, ["height"] = physical.Value<double>("height") * scaleY };
                }
                var scopedField = await Call("get_window_state", new JObject { ["window_id"] = window, ["region"] = Region("messageBounds") });
                AssertOkay(scopedField); Assert.IsFalse(((JArray)scopedField["content"]!).Any(c => (string?)c["type"] == "image"), "Region reads should not encode a screenshot by default");
                Assert.IsFalse(Text(scopedField).Contains("Increment"), Text(scopedField));
                var field = System.Text.RegularExpressions.Regex.Match(Text(scopedField), @"\[(\d+)\] Edit.*Message"); Assert.IsTrue(field.Success, Text(scopedField));
                var filled = await Call("type_text", new JObject { ["window_id"] = window, ["element_index"] = int.Parse(field.Groups[1].Value),
                    ["text"] = "组合替换 🚀", ["replace"] = true, ["submit"] = true, ["include_screenshot"] = false, ["delivery_mode"] = "foreground" });
                AssertOkay(filled); AssertFresh(filled, window, image: false);
                Assert.AreEqual("组合替换 🚀", JObject.Parse(File.ReadAllText(file)).Value<string>("text"));
                Assert.AreEqual(2, JObject.Parse(File.ReadAllText(file)).Value<int>("submissions"));
                Assert.AreEqual("YTray Control Fixture · Submitted 2", (string?)filled["structuredContent"]!["title"], "A changed caption must not retain the driver's previous title");
                Assert.IsFalse(((JArray)filled["content"]!).Any(c => (string?)c["type"] == "image"));
                Assert.IsNull(filled["structuredContent"]!["tree_markdown"], "The default context must not duplicate its tree");
                var scrolled = await Call("scroll", new JObject { ["window_id"] = window, ["direction"] = "down", ["amount"] = 3, ["include_screenshot"] = false, ["delivery_mode"] = "foreground" });
                AssertOkay(scrolled);
                Assert.IsTrue(JObject.Parse(File.ReadAllText(file)).Value<double>("scroll") > 0, "Window-centered scroll must work from a text-only observation");
                Assert.IsFalse(((JArray)scrolled["content"]!).Any(c => (string?)c["type"] == "image"));
                var rows = await Call("get_window_state", new JObject { ["window_id"] = window, ["query"] = "Fixture row", ["include_screenshot"] = false });
                AssertOkay(rows); StringAssert.Contains(Text(rows), "Fixture row");
                var scopedStatus = await Call("get_window_state", new JObject { ["window_id"] = window, ["region"] = Region("statusBounds") });
                AssertOkay(scopedStatus); StringAssert.Contains(Text(scopedStatus), "Count: 0");
                Assert.IsFalse(Text(scopedStatus).Contains("组合替换"), "Out-of-region focus/selection must not bring unrelated text into the response");
                var full = await Call("get_window_state", new JObject { ["window_id"] = window, ["detail"] = "full", ["include_screenshot"] = false });
                AssertOkay(full); StringAssert.Contains((string)full["structuredContent"]!["tree_markdown"]!, "Message");
                ShowWindow(new IntPtr(window), 6);
                var activated = await Call("activate_window", new JObject { ["window_id"] = window, ["delivery_mode"] = "foreground" });
                AssertOkay(activated); AssertFresh(activated, window); Assert.AreEqual(window, GetForegroundWindow().ToInt64());
                // End only the underlying driver context, just as a long-idle native
                // session does. The public API must repair it without a setup call.
                var beforeHeal = File.ReadAllText(file);
                await controller.CallNativeAsync("end_session", new JObject(), CancellationToken.None);
                var healed = await Call("press_key", new JObject { ["window_id"] = window, ["key"] = "enter", ["delivery_mode"] = "foreground" });
                AssertOkay(healed); AssertFresh(healed, window);
                Assert.AreEqual(3, JObject.Parse(File.ReadAllText(file)).Value<int>("submissions"), beforeHeal + "\n" + File.ReadAllText(file) + "\nForeground=" + GetForegroundWindow().ToInt64() + " target=" + window);
                Assert.AreEqual(configuration, controller.ConfigurationJSON);
                using (var driver = Process.GetProcessById(controller.WorkerProcessId!.Value)) { driver.Kill(); driver.WaitForExit(3000); }
                var reconnected = await Call("press_key", new JObject { ["window_id"] = window, ["key"] = "enter", ["delivery_mode"] = "foreground" });
                AssertOkay(reconnected); AssertFresh(reconnected, window);
                Assert.AreEqual(4, JObject.Parse(File.ReadAllText(file)).Value<int>("submissions"));
                Assert.AreEqual(configuration, controller.ConfigurationJSON);
                var second = await Call("launch_app", new JObject { ["app"] = executable, ["new_window"] = true, ["delivery_mode"] = "foreground" });
                AssertOkay(second);
                var secondWindow = second["structuredContent"]!.Value<long>("window_id");
                var secondItem = ((JArray)second["structuredContent"]!["windows"]!).Single(w => w.Value<long>("window_id") == secondWindow);
                secondFixture = Process.GetProcessById(secondItem.Value<int>("pid"));
                Assert.AreNotEqual(window, secondWindow, "Launching a second native instance must wait for its new window rather than return the previous one");
                Assert.AreNotEqual(fixture.Id, secondFixture.Id);
                Assert.AreEqual(secondWindow, GetForegroundWindow().ToInt64());
                var button = System.Text.RegularExpressions.Regex.Match(Text(second), @"\[(\d+)\] Button.*Increment");
                Assert.IsTrue(button.Success, Text(second));
                var secondFile = Path.Combine(Path.GetTempPath(), "ytray-launched-fixture-" + secondFixture.Id + ".json");
                var renameButton = secondFile + ".rename-button";
                var renamed = false;
                try {
                    File.WriteAllText(renameButton, "");
                    for (var attempt = 0; attempt < 80 && !renamed; attempt++) {
                        try { renamed = JObject.Parse(File.ReadAllText(secondFile)).Value<string>("buttonLabel") == "Renamed"; }
                        catch (Exception error) when (error is IOException or Newtonsoft.Json.JsonReaderException) { }
                        if (!renamed) await Task.Delay(25);
                    }
                } finally { File.Delete(renameButton); }
                Assert.IsTrue(renamed, "The fixture did not apply the out-of-band label change.");
                var stale = await Call("click", new JObject { ["window_id"] = secondWindow, ["element_index"] = int.Parse(button.Groups[1].Value), ["include_screenshot"] = false });
                Assert.IsTrue(stale.Value<bool>("isError"), Text(stale));
                Assert.AreEqual("ElementChanged", (string?)stale["structuredContent"]?["error"]?["code"]);
                Assert.AreEqual("NotStarted", (string?)stale["structuredContent"]?["error"]?["execution_state"]);
                Assert.AreEqual(0, JObject.Parse(File.ReadAllText(secondFile)).Value<int>("count"));
                StringAssert.Contains(Text(stale), "Renamed");
            } finally {
                controller.Stop();
                if (secondFixture != null) { if (!secondFixture.HasExited) { secondFixture.Kill(); secondFixture.WaitForExit(3000); } secondFixture.Dispose(); }
                if (fixture != null) { if (!fixture.HasExited) { fixture.Kill(); fixture.WaitForExit(3000); } fixture.Dispose(); }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }
        private static void AssertOkay(JObject result) => Assert.IsFalse(result["isError"]?.Value<bool>() == true, result.ToString());
        private static string Text(JObject result) => string.Join("\n", ((JArray)result["content"]!).Where(c => (string?)c["type"] == "text").Select(c => (string?)c["text"]));
        private static void AssertFresh(JObject result, long window, bool image = false)
        {
            var state = (JObject)result["structuredContent"]!;
            Assert.AreEqual(window, state.Value<long>("window_id")); Assert.IsTrue(Text(result).Length > 0); Assert.IsNotNull(state["windows"]);
            Assert.IsTrue(Guid.TryParseExact((string?)state["state_id"], "N", out _));
            StringAssert.Contains(Text(result), "state_id: " + state["state_id"]);
            Assert.AreEqual((string?)((JArray)state["windows"]!).Single(w => w.Value<long>("window_id") == window)["title"], (string?)state["title"]);
            StringAssert.Contains(Text(result), "Count: 0", "Native status text must survive compact formatting");
            Assert.AreEqual(image, ((JArray)result["content"]!).Any(c => (string?)c["type"] == "image"));
            foreach (var name in new[] { "session_id", "runtime_generation", "observation_id", "request_id", "deadline" }) Assert.IsNull(state[name]);
        }
        private sealed class BackgroundActivity : IDisposable
        {
            private readonly Thread _thread;
            private readonly ManualResetEventSlim _stop = new ManualResetEventSlim();
            private readonly TaskCompletionSource<bool> _started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool _activated;
            private volatile bool _pointerMoved;
            private volatile bool _injectedMove;
            private volatile bool _nonInjectedMove;
            internal Task<bool> Started => _started.Task;
            internal bool Activated => _activated;
            // Absolute-position sampling also catches motion without a mouse event on a quiet desktop.
            internal bool PointerMovedByAutomation => _injectedMove || (_pointerMoved && !_nonInjectedMove);

            internal BackgroundActivity(uint worker, uint fixture)
            {
                _thread = new Thread(() => Watch(worker, fixture)) { IsBackground = true };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }
            private void Watch(uint worker, uint fixture)
            {
                const uint foregroundEvent = 3;
                const int lowLevelMouse = 14;
                const int mouseMove = 0x0200;
                const uint injected = 1;
                WinEventCallback callback = (hook, kind, window, item, child, thread, tick) => {
                    GetWindowThreadProcessId(window, out var process);
                    if (process == worker || process == fixture) _activated = true;
                };
                MouseHookCallback mouse = (code, message, data) => {
                    if (code == 0 && message.ToInt64() == mouseMove) {
                        var movement = Marshal.PtrToStructure<LowLevelMouseEvent>(data);
                        if ((movement.Flags & injected) != 0) _injectedMove = true;
                        else _nonInjectedMove = true;
                    }
                    return CallNextHookEx(IntPtr.Zero, code, message, data);
                };
                var foregroundHook = SetWinEventHook(foregroundEvent, foregroundEvent, IntPtr.Zero, callback, 0, 0, 0);
                var mouseHook = SetWindowsHookEx(lowLevelMouse, mouse, GetModuleHandle(null), 0);
                try {
                    var hasPointer = GetCursorPos(out var initial);
                    var monitored = foregroundHook != IntPtr.Zero && mouseHook != IntPtr.Zero && hasPointer;
                    _started.SetResult(monitored);
                    if (!monitored) return;
                    do {
                        System.Windows.Forms.Application.DoEvents();
                        if (GetCursorPos(out var point) && (point.X != initial.X || point.Y != initial.Y))
                            _pointerMoved = true;
                    } while (!_stop.Wait(5));
                } finally {
                    if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
                    if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
                    GC.KeepAlive(mouse);
                    GC.KeepAlive(callback);
                }
            }
            public void Dispose()
            {
                _stop.Set();
                _thread.Join();
                _stop.Dispose();
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct LowLevelMouseEvent
        {
            internal WindowsAutomation.NativePoint Point;
            internal uint MouseData, Flags, Time;
            internal IntPtr ExtraInfo;
        }
        private delegate void WinEventCallback(IntPtr hook, uint kind, IntPtr window, int item, int child, uint thread, uint tick);
        private delegate IntPtr MouseHookCallback(int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetWindowsHookEx(int kind, MouseHookCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out WindowsAutomation.NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    }
}
