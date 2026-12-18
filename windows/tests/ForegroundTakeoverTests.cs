#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;
using YTray.Native;

namespace YTray.Tests
{
    [TestClass]
    public class ForegroundTakeoverTests
    {
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out WindowsAutomation.NativePoint point);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

        [TestMethod, TestCategory("ControlDesktop")]
        public async Task TakeoverPreservesPointerAndStopsUnsentClicksTextAndSubmit()
        {
            if (Environment.GetEnvironmentVariable("YTRAY_CONTROL_INTERACTIVE") != "1")
                Assert.Inconclusive("Run the independent desktop fixture with -Interactive");
            var executable = Environment.GetEnvironmentVariable("YTRAY_CONTROL_FIXTURE_EXE")!;
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-takeover-" + Guid.NewGuid().ToString("N"))).FullName;
            var file = Path.Combine(root, "state.json");
            using var fixture = Process.Start(new ProcessStartInfo(executable, "\"" + file + "\" --takeover") { UseShellExecute = false })!;
            using var controller = new SystemControlController(root);
            Assert.IsTrue(GetCursorPos(out var original));
            var window = IntPtr.Zero;
            int x = 0, y = 0;
            try {
                for (int i = 0; i < 200; i++) {
                    fixture.Refresh();
                    window = fixture.MainWindowHandle;
                    if (window != IntPtr.Zero && File.Exists(file)) break;
                    await Task.Delay(50);
                }
                Assert.AreNotEqual(IntPtr.Zero, window);
                await controller.EnableAsync();
                using var gateway = new ControlGateway(controller);
                gateway.Start(0);
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)JObject.Parse(controller.ConfigurationJSON!)["mcpServers"]!["ytray-system"]!["headers"]!["Authorization"]!);
                int id = 0;
                async Task<JObject> Call(string name, JObject args) {
                    args["window_id"] = window.ToInt64();
                    if (name != "drag") args["include_screenshot"] ??= false;
                    var body = new JObject { ["id"] = ++id, ["jsonrpc"] = "2.0", ["method"] = "tools/call",
                        ["params"] = new JObject { ["name"] = name, ["arguments"] = args } };
                    using var response = await http.PostAsync("http://127.0.0.1:" + gateway.BoundPort + "/system/mcp",
                        new StringContent(body.ToString(), Encoding.UTF8, "application/json"));
                    response.EnsureSuccessStatusCode();
                    return (JObject)JObject.Parse(await response.Content.ReadAsStringAsync())["result"]!;
                }
                var active = await Call("activate_window", new JObject { ["delivery_mode"] = "foreground" });
                Assert.IsFalse(active.Value<bool>("isError"));
                var bounds = JObject.Parse(File.ReadAllText(file))["statusBounds"]!;
                x = (int)bounds.Value<double>("x");
                y = (int)bounds.Value<double>("y") + 6;
                var observed = await Call("get_window_state", new JObject { ["include_screenshot"] = true });
                var viewState = observed["structuredContent"]!;
                var rect = viewState["window_bounds"]!;
                double Scale(int value, string axis, string length) => (value - rect.Value<int>(axis))
                    * (double)viewState.Value<int>("image_" + length) / rect.Value<int>(length);
                var left = (int)Scale(x, "x", "width");
                var top = (int)Scale(y - 4, "y", "height");
                var cropped = await Call("get_window_state", new JObject {
                    ["include_screenshot"] = true, ["crop_screenshot"] = true,
                    ["region"] = new JObject { ["x"] = left, ["y"] = top, ["width"] = 120, ["height"] = 12 }
                });
                var area = cropped["structuredContent"]!;
                Assert.AreEqual("window_region_pixels", (string?)area["coordinate_space"]);
                Assert.AreEqual(120, area.Value<int>("image_width"));
                Assert.AreEqual(12, area.Value<int>("image_height"));
                var drag = await Call("drag", new JObject {
                    ["state_id"] = area["state_id"], ["delivery_mode"] = "foreground",
                    ["from_x"] = Scale(x + 10, "x", "width") - left, ["from_y"] = Scale(y, "y", "height") - top,
                    ["to_x"] = Scale(x + 110, "x", "width") - left, ["to_y"] = Scale(y, "y", "height") - top
                });
                Assert.IsTrue(GetCursorPos(out var position));
                Assert.IsFalse(drag.Value<bool>("isError"), (string?)drag["structuredContent"]?["error"]?["code"]);
                Assert.AreEqual(x + 60, position.X);
                Assert.AreEqual(y, position.Y);
                foreach (var click in new[] { true, false }) {
                    var view = await Call("get_window_state", new JObject());
                    var text = (string)view["content"]![0]!["text"]!;
                    var match = Regex.Match(text, click ? @"\[(\d+)\] Button.*Increment" : @"\[(\d+)\] Edit.*Message");
                    Assert.IsTrue(match.Success);
                    var args = new JObject { ["state_id"] = view["structuredContent"]!["state_id"],
                        ["element_index"] = int.Parse(match.Groups[1].Value), ["delivery_mode"] = "foreground" };
                    if (click) args["count"] = 2;
                    else { args["text"] = new string('z', 320); args["submit"] = true; }
                    Assert.AreEqual(window, GetForegroundWindow());
                    var result = await Call(click ? "click" : "type_text", args);
                    await Task.Delay(350);
                    var state = JObject.Parse(File.ReadAllText(file));
                    var error = result["structuredContent"]?["error"];
                    Assert.IsTrue(GetCursorPos(out var cursor));
                    Assert.AreEqual(x + (click ? 20 : 40), cursor.X, "The user's new pointer position must survive.");
                    Assert.AreEqual(y, cursor.Y);
                    Assert.IsTrue(result.Value<bool>("isError"));
                    Assert.AreEqual("UserIntervened", (string?)error?["code"]);
                    Assert.AreEqual("Unknown", (string?)error?["execution_state"]);
                    Assert.AreEqual(1, state.Value<int>("count"), "Only the first click should reach the window.");
                    Assert.AreEqual(0, state.Value<int>("submissions"));
                    if (!click) {
                        var length = state.Value<string>("text")!.Length;
                        Assert.IsTrue(length > 0 && length < 320);
                        Assert.AreEqual(true, (bool?)error?["text_sent"]);
                    }
                }
            } finally {
                if (GetForegroundWindow() == window && GetCursorPos(out var current) &&
                    current.Y == y && (current.X == x + 20 || current.X == x + 40 || current.X == x + 60)) SetCursorPos(original.X, original.Y);
                controller.Stop();
                if (!fixture.HasExited) { fixture.Kill(); fixture.WaitForExit(3000); }
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
    }
}
