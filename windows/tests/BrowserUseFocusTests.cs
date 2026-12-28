#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core;
using YTray.Core.BrowserUse;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    [DoNotParallelize]
    public class BrowserUseFocusTests
    {
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public Task OpeningAnInstanceThroughMcpDoesNotActivateItsWindow(bool useEnvironment) => RunScenarioAsync(useEnvironment, preview: false);

        [TestMethod]
        public Task AutomaticOpenStartsDefaultBrowserOnceForConcurrentRequests() =>
            RunScenarioAsync(useEnvironment: false, preview: false, automatic: true);

        [TestMethod]
        public Task EditorSwitchUsesThePopupOnceWithoutReopeningIt() =>
            RunScenarioAsync(useEnvironment: false, preview: false, targeted: true, editorSwitch: true);

        [TestMethod]
        public Task OrdinaryMcpClientCanFindAndEditALateControlOnce() =>
            RunScenarioAsync(useEnvironment: false, preview: false, targeted: true);

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public Task BackgroundPreviewAfterVerificationDoesNotActivateItsWindow(bool useEnvironment) =>
            RunScenarioAsync(useEnvironment, preview: true);

        [TestMethod]
        public Task EmbeddedSubmissionVerifiesAndRecoversWithoutReplaying() => RunScenarioAsync(useEnvironment: false, preview: false, embedded: true);

        private static async Task RunScenarioAsync(bool useEnvironment, bool preview, bool embedded = false, bool automatic = false, bool targeted = false, bool editorSwitch = false)
        {
            var chrome = Environment.GetEnvironmentVariable("YTRAY_BROWSER_FOCUS_CHROME");
            var extension = Environment.GetEnvironmentVariable("YTRAY_BROWSER_FOCUS_EXTENSION");
            if (chrome == null || extension == null ||
                !int.TryParse(Environment.GetEnvironmentVariable("YTRAY_BROWSER_TEST_PORT"), out var port)
                || port < 1024 || port > 65535 || port == BrowserUseServer.Port)
            {
                Assert.Inconclusive("Set YTRAY_BROWSER_FOCUS_CHROME and YTRAY_BROWSER_FOCUS_EXTENSION, and build the extension with the same YTRAY_BROWSER_TEST_PORT.");
                return;
            }

            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await VerifyAsync(chrome, extension, port, useEnvironment, preview, embedded, automatic, targeted, editorSwitch);
                        finished.SetResult(true);
                    }
                    catch (Exception error) { finished.SetException(error); }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                });
                Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.AreSame(finished.Task, await Task.WhenAny(finished.Task, Task.Delay(85_000)), "Browser Use focus test timed out");
            await finished.Task;
            Assert.IsTrue(thread.Join(3000));
        }

        private static async Task VerifyAsync(string chrome, string extension, int port, bool useEnvironment, bool checkPreview, bool embedded, bool automatic, bool targeted, bool editorSwitch)
        {
            var root = Path.Combine(Path.GetTempPath(), "ytray-browser-focus-" + Guid.NewGuid().ToString("N"));
            var installed = Path.Combine(ExtensionInstaller.PluginsRoot(root), "focus-test");
            foreach (var path in Directory.EnumerateFiles(extension, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(installed, path.Substring(extension.TrimEnd(Path.DirectorySeparatorChar).Length + 1));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(path, target);
            }

            using var store = new InstanceStore(root, discoverSystemBrowsers: false, runMaintenance: false);
            var runtime = new BrowserRuntime { ExecutablePath = chrome, BrowserKind = BrowserKind.ChromeForTesting };
            store.Runtimes.Add(runtime);
            var environment = new BrowserEnvironment { Name = "Focus test", RuntimeId = runtime.Id, TimeZone = "Pacific/Auckland" };
            if (useEnvironment) store.BrowserEnvironments.Add(environment);
            store.AddPlugin(installed);
            Assert.IsNotNull(store.ManagedExtension);
            var saved = 0;
            var attempts = new ConcurrentDictionary<string, int>();
            var submitted = new ConcurrentDictionary<string, string>();
            using var origin = new ExtensionTestServer("""
                <!doctype html><title>YTray focus test</title><body style="min-height:2500px">
                <label>Note <input></label>
                <button style="width:100px;height:38px;border:0;background:#e23454"
                    onclick="document.querySelector('output').textContent = 'Saved ' + document.querySelector('input').value">Save</button>
                <output></output>
                <button onclick="document.getElementById('optimistic').textContent = 'Optimistic success'; void fetch('/verify/unavailable', {method:'POST'})">Optimistic failure</button>
                <button onclick="void fetch('/verify/save', {method:'POST'})">Submit change</button>
                <output id="optimistic"></output>
                <label>Native note <input oninput="if (event.isTrusted) document.getElementById('trusted').textContent = this.value"></label>
                <output id="trusted"></output>
                <div id="zone"></div><div id="visible">Visible events 0</div>
                <script>
                    document.querySelector('#zone').textContent = Intl.DateTimeFormat().resolvedOptions().timeZone;
                    if (location.search === '?second') document.querySelector('button').style.background = '#2255dd';
                    let visibleEvents = 0;
                    document.addEventListener('visibilitychange', () => {
                        if (!document.hidden) document.querySelector('#visible').textContent = 'Visible events ' + ++visibleEvents;
                    });
                </script>
                """, request =>
                {
                    if (request.StartsWith("POST /verify/unavailable ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("503 Service Unavailable", "");
                    if (request.StartsWith("POST /verify/save ", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref saved, 1);
                        return ExtensionTestServer.HtmlResponse("200 OK", "");
                    }
                    if (request.StartsWith("GET /verify/saved ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", Volatile.Read(ref saved) == 1
                            ? "<!doctype html><h1>Persisted change 139</h1>" : "<!doctype html><h1>Nothing saved</h1>");
                    if (embedded) return EmbeddedFixtureResponse(request, attempts, submitted);
                    if (targeted && request.StartsWith("GET /verify/group ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", """
                            <!doctype html><title>Grouped form</title>
                            <input aria-label="First"><select aria-label="Second"><option>Choose</option><option value="2">Two</option></select>
                            <a href="/verify/long" target="_blank">Open tab</a>
                            <button onclick="document.title='Changed'">Apply</button>
                            """);
                    if (targeted && request.StartsWith("GET /verify/switch ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", """
                            <!doctype html><title>First editor</title>
                            <a role="button" style="cursor:pointer" onclick="if (event.isTrusted) window.open('/verify/next?private=redacted')">使用 MD 编辑器</a>
                            <div contenteditable="true" aria-label="Body"><p><br></p></div>
                            """);
                    if (targeted && request.StartsWith("GET /verify/next?", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", """
                            <!doctype html><title>New editor</title>
                            <button>使用富文本编辑器</button><pre contenteditable="true" aria-label="Source"><br></pre>
                            """);
                    if (targeted && request.StartsWith("GET /verify/article ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", """
                            <!doctype html><title>Article</title>
                            <div contenteditable="true" aria-label="Body"><p><br></p></div>
                            <button>Restore different text</button>
                            <input type="file" aria-label="Attachment"><output>Received 0</output>
                            <script>
                              const editor = document.querySelector('div')
                              editor.onpaste = event => {
                                event.preventDefault()
                                editor.innerHTML = event.clipboardData.getData('text/html')
                              }
                              document.querySelector('button').onclick = () => { editor.textContent = 'changed' }
                              let count = 0
                              document.querySelector('input').onchange = event => {
                                count += event.target.files.length
                                event.target.value = ''
                                document.querySelector('output').textContent = 'Received ' + count
                              }
                            </script>
                            """);
                    if (targeted && request.StartsWith("GET /verify/long ", StringComparison.Ordinal))
                        return ExtensionTestServer.HtmlResponse("200 OK", """
                            <!doctype html><title>Long form</title><main></main>
                            <input aria-label="Last field"><output>Unchanged</output>
                            <script>
                            document.querySelector('main').innerHTML = '<button>Other option</button>'.repeat(430);
                            let edits = 0;
                            document.querySelector('input').oninput = e => {
                                document.querySelector('output').textContent = 'Updated ' + ++edits + ' ' + e.target.value;
                            };
                            </script>
                            """);
                    return null;
                });
            using var server = new BrowserUseServer(root, typeof(InstanceStore).Assembly.Location, port,
                enrollment: new BrowserUseEnrollment(root), store: store);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(70) };
            var config = JObject.Parse(server.ConfigurationJSON)["mcpServers"]!["ytray-browser"]!;
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)config["headers"]!["Authorization"]!);
            async Task<JObject> Call(string name, JObject arguments, string? expectedError = null)
            {
                using var content = new StringContent(new JObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                    ["params"] = new JObject { ["name"] = name, ["arguments"] = arguments },
                }.ToString(), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(server.Endpoint, content);
                response.EnsureSuccessStatusCode();
                var result = JObject.Parse(await response.Content.ReadAsStringAsync())["result"]!;
                var structured = (JObject)result["structuredContent"]!;
                if (expectedError == null)
                    Assert.IsFalse(result.Value<bool>("isError"), $"{name}: {result}; launch phase: {store.LaunchPhase}; {store.ErrorMessage}");
                else
                {
                    Assert.IsTrue(result.Value<bool>("isError"));
                    Assert.AreEqual(expectedError, structured.Value<string>("code"));
                }
                return structured;
            }

            // Check foreground transitions, including brief activation followed by a restore.
            var foregroundProcesses = new HashSet<int>();
            var activations = 0;
            ForegroundEvent callback = (_, __, window, objectId, ___, ____, _____) =>
            {
                if (objectId != 0 || window == IntPtr.Zero) return;
                YTray.Native.Win32.GetWindowThreadProcessId(window, out var process);
                foregroundProcesses.Add(process);
                if (editorSwitch && store.RunningInstances.Any(instance => instance.ProcessID == process)) activations++;
            };
            const uint foregroundEvent = 3;
            var hook = SetWinEventHook(foregroundEvent, foregroundEvent, IntPtr.Zero, callback, 0, 0, 0);
            Assert.AreNotEqual(IntPtr.Zero, hook);
            try
            {
                if (targeted)
                {
                    async Task InitializeAsync()
                    {
                        using var init = new StringContent("""
                            {"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","clientInfo":{"name":"fixture","version":"1"},"capabilities":{"elicitation":{"form":{}}}}}
                            """, Encoding.UTF8, "application/json");
                        using var response = await client.PostAsync(server.Endpoint, init);
                        client.DefaultRequestHeaders.Add("Mcp-Session-Id", response.Headers.GetValues("Mcp-Session-Id").Single());
                        using var ready = new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json");
                        using var acknowledged = await client.PostAsync(server.Endpoint, ready);
                        acknowledged.EnsureSuccessStatusCode();
                    }
                    await InitializeAsync();
                    if (editorSwitch)
                    {
                        var start = await Call("browser_open", new JObject {
                            ["url"] = origin.DirectURL + "/switch", ["background"] = false, ["wait_for"] = "使用 MD 编辑器",
                        });
                        Assert.AreEqual(0, activations);
                        var switched = await Call("browser_click", new JObject {
                            ["page_id"] = start.Value<string>("page_id"), ["draft_only"] = true,
                            ["capture_id"] = (string?)start["observation"]!["capture_id"],
                            ["node_id"] = (string?)start["observation"]!["nodes"]!.Single(n => (string?)n["label"] == "使用 MD 编辑器")["node_id"],
                        });
                        Assert.AreEqual("observed", switched.Value<string>("new_tab"));
                        Assert.IsNull(switched["observation"]);
                        Assert.IsFalse(switched.ToString().Contains("private=redacted"));
                        var follow = (JObject)switched["switch_target"]!;
                        Assert.AreEqual(switched.Value<string>("action_id"), follow.Value<string>("switch_action_id"));
                        Assert.IsNotNull(follow["group_id"]);
                        var wrongGroup = new JObject(follow) { ["group_id"] = Guid.NewGuid().ToString("D") };
                        await Call("browser_open", wrongGroup, "target_unavailable");
                        // Clients that delegate grouping to YTray omit group_id.
                        var withoutGroup = new JObject(follow) { ["background"] = false };
                        withoutGroup.Remove("group_id");
                        // A native window.open can activate Chrome. Following the
                        // resulting tab must not open or activate another window.
                        await Task.Delay(200);
                        var afterPopup = activations;
                        var next = await Call("browser_open", withoutGroup);
                        Assert.AreNotEqual(start.Value<string>("page_id"), next.Value<string>("page_id"));
                        Assert.AreEqual(start.Value<string>("group_id"), next.Value<string>("group_id"));
                        Assert.AreEqual("markdown", (string?)next["observation"]!["editor_mode"]);
                        Assert.AreEqual("source", (string?)next["observation"]!["editors"]![0]!["kind"]);
                        await Call("browser_open", follow, "target_unavailable");
                        await Task.Delay(200);
                        Assert.AreEqual(afterPopup, activations);
                        Assert.AreEqual(2, (await Call("browser_list_pages", new JObject()))["pages"]!.Count());
                        return;
                    }
                    var opened = await Call("browser_open", new JObject { ["url"] = origin.DirectURL + "/long", ["wait_for"] = "Last field" });
                    var targetPage = opened.Value<string>("page_id");
                    Assert.IsTrue(opened.Value<bool>("query_supported"));
                    var view = opened["observation"]!;
                    Assert.AreEqual("ready", (string?)view["wait_status"]);
                    Assert.IsTrue(view["nodes"]!.Any(n => (string?)n["label"] == "Last field"));
                    var query = new JObject { ["page_id"] = targetPage, ["query"] = "Last field" };
                    var match = await Call("browser_observe", new JObject(query) {
                        ["detail"] = "interactive", ["since_capture"] = view["capture_id"]!.DeepClone(),
                    });
                    Assert.IsNull(match["text"]);
                    var field = match["nodes"]!.Single();
                    Assert.AreEqual(1, match.Value<int>("matched_controls"));
                    var delta = await Call("browser_observe", new JObject(query) {
                        ["since_capture"] = match["capture_id"]!.DeepClone(),
                    });
                    // The interactive projection deliberately omits text. Only the
                    // next full snapshot may serve as a baseline for changes.
                    Assert.IsTrue(delta.Value<bool>("baseline_reset"));
                    delta = await Call("browser_observe", new JObject(query) {
                        ["since_capture"] = delta["capture_id"]!.DeepClone(),
                    });
                    Assert.IsTrue(delta["unchanged"]!.Values<string>().Contains("nodes"));
                    var applied = await Call("browser_type", new JObject {
                        ["page_id"] = targetPage, ["capture_id"] = delta["capture_id"]!.DeepClone(),
                        ["node_id"] = field["node_id"]!.DeepClone(), ["text"] = "done", ["wait_for"] = "Updated 1 done",
                    });
                    Assert.AreEqual("ready", (string?)applied["observation"]!["wait_status"]);
                    StringAssert.Contains((string?)applied["observation"]!["text"], "Updated 1 done");
                    var other = await Call("browser_open", new JObject { ["url"] = origin.DirectURL + "/group" });
                    Assert.IsTrue(Guid.TryParse(opened.Value<string>("group_id"), out _));
                    Assert.AreEqual(opened.Value<string>("group_id"), other.Value<string>("group_id"));
                    var group = new JObject { ["group_id"] = other.Value<string>("group_id") };
                    var scope = new JObject { ["page_id"] = other.Value<string>("page_id") };
                    var nodes = (JArray)other["observation"]!["nodes"]!;
                    var fill = new JObject(scope) {
                        ["capture_id"] = (string?)other["observation"]!["capture_id"],
                        ["fields"] = new JArray(
                            new JObject { ["node_id"] = (string?)nodes[0]["node_id"], ["text"] = "hello" },
                            new JObject { ["node_id"] = (string?)nodes[1]["node_id"], ["text"] = "Two" }),
                    };
                    var invalid = new JObject(fill);
                    invalid["fields"]![1]!["node_id"] = (string?)nodes[0]["node_id"];
                    await Call("browser_fill", invalid, "invalid_arguments");
                    var filled = await Call("browser_fill", fill);
                    Assert.IsTrue(filled.Value<bool>("value_checked"));
                    Assert.AreEqual(2, filled["checked_nodes"]!.Count());
                    Assert.IsTrue(filled["observation"]!["nodes"]![1]!["options"]![1]!.Value<bool>("selected"));
                    using var disconnected = await client.DeleteAsync(server.Endpoint);
                    disconnected.EnsureSuccessStatusCode();
                    client.DefaultRequestHeaders.Remove("Mcp-Session-Id");
                    await InitializeAsync();
                    var pages = (await Call("browser_list_pages", group))["pages"]!;
                    Assert.AreEqual(2, pages.Count());
                    var last = pages.Single(p => (string?)p["page_id"] == other.Value<string>("page_id"))["last_action"]!;
                    Assert.AreEqual(filled.Value<string>("action_id"), last.Value<string>("action_id"));
                    Assert.IsFalse(last.Value<bool>("automatic_replay_allowed"));
                    var refreshed = await Call("browser_observe", scope);
                    var change = await Call("browser_click", new JObject(scope) {
                        ["capture_id"] = refreshed.Value<string>("capture_id"),
                        ["node_id"] = (string?)refreshed["nodes"]![3]!["node_id"],
                    });
                    var linked = await Call("browser_click", new JObject(scope) {
                        ["capture_id"] = (string?)change["observation"]!["capture_id"],
                        ["node_id"] = (string?)change["observation"]!["nodes"]![2]!["node_id"], ["wait_for"] = "Last field",
                    });
                    Assert.AreEqual(other.Value<string>("page_id"), linked.Value<string>("page_id"));
                    Assert.AreNotEqual(other.Value<string>("page_id"), linked.Value<string>("opened_page_id"));
                    Assert.AreEqual(linked.Value<string>("opened_page_id"), (string?)linked["observation"]!["page_id"]);
                    Assert.AreEqual("ready", (string?)linked["observation"]!["wait_status"]);
                    Assert.AreEqual(3, (await Call("browser_list_pages", group))["pages"]!.Count());
                    var verify = new JObject {
                        ["action_id"] = change.Value<string>("action_id"),
                        ["readback_action_id"] = opened.Value<string>("action_id"), ["expected_text"] = "Other option",
                    };
                    await Call("browser_verify_action", verify, "readback_unavailable");
                    verify["readback_action_id"] = linked.Value<string>("action_id");
                    var checkedResult = await Call("browser_verify_action", verify);
                    Assert.AreEqual("verified", checkedResult.Value<string>("status"));
                    Assert.AreEqual(linked.Value<string>("opened_page_id"), checkedResult.Value<string>("readback_page_id"));
                    await VerifyDraftAsync(server, Call, root, origin.DirectURL + "/article",
                        client.DefaultRequestHeaders.GetValues("Mcp-Session-Id").Single());
                    Assert.IsFalse(foregroundProcesses.Contains(store.RunningInstances.Single().ProcessID));
                    return;
                }
                if (automatic)
                {
                    var opened = await Task.WhenAll(
                        Call("browser_open", new JObject { ["url"] = origin.DirectURL, ["group_name"] = "First task" }),
                        Call("browser_open", new JObject { ["url"] = origin.DirectURL + "?second", ["group_name"] = "Second task" }));
                    var defaultInstance = store.RunningInstances.Single();
                    Assert.AreEqual(runtime.Id, defaultInstance.RuntimeID);
                    Assert.AreEqual(1, opened.Count(page => page.Value<bool>("created_instance")));
                    Assert.IsTrue(opened.All(page => page.Value<string>("instance_id") == defaultInstance.Id.ToString("D")));
                    Assert.AreNotEqual(opened[0].Value<string>("page_id"), opened[1].Value<string>("page_id"));
                    Assert.IsTrue(opened.All(page => Guid.TryParse(page.Value<string>("group_id"), out _)));
                    await Task.Delay(300);
                    Assert.IsFalse(foregroundProcesses.Contains(defaultInstance.ProcessID), "Automatic open activated the browser");
                    return;
                }
                if (embedded)
                {
                    await VerifyEmbeddedSubmissionAsync(runtime.Id, origin.DirectURL, Call, attempts, submitted);
                    await Task.Delay(300);
                    Assert.IsFalse(foregroundProcesses.Contains(store.RunningInstances.Single().ProcessID), "The embedded submission activated the browser");
                    return;
                }
                var open = new JObject { ["runtime_id"] = runtime.Id, ["url"] = origin.DirectURL, ["group_name"] = "Focus test" };
                if (useEnvironment) open["environment_id"] = environment.Id;
                var first = await Call("browser_open", open);
                var instance = store.RunningInstances.Single();
                var second = await Call("browser_open", new JObject
                {
                    ["instance_id"] = instance.Id, ["url"] = origin.DirectURL + "?second", ["group_id"] = first["group_id"]!.DeepClone(),
                });
                Assert.AreEqual((string?)first["group_id"], (string?)second["group_id"]);
                Assert.IsFalse(second.Value<bool>("created_instance"));
                var pageNumber = 0;
                foreach (var page in new[] { first, second })
                {
                    pageNumber++;
                    var pageId = (string)page["page_id"]!;
                    Task<JObject> Observe() => Call("browser_observe", new JObject { ["page_id"] = pageId });
                    var state = await Observe();
                    Assert.IsFalse(((string)state["text"]!).Contains("Saved "), "Another page was modified");
                    if (useEnvironment) StringAssert.Contains((string)state["text"]!, environment.TimeZone);
                    for (var i = 0; i < 10; i++)
                    {
                        Assert.AreEqual("hidden", (string?)state["visibility"]);
                        JObject Node(string label) => new JObject
                        {
                            ["page_id"] = pageId, ["capture_id"] = state["capture_id"]!.DeepClone(),
                            ["node_id"] = ((JArray)state["nodes"]!).Single(node => (string?)node["label"] == label)["node_id"]!.DeepClone(),
                        };
                        var note = $"page-{pageNumber}-round-{i}";
                        var type = Node("Note");
                        type["text"] = note;
                        var typed = await Call("browser_type", type);
                        Assert.IsFalse(typed.Value<bool>("feedback_visible"));
                        state = (JObject)typed["observation"]!;
                        var click = await Call("browser_click", Node("Save"));
                        Assert.IsFalse(click.Value<bool>("feedback_visible"));
                        if (i == 0 && (pageNumber == 1 || checkPreview))
                        {
                            var actionId = click.Value<string>("action_id")!;
                            var verified = await Call("browser_verify_action", new JObject
                            {
                                ["action_id"] = actionId, ["expected_text"] = "Saved " + note,
                            });
                            Assert.AreEqual("verified", verified.Value<string>("status"));
                            var receipt = ((JArray)server.GetWorkflow()["activities"]!).Single(item => item.Value<string>("id") == actionId);
                            Assert.AreEqual("verified", receipt.Value<string>("state"));
                            if (checkPreview)
                            {
                                var preview = await server.PreviewActionAsync(actionId, CancellationToken.None);
                                const string jpegPrefix = "data:image/jpeg;base64,";
                                var image = preview.Value<string>("image")!;
                                StringAssert.StartsWith(image, jpegPrefix);
                                using var bytes = new MemoryStream(Convert.FromBase64String(image.Substring(jpegPrefix.Length)));
                                using var bitmap = new System.Drawing.Bitmap(bytes);
                                var bounds = (JObject)preview["bounds"]!;
                                var x = (int)((bounds.Value<double>("x") + bounds.Value<double>("width") / 4) * bitmap.Width);
                                var y = (int)((bounds.Value<double>("y") + bounds.Value<double>("height") / 2) * bitmap.Height);
                                var pixel = bitmap.GetPixel(x, y);
                                var matchesTarget = pageNumber == 1
                                    ? pixel.R > 180 && pixel.G < 115 && pixel.B < 130
                                    : pixel.B > 150 && pixel.R < 100 && pixel.G < 130;
                                Assert.IsTrue(matchesTarget, $"Preview {pageNumber} does not show its Save button at ({x}, {y}): {pixel}");

                                // Moving the button beyond the viewport makes the old preview unavailable.
                                await Call("browser_scroll", new JObject { ["page_id"] = pageId, ["delta_y"] = 2500 });
                                var unavailable = await Assert.ThrowsExactlyAsync<BrowserUseException>(
                                    () => server.PreviewActionAsync(actionId, CancellationToken.None));
                                Assert.AreEqual("preview_stale", unavailable.Code);
                                receipt = ((JArray)server.GetWorkflow()["activities"]!).Single(item => item.Value<string>("id") == actionId);
                                Assert.AreEqual("verified", receipt.Value<string>("state"));

                                state = await Observe();
                                Assert.AreEqual("hidden", (string?)state["visibility"]);
                                StringAssert.Contains((string)state["text"]!, "Visible events 0");
                                StringAssert.Contains((string)state["text"]!, "Saved " + note);
                                break;
                            }
                        }
                        var scrolled = await Call("browser_scroll", new JObject { ["page_id"] = pageId, ["delta_y"] = 75 });
                        state = (JObject)scrolled["observation"]!;
                        StringAssert.Contains((string)state["text"]!, "Saved " + note);
                    }
                }
                if (checkPreview)
                {
                    await Task.Delay(400);
                    Assert.IsFalse(foregroundProcesses.Contains(instance.ProcessID), "The preview unexpectedly activated the browser");
                    return;
                }
                var source = new JObject { ["page_id"] = first["page_id"]!.DeepClone() };
                var current = await Call("browser_observe", source);
                JObject Target(string label) => new JObject(source)
                {
                    ["capture_id"] = current["capture_id"]!.DeepClone(),
                    ["node_id"] = ((JArray)current["nodes"]!).Single(node => (string?)node["label"] == label)["node_id"]!.DeepClone(),
                };
                var optimistic = await Call("browser_click", Target("Optimistic failure"));
                var failure = await Call("browser_verify_action", new JObject
                {
                    ["action_id"] = optimistic["action_id"]!.DeepClone(), ["expected_text"] = "Optimistic success",
                    ["expected_request"] = new JObject { ["method"] = "POST", ["path"] = "/verify/unavailable" },
                }, "verification_failed");
                Assert.AreEqual("failed", failure.Value<string>("status"));
                Assert.AreEqual(503, failure.Value<int>("http_status"));
                Assert.IsTrue(failure.Value<bool>("dom_changed"));
                Assert.IsTrue(failure.Value<bool>("requires_observation"));
                await Call("browser_click", new JObject(source) {
                    ["capture_id"] = optimistic["observation"]!["capture_id"]!.DeepClone(),
                    ["node_id"] = "n1",
                }, "stale_node");
                current = await Call("browser_observe", source);
                var write = await Call("browser_click", Target("Submit change"));
                var written = await Call("browser_verify_action", new JObject
                {
                    ["action_id"] = write["action_id"]!.DeepClone(), ["expected_text"] = "Persisted change 139",
                    ["expected_request"] = new JObject { ["method"] = "POST", ["path"] = "/verify/save" },
                });
                Assert.AreEqual("observed", written.Value<string>("status"));
                Assert.IsTrue(written.Value<bool>("requires_observation"));
                Assert.IsFalse(written.Value<bool>("dom_changed"));
                var readback = await Call("browser_open", new JObject
                {
                    ["instance_id"] = instance.Id, ["url"] = origin.DirectURL + "/saved", ["group_id"] = first["group_id"]!.DeepClone(),
                });
                var completed = await Call("browser_verify_action", new JObject
                {
                    ["action_id"] = write["action_id"]!.DeepClone(), ["expected_text"] = "Persisted change 139",
                    ["readback_action_id"] = readback["action_id"]!.DeepClone(),
                });
                Assert.AreEqual("verified", completed.Value<string>("status"));
                current = await Call("browser_observe", source);

                async Task NativeType(string text)
                {
                    var input = Target("Native note");
                    input["text"] = text;
                    input["input_method"] = "native";
                    var typed = await Call("browser_type", input);
                    Assert.AreEqual("native", typed.Value<string>("input_method"));
                    Assert.IsTrue(typed.Value<bool>("value_checked"));
                    current = (JObject)typed["observation"]!;
                    Assert.AreEqual("hidden", current.Value<string>("visibility"));
                    StringAssert.Contains(current.Value<string>("text")!, text);
                }
                await NativeType("Windows 后台输入 ✓");
                var window = store.ResolveBrowserUseWindow(instance.Id);
                Assert.AreNotEqual(IntPtr.Zero, window);
                const int showMinimizedWithoutActivation = 7;
                YTray.Native.Win32.ShowWindowAsync(window, showMinimizedWithoutActivation);
                for (var attempt = 0; attempt < 30 && !YTray.Native.WindowsApplicationControl.IsMinimized(window); attempt++)
                    await Task.Delay(50);
                Assert.IsTrue(YTray.Native.WindowsApplicationControl.IsMinimized(window));
                await NativeType("Windows 最小化输入 ✓");
                Assert.IsTrue(YTray.Native.WindowsApplicationControl.IsMinimized(window));

                var handoff = await Call("browser_request_handoff", new JObject
                {
                    ["page_id"] = first["page_id"]!.DeepClone(), ["reason"] = "sign_in",
                });
                Assert.AreEqual("waiting_for_user", handoff.Value<string>("state"));
                var id = handoff.Value<string>("handoff_id")!;
                var waiting = Call("browser_wait_handoff", new JObject { ["handoff_id"] = id });
                var secondPage = new JObject { ["page_id"] = second["page_id"]!.DeepClone() };
                await Call("browser_observe", secondPage, "handoff_required");
                await Call("browser_open", new JObject
                {
                    ["instance_id"] = instance.Id, ["url"] = origin.DirectURL, ["group_id"] = first["group_id"]!.DeepClone(),
                }, "handoff_required");
                var separate = await Call("browser_open", new JObject
                {
                    ["instance_id"] = instance.Id, ["url"] = origin.DirectURL + "?other-group", ["group_name"] = "Independent",
                });
                await Call("browser_observe", new JObject { ["page_id"] = separate["page_id"]!.DeepClone() });
                await server.ResumeHandoffAsync(id, CancellationToken.None);
                Assert.AreEqual("resumed", (await waiting).Value<string>("status"));
                var scroll = new JObject(secondPage) { ["delta_y"] = -75 };
                await Call("browser_scroll", scroll, "stale_node");
                await Call("browser_observe", secondPage);
                await Call("browser_scroll", scroll);
                await Task.Delay(400);
                Assert.IsFalse(foregroundProcesses.Contains(instance.ProcessID), "The browser unexpectedly received foreground activation");
            }
            finally
            {
                UnhookWinEvent(hook);
                GC.KeepAlive(callback);
                foreach (var instance in store.RunningInstances.ToArray()) await store.StopAsync(instance);
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }

        private static async Task VerifyDraftAsync(BrowserUseServer server, InvokeBrowserTool call, string root, string url, string session)
        {
            using var mcp = new BrowserUseTests.McpClient(server);
            var path = Path.Combine(root, "fixture.txt");
            File.WriteAllText(path, "local fixture");
            foreach (var changed in new[] { true, false })
            {
                var opened = await call("browser_open", new JObject { ["url"] = url, ["wait_for"] = "Attachment" });
                var scope = new JObject { ["page_id"] = opened.Value<string>("page_id") };
                var view = await call("browser_observe", new JObject(scope) { ["detail"] = "editor" });
                JObject Target(string label) => new JObject(scope) {
                    ["capture_id"] = view.Value<string>("capture_id"),
                    ["node_id"] = view["nodes"]!.Single(n => n.Value<string>("label") == label).Value<string>("node_id"),
                };
                var request = mcp.Call(81, "browser_request_files", new JObject(scope) {
                    ["capture_id"] = view.Value<string>("capture_id"), ["paths"] = new JArray(path),
                });
                using var stream = await mcp.Post(request, session, true);
                Assert.AreEqual("text/event-stream", stream.Content.Headers.ContentType.MediaType);
                using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(), Encoding.UTF8);
                var prompt = await mcp.ReadEvent(reader);
                Assert.AreEqual("elicitation/create", prompt.Value<string>("method"));
                var description = prompt["params"]!["requestedSchema"]!.Value<string>("description")!;
                StringAssert.StartsWith(description, new Uri(url).GetLeftPart(UriPartial.Authority) + "\n" + path + "\n");
                using var answer = await mcp.Post(new JObject {
                    ["jsonrpc"] = "2.0", ["id"] = prompt["id"]!.DeepClone(),
                    ["result"] = new JObject { ["action"] = "accept", ["content"] = new JObject { ["file_access"] = "允许本次共享" } },
                }, session);
                answer.EnsureSuccessStatusCode();
                var prepared = (await mcp.ReadEvent(reader))["result"]!["structuredContent"]!;
                Assert.AreEqual("prepared", prepared.Value<string>("status"));
                var write = Target("Body");
                write["empty_only"] = true;
                write["text"] = "## Section\n\n**First paragraph**";
                write["format"] = "markdown";
                var paste = await call("browser_type", write);
                Assert.AreEqual("dispatched", paste.Value<string>("status"));
                view = await call("browser_observe", new JObject(scope) { ["detail"] = "editor" });
                var formatting = view["editors"]!.Single()["formatting"]!;
                Assert.AreEqual(1, formatting.Value<int>("h2"));
                Assert.AreEqual(1, formatting.Value<int>("strong"));
                if (changed)
                {
                    await call("browser_click", Target("Restore different text"));
                    view = await call("browser_observe", new JObject(scope) { ["detail"] = "editor" });
                    Assert.IsTrue(view["editors"]!.Single().Value<bool>("changed_since_input"));
                }
                var upload = Target("Attachment");
                upload["file_ids"] = new JArray(prepared["files"]!.Single()["file_id"]!.DeepClone());
                var result = await call("browser_set_files", upload, changed ? "editor_changed" : null);
                if (!changed)
                {
                    Assert.AreEqual("cleared", result.Value<string>("input_state"));
                    Assert.AreEqual(false, result.Value<bool?>("automatic_replay_allowed"));
                }
                var final = await call("browser_observe", scope);
                StringAssert.Contains(final.Value<string>("text"), changed ? "Received 0" : "Received 1");
            }
        }

        private delegate Task<JObject> InvokeBrowserTool(string name, JObject args, string? expectedError = null);

        private static async Task VerifyEmbeddedSubmissionAsync(Guid runtimeId, string home, InvokeBrowserTool call,
            ConcurrentDictionary<string, int> attempts, ConcurrentDictionary<string, string> submitted)
        {
            JObject? group = null;
            foreach (var scenario in new[] { "saved", "unavailable", "disconnected" })
            {
                var page = await call("browser_open", group == null
                    ? new JObject { ["runtime_id"] = runtimeId, ["url"] = home + "/embedded/" + scenario, ["group_name"] = "Application" }
                    : new JObject(group) { ["url"] = home + "/embedded/" + scenario });
                group ??= new JObject { ["instance_id"] = page["instance_id"]!.DeepClone(), ["group_id"] = page["group_id"]!.DeepClone() };
                var pageId = (string)page["page_id"]!;
                var shell = await call("browser_observe", new JObject { ["page_id"] = pageId });
                var frameId = ((JArray)shell["frames"]!).Single().Value<int>("frame_id");
                Task<JObject> ObserveForm() => call("browser_observe", new JObject { ["page_id"] = pageId, ["frame_id"] = frameId });
                var state = await ObserveForm();
                Assert.AreEqual(frameId, state.Value<int>("frame_id"));
                Assert.AreEqual("hidden", state.Value<string>("visibility"));
                JObject Target(string label) => new JObject
                {
                    ["page_id"] = pageId, ["capture_id"] = state["capture_id"]!.DeepClone(),
                    ["node_id"] = ((JArray)state["nodes"]!).Single(node => node.Value<string>("label") == label)["node_id"]!.DeepClone(),
                };

                var applicant = "测试申请者 " + scenario;
                var typed = await call("browser_type", new JObject(Target("Applicant")) { ["text"] = applicant });
                state = (JObject)typed["observation"]!;
                Assert.AreEqual(frameId, state.Value<int>("frame_id"));
                var prepare = Target("Prepare application");
                await call("browser_click", prepare);
                await call("browser_click", prepare, "stale_node");
                state = await ObserveForm();
                var path = "/verify/submit/" + scenario;
                var receipt = await call("browser_click", new JObject(Target("Confirm application"))
                {
                    ["expect"] = new JObject
                    {
                        ["expected_text"] = "Application queued",
                        ["require_readback"] = true,
                        ["expected_request"] = new JObject { ["method"] = "POST", ["path"] = path },
                    },
                }, scenario == "unavailable" ? "verification_failed" : scenario == "disconnected" ? "verification_unconfirmed" : null);
                var actionId = receipt.Value<string>("action_id");
                Assert.IsTrue(BrowserUseTools.IsReferenceId(actionId));
                Assert.AreEqual(1, attempts[scenario], "The submit click was repeated");
                if (scenario == "unavailable")
                {
                    Assert.AreEqual("failed", receipt.Value<string>("status"));
                    Assert.AreEqual(503, receipt.Value<int>("http_status"));
                    Assert.IsFalse(submitted.ContainsKey(scenario));
                    continue;
                }

                Assert.AreEqual(scenario == "saved" ? "observed" : "unverified", receipt.Value<string>("status"));
                var confirmation = await call("browser_open", new JObject(group) { ["url"] = home + "/result/" + scenario });
                var verified = await call("browser_verify_action", new JObject
                {
                    ["action_id"] = actionId, ["expected_text"] = "Record APP-" + scenario + " · " + applicant,
                    ["readback_action_id"] = confirmation["action_id"]!.DeepClone(),
                });
                Assert.AreEqual("verified", verified.Value<string>("status"));
                Assert.AreEqual(1, attempts[scenario]);
            }
        }

        private static string? EmbeddedFixtureResponse(string request, ConcurrentDictionary<string, int> attempts,
            ConcurrentDictionary<string, string> submitted)
        {
            var parts = request.Split(' ');
            if (parts.Length < 2 || !Uri.TryCreate("http://127.0.0.1" + parts[1], UriKind.Absolute, out var url)) return null;
            var path = url.AbsolutePath.Split('/');
            if (path.Length != 4 || path[1] != "verify" || path[3] is not ("saved" or "unavailable" or "disconnected")) return null;
            var scenario = path[3];
            return path[2] switch
            {
                "embedded" => ExtensionTestServer.HtmlResponse("200 OK", $"""<!doctype html><title>Application</title><iframe src="/verify/form/{scenario}" width="520" height="330"></iframe>"""),
                "form" => ExtensionTestServer.HtmlResponse("200 OK", $$"""
                    <!doctype html><title>Embedded application</title>
                    <label>Applicant <input required></label>
                    <button id="prepare">Prepare application</button>
                    <dialog><button id="confirm">Confirm application</button></dialog>
                    <output></output>
                    <script>
                      const prepare = document.querySelector('#prepare');
                      const confirm = document.querySelector('#confirm');
                      const dialog = document.querySelector('dialog');
                      prepare.onclick = () => {
                        prepare.replaceWith(prepare.cloneNode(true));
                        confirm.disabled = true;
                        dialog.showModal();
                        setTimeout(() => { confirm.disabled = false; }, 250);
                      };
                      confirm.onclick = () => {
                        const input = document.querySelector('input');
                        if (!input.validity.valid) return;
                        dialog.close();
                        document.querySelector('output').textContent = 'Application queued';
                        void fetch('/verify/submit/{{scenario}}?applicant=' + encodeURIComponent(input.value), {method:'POST'}).catch(() => {});
                      };
                    </script>
                    """),
                "submit" when parts[0] == "POST" => Submit(),
                "result" => ExtensionTestServer.HtmlResponse("200 OK", submitted.TryGetValue(scenario, out var applicant)
                    ? "<!doctype html><h1>Record APP-" + scenario + " · " + System.Net.WebUtility.HtmlEncode(applicant) + "</h1>"
                    : "<!doctype html><h1>No record</h1>"),
                _ => null,
            };

            string Submit()
            {
                attempts.AddOrUpdate(scenario, 1, (_, count) => count + 1);
                if (scenario == "unavailable") return ExtensionTestServer.HtmlResponse("503 Service Unavailable", "");
                submitted[scenario] = Uri.UnescapeDataString(url.Query.Substring("?applicant=".Length));
                return scenario == "disconnected" ? "" : ExtensionTestServer.HtmlResponse("200 OK", "");
            }
        }

        private delegate void ForegroundEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint timestamp);
        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, ForegroundEvent callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);
    }
}
