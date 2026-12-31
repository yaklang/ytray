#nullable enable
using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YTray.Core.BrowserUse;

namespace YTray.Tests
{
    [TestClass]
    [DoNotParallelize]
    public class BrowserUseTests
    {
        private sealed class FrameStream : MemoryStream
        {
            internal int Writes;
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellation)
            {
                Writes++;
                return base.WriteAsync(buffer, offset, count, cancellation);
            }
        }

        [TestMethod]
        public async Task NativeFramesWritePrefixAndUtf8BodyTogether()
        {
            using var stream = new FrameStream();
            var first = new JObject { ["text"] = "一行📝" };
            var second = new JObject { ["text"] = new string('x', 16384) };
            await BrowserUseWire.WriteAsync(stream, first, CancellationToken.None);
            Assert.AreEqual(1, stream.Writes);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(first.ToString(Formatting.None)), BitConverter.ToInt32(stream.ToArray(), 0));
            await BrowserUseWire.WriteAsync(stream, second, CancellationToken.None);
            var oversized = new JObject { ["text"] = new string('中', 100000) };
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                BrowserUseWire.WriteAsync(stream, oversized, CancellationToken.None));
            Assert.AreEqual(2, stream.Writes);
            stream.Position = 0;
            Assert.IsTrue(JToken.DeepEquals(first, await BrowserUseWire.ReadAsync(stream, CancellationToken.None)));
            Assert.IsTrue(JToken.DeepEquals(second, await BrowserUseWire.ReadAsync(stream, CancellationToken.None)));
            Assert.AreEqual(stream.Length, stream.Position);
        }

        [TestMethod]
        public async Task DefaultGroupsSeparateSitesAndPreserveManualGroups()
        {
            var client = new BrowserUseClient();
            var instance = Guid.NewGuid().ToString();
            Task<JObject> Open(JObject input)
            {
                if (input.Value<string>("url") == "https://mp.toutiao.com/profile")
                    Assert.AreEqual(instance, input.Value<string>("instance_id"));
                input["instance_id"] = instance;
                input["group_id"] ??= Guid.NewGuid().ToString();
                return Task.FromResult(input);
            }
            Task<JObject> Visit(string url) => client.OpenAsync(new JObject { ["url"] = url }, Open, default);
            var first = await Visit("https://mp.csdn.net/console?from=editor");
            var second = await Visit("https://mp.toutiao.com/profile");
            Assert.AreEqual("YTray · mp.csdn.net", first.Value<string>("group_name"));
            Assert.AreEqual("YTray · mp.toutiao.com", second.Value<string>("group_name"));
            Assert.AreNotEqual(first.Value<string>("group_id"), second.Value<string>("group_id"));
            var manual = await client.OpenAsync(new JObject {
                ["url"] = "https://editor.csdn.net/md", ["group_name"] = "Review"
            }, Open, default);
            Assert.AreEqual("Review", manual.Value<string>("group_name"));
            var editor = await Visit("https://editor.csdn.net/md");
            Assert.IsNull(manual["automatic_groups"]);
            var candidates = (JArray)editor["automatic_groups"]!;
            CollectionAssert.AreEquivalent(new[] { first.Value<string>("group_id"), second.Value<string>("group_id") },
                candidates.ToObject<string[]>()!);
            var another = await client.OpenAsync(new JObject { ["url"] = "https://new.example.org", ["task_id"] = "another" }, Open, default);
            Assert.AreEqual(0, ((JArray)another["automatic_groups"]!).Count);
            var other = await Visit("https://notcsdn.net/private/title?draft=1");
            Assert.AreEqual("YTray · notcsdn.net", other.Value<string>("group_name"));
        }

        [TestMethod]
        public async Task DefaultGroupsBelongToOneSessionAndTask()
        {
            var sessions = new BrowserUseElicitation();
            var id = sessions.OpenSession(new JObject(), "2025-11-25")!;
            var client = sessions.TouchSession(id)!;
            Assert.IsNull(sessions.TryBegin(id, "text/event-stream", null));
            var instance = Guid.NewGuid().ToString();
            var created = 0;
            async Task<JObject> Open(JObject input)
            {
                await Task.Yield();
                Assert.IsNull(input["task_id"]);
                if (input["group_id"] == null)
                {
                    Assert.AreEqual("YTray · example.test", input.Value<string>("group_name"));
                    created++;
                }
                return new JObject { ["instance_id"] = instance, ["group_id"] = (string?)input["group_id"] ?? Guid.NewGuid().ToString() };
            }
            var a = new JObject { ["task_id"] = "one", ["url"] = "https://example.test/write" };
            var pair = await Task.WhenAll(client.OpenAsync(a, Open, default), client.OpenAsync(a, Open, default));
            Assert.AreEqual(1, created);
            Assert.AreEqual(pair[0].Value<string>("group_id"), pair[1].Value<string>("group_id"));
            await client.OpenAsync(new JObject { ["task_id"] = "two", ["url"] = "https://example.test/write" }, Open, default);
            await new BrowserUseClient().OpenAsync(a, Open, default);
            Assert.AreEqual(3, created);
            sessions.CloseSession(id);
            Assert.IsNull(sessions.TouchSession(id));
        }

        [TestMethod]
        public void ChangesRequireTheLastCaptureInThisSession()
        {
            var client = new BrowserUseClient();
            var view = new JObject { ["page_id"] = "p1", ["capture_id"] = "p1c1", ["text"] = "old", ["nodes"] = new JArray("ok") };
            client.Project(view, "full", null);
            var next = new JObject(view) { ["text"] = "new", ["capture_id"] = "p1c2" };
            client.Project(next, "changes", "p1c1");
            Assert.AreEqual("new", (string?)next["text"]);
            Assert.IsNull(next["nodes"]);
            Assert.AreEqual("nodes", (string?)next["unchanged"]![0]);
            client.Project(view, "changes", "p1c1");
            Assert.IsTrue(view.Value<bool>("baseline_reset"));
            new BrowserUseClient().Project(view, "changes", "p1c1");
            Assert.IsTrue(view.Value<bool>("baseline_reset"));
            client.Project(view, "summary", null);
            Assert.IsNull(view["nodes"]);
        }

        [TestMethod]
        public void SerializedObservationKeepsAnIndependentFullBaseline()
        {
            var client = new BrowserUseClient();
            JObject View(string capture) => new JObject
            {
                ["page_id"] = "p1", ["capture_id"] = capture, ["document_scope"] = "doc",
                ["text"] = "一行\n\"quote\" 📝", ["nodes"] = new JArray(new JObject { ["label"] = "\"},\"injected\":true" }),
            };
            var full = View("a");
            client.Project(full, "full", null, takeOwnership: true);
            var result = BrowserUseTools.Result(full, serializeObservation: true);
            Assert.IsNull(full.Parent);
            var wire = JObject.Parse(result.ToString(Formatting.None));
            Assert.IsTrue(JToken.DeepEquals(full, wire["structuredContent"]));
            Assert.IsTrue(JToken.DeepEquals(full, JObject.Parse((string)wire["content"]![0]!["text"]!)));
            Assert.IsNull(full["document_scope"]);

            foreach (var detail in new[] { "delta", "changes" })
            {
                var next = View("b");
                client.Project(next, detail, detail == "delta" ? "a" : "b", takeOwnership: true);
                Assert.IsNull(next["nodes"]);
                Assert.AreEqual(2, next["unchanged"]!.Count());
            }
            foreach (var detail in new[] { "summary", "interactive" })
            {
                client.Project(View("c"), detail, null, takeOwnership: true);
                var next = View("d");
                client.Project(next, "delta", "c", takeOwnership: true);
                Assert.IsTrue(next.Value<bool>("baseline_reset"));
                Assert.IsNotNull(next["nodes"]);
            }
        }

        [TestMethod]
        public void DeltaPreservesOrderAndRejectsIncompatibleBaselines()
        {
            var client = new BrowserUseClient();
            JObject View(string id, string page = "p", string document = "doc") => new JObject {
                ["capture_id"] = id, ["page_id"] = page, ["frame_id"] = 0, ["document_scope"] = document,
                ["url"] = "https://example.test/", ["nodes"] = new JArray(Enumerable.Range(0, 10).Select(i =>
                    new JObject { ["label"] = "Same", ["context"] = i, ["node_id"] = "n" + i }))
            };
            client.Project(View("a"), "full", null);
            client.Project(View("other", "p2"), "full", null);
            var sparse = View("b");
            var nodes = (JArray)sparse["nodes"]!;
            nodes[0]!["context"] = 1;
            nodes[1]!["context"] = 0;
            nodes.RemoveAt(9);
            client.Project(sparse, "delta", "a");
            Assert.IsNull(sparse["document_scope"]);
            Assert.IsNull(sparse["nodes"]);
            Assert.AreEqual(9, (int)sparse["node_patch"]!["length"]!);
            CollectionAssert.AreEqual(new[] { "0", "1" }, ((JObject)sparse["node_patch"]!["replace"]!).Properties().Select(p => p.Name).ToArray());
            var legacy = View("c");
            client.Project(legacy, "changes", "b");
            Assert.IsNotNull(legacy["nodes"]);
            var cut = View("d");
            cut["truncated"] = true;
            cut["nodes"]![0]!["context"] = 5;
            client.Project(cut, "delta", "c");
            Assert.IsNotNull(cut["nodes"]);
            var reload = View("e", document: "new");
            client.Project(reload, "delta", "d");
            Assert.IsTrue(reload.Value<bool>("baseline_reset"));
            var query = View("f", document: "new");
            client.Project(query, "delta", "e", "query:Same");
            Assert.IsTrue(query.Value<bool>("baseline_reset"));
            for (int i = 0; i < 4; i++) client.Project(View("g", "tab" + i), "full", null);
            var expired = View("h", document: "new");
            client.Project(expired, "delta", "f", "query:Same");
            Assert.IsTrue(expired.Value<bool>("baseline_reset"));
        }

        [TestMethod]
        public void LimitedToolInventoriesIncludeBrowserDiscovery()
        {
            CollectionAssert.AreEqual(new[] { "browser_open", "browser_list_pages", "browser_list_instances", "browser_observe" },
                BrowserUseTools.Definitions.Take(4).Select(tool => tool.Value<string>("name")).ToArray());
        }

        [TestMethod]
        public void NewDraftIsScopedToTheInitializedClient()
        {
            var open = new JObject { ["name"] = "browser_open", ["arguments"] = new JObject {
                ["url"] = "https://example.test/", ["new_draft"] = true } };
            var client = new BrowserUseClient { NewDraft = BrowserUseTools.Parse(open).Arguments.Value<bool>("new_draft") };
            open["arguments"]!["new_draft"] = "true";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(open));
            var click = new JObject { ["draft_only"] = false };
            new BrowserUseClient().ProtectDraft("click", click, false);
            Assert.IsFalse(click.Value<bool>("draft_only"));
            client.ProtectDraft("click", click, true);
            Assert.IsTrue(click.Value<bool>("draft_only"));
            var view = new JObject();
            client.ProtectDraft("observe", view, true);
            Assert.AreEqual("editor", view.Value<string>("detail"));
            var write = new JObject();
            client.ProtectDraft("type", write, true);
            Assert.AreEqual(view.Value<string>("draft_scope"), write.Value<string>("draft_scope"));
            Assert.AreEqual(client.EditorScope, write.Value<string>("draft_scope"));
            Assert.ThrowsExactly<BrowserUseException>(() => client.ProtectDraft("fill", new JObject(), true));
            Assert.ThrowsExactly<BrowserUseException>(() => client.ProtectDraft("type", new JObject(), false));
        }

        [TestMethod]
        public void DraftWriteObservationCarriesOnlyItsOwnEditorScope()
        {
            var client = new BrowserUseClient { NewDraft = true };
            foreach (var action in new[] { "set_files", "type" })
            {
                var args = new JObject { ["node_id"] = "n7", ["wait_for"] = "ready" };
                client.ProtectDraft(action, args, true);
                var request = BrowserUseServer.TakeObservation(args)!;
                Assert.AreEqual(client.EditorScope, (string?)request["draft_scope"]);
                Assert.AreEqual(client.EditorScope, (string?)request["editor_scope"]);
                Assert.AreEqual("editor", (string?)request["detail"]);
                Assert.AreEqual("ready", (string?)request["wait_for"]);
                Assert.IsNull(request["node_id"]);
                Assert.IsNull(args["wait_for"]);
                Assert.AreEqual(client.EditorScope, (string?)args["draft_scope"]);
                args["observe_after"] = false;
                Assert.IsNull(BrowserUseServer.TakeObservation(args));
            }
            Assert.IsNull(BrowserUseServer.TakeObservation(new JObject())!["draft_scope"]);
        }

        [TestMethod]
        public void OnlyActionsAcceptInlineObservation()
        {
            var args = new JObject { ["url"] = "https://example.test/", ["observe_after"] = true, ["wait_for"] = "Ready" };
            var call = new JObject { ["name"] = "browser_open", ["arguments"] = args };
            Assert.IsTrue(BrowserUseTools.Parse(call).Arguments.Value<bool>("observe_after"));
            args["observe_after"] = "yes";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            args["observe_after"] = false;
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            args["observe_after"] = true;
            args["wait_for"] = " ";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            call["name"] = "browser_list_pages";
            call["arguments"] = new JObject { ["observe_after"] = true };
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
        }

        [TestMethod]
        public void ToolbarProbeIsExplicitAndRequiresQuery()
        {
            var args = new JObject { ["page_id"] = "p1", ["query"] = "图片" };
            var call = new JObject { ["name"] = "browser_probe_toolbar", ["arguments"] = args };
            var probe = BrowserUseTools.Parse(call);
            Assert.AreEqual("observe", probe.Method);
            Assert.IsTrue((bool)probe.Arguments["probe_toolbar"]!);
            Assert.IsNull(args["probe_toolbar"]);
            args.Remove("query");
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            call["name"] = "browser_observe";
            args["probe_toolbar"] = true;
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
        }

        [TestMethod]
        public void DraftControlsRequireBooleanGuards()
        {
            var args = new JObject { ["page_id"] = "p1", ["capture_id"] = "p1c1", ["node_id"] = "n1", ["draft_only"] = true };
            var call = new JObject { ["name"] = "browser_click", ["arguments"] = args };
            Assert.IsTrue(BrowserUseTools.Parse(call).Arguments.Value<bool>("draft_only"));
            args["draft_only"] = "true";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
        }

        [TestMethod]
        public void MarkdownPasteDoesNotAcceptNativeOrSelectionReplacement()
        {
            var type = BrowserUseTools.Definitions.Single(tool => tool.Value<string>("name") == "browser_type");
            var description = (string)type["inputSchema"]!["properties"]!["format"]!["description"]!;
            StringAssert.Contains(description, "mode=append");
            StringAssert.Contains(description, "mode=insert");
            var args = new JObject { ["page_id"] = "p1", ["capture_id"] = "p1c1", ["node_id"] = "n1",
                ["text"] = "## Title", ["format"] = "markdown", ["mode"] = "append" };
            var call = new JObject { ["name"] = "browser_type", ["arguments"] = args };
            Assert.AreEqual("markdown", BrowserUseTools.Parse(call).Arguments.Value<string>("format"));
            args["mode"] = "insert";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            args["mode"] = "replace";
            args["input_method"] = "native";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            args.Remove("input_method");
            args["format"] = "html";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
        }

        [TestMethod]
        public void EditorReadbackRequiresExplicitDetailAndIsNotADeltaBaseline()
        {
            var args = new JObject { ["page_id"] = "p1", ["detail"] = "editor" };
            var call = new JObject { ["name"] = "browser_observe", ["arguments"] = args };
            Assert.AreEqual("editor", BrowserUseTools.Parse(call).Arguments.Value<string>("detail"));
            var view = new JObject { ["capture_id"] = "test", ["editors"] = new JArray("正文") };
            new BrowserUseClient().Project(view, "editor", null);
            Assert.AreEqual("正文", (string?)view["editors"]?[0]);
        }

        [TestMethod]
        public void ObserveAcceptsBoundedWaitTarget()
        {
            var args = new JObject { ["page_id"] = "p1", ["wait_for"] = "Delayed field" };
            var call = new JObject { ["name"] = "browser_observe", ["arguments"] = args };
            Assert.AreEqual("Delayed field", (string?)BrowserUseTools.Parse(call).Arguments["wait_for"]);
            args["query"] = "Field";
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            args.Remove("wait_for");
            Assert.AreEqual("Field", (string?)BrowserUseTools.Parse(call).Arguments["query"]);
            foreach (var invalid in new JToken[] { " ", new string('x', 161), 123 }) {
                args["query"] = invalid;
                Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            }
            args.Remove("query");
            foreach (var invalid in new JToken[] { " ", new string('x', 161), 123 }) {
                args["wait_for"] = invalid;
                Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(call));
            }
        }

        internal sealed class McpClient : IDisposable
        {
            internal readonly CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            private readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false });
            private readonly BrowserUseServer server;

            internal McpClient(BrowserUseServer server)
            {
                this.server = server;
                var entry = JObject.Parse(server.ConfigurationJSON)["mcpServers"]!["ytray-browser"]!;
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)entry["headers"]!["Authorization"]!);
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            }
            public void Dispose()
            {
                client.Dispose();
                deadline.Dispose();
            }

            internal async Task<HttpResponseMessage> Post(JObject message, string? session = null, bool stream = false)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint) { Content = Json(message) };
                if (session != null) request.Headers.Add("Mcp-Session-Id", session);
                return await client.SendAsync(request,
                    stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, deadline.Token);
            }
            internal async Task<string?> Connect(JObject capabilities)
            {
                using var response = await Post(new JObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
                    ["params"] = new JObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = capabilities },
                });
                response.EnsureSuccessStatusCode();
                return response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.Single() : null;
            }
            internal JObject Call(int id, string name, JObject arguments) => new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
                ["params"] = new JObject { ["name"] = name, ["arguments"] = arguments },
            };
            internal async Task<JObject> ReadEvent(StreamReader reader)
            {
                while (true)
                {
                    var read = reader.ReadLineAsync();
                    Assert.AreSame(read, await Task.WhenAny(read, Task.Delay(Timeout.Infinite, deadline.Token)));
                    var line = await read;
                    if (line == "" || line?.StartsWith(":", StringComparison.Ordinal) == true) continue;
                    Assert.AreEqual("event: message", line);
                    break;
                }
                var data = await reader.ReadLineAsync();
                StringAssert.StartsWith(data, "data: ");
                Assert.AreEqual("", await reader.ReadLineAsync());
                return JObject.Parse(data.Substring(6));
            }
        }

        [TestMethod]
        public async Task FileSharingAsksOnlyTheOwningClientBeforeReading()
        {
            var root = Path.Combine(Path.GetTempPath(), "ytray-file-consent-" + Guid.NewGuid().ToString("N"));
            var enrollment = new BrowserUseEnrollment(root);
            var instance = Guid.NewGuid();
            var ticket = enrollment.Issue(instance);
            var path = Path.Combine(root, "图.png");
            try
            {
                using var server = new BrowserUseServer(root, "", 0, enrollment: enrollment);
                using var mcp = new McpClient(server);
                var token = mcp.deadline.Token;
                var capabilities = new JObject { ["elicitation"] = new JObject { ["form"] = new JObject() } };
                var session = await mcp.Connect(capabilities);
                var other = await mcp.Connect(capabilities);
                using var host = new NamedPipeClientStream(".", BrowserUseNativeHost.PipeName(server.BoundPort), PipeDirection.InOut, PipeOptions.Asynchronous);
                await host.ConnectAsync(5000, token);
                await BrowserUseWire.WriteAsync(host, new JObject
                {
                    ["type"] = "share", ["version"] = 1, ["instance_id"] = instance.ToString("D"),
                    ["instance_label"] = "A", ["url"] = "https://example.test/draft?private=yes", ["title"] = "Draft",
                    ["workflow"] = true, ["action_evidence"] = true, ["verification_handoff"] = true,
                    ["managed_ticket"] = ticket, ["file_transfer"] = true,
                }, token);
                var page = (await BrowserUseWire.ReadAsync(host, token)).Value<string>("page_id");
                async Task Respond(JObject request, JObject result) => await BrowserUseWire.WriteAsync(host, new JObject
                {
                    ["type"] = "response", ["id"] = request["id"]!.DeepClone(), ["result"] = result,
                }, token);
                var observe = mcp.Post(mcp.Call(2, "browser_observe", new JObject { ["page_id"] = page }), session);
                var capture = await BrowserUseWire.ReadAsync(host, token);
                await Respond(capture, new JObject());
                using var observed = await observe;
                var args = new JObject
                {
                    ["page_id"] = page, ["capture_id"] = capture["params"]!["capture_id"]!.DeepClone(), ["paths"] = new JArray(path),
                };
                var call = mcp.Call(3, "browser_request_files", args);
                using var unsupported = await mcp.Post(call);
                StringAssert.Contains(await unsupported.Content.ReadAsStringAsync(), "file_approval_unavailable");
                foreach (var reason in new[] { "file_approval_unavailable", "file_approval_invalid", "file_approval_limit" })
                using (var stream = await mcp.Post(call, session, true))
                using (var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(), Encoding.UTF8))
                {
                    var prompt = await mcp.ReadEvent(reader);
                    using var answer = await mcp.Post(new JObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = prompt["id"]!,
                        ["error"] = new JObject
                        {
                            ["code"] = reason == "file_approval_invalid" ? -32602 : -32603,
                            ["message"] = "private client message",
                            ["data"] = new JObject { ["reason"] = reason == "file_approval_limit" ? "elicitation_limit" : "unknown" },
                        },
                    }, session);
                    Assert.AreEqual(HttpStatusCode.Accepted, answer.StatusCode);
                    var result = (await mcp.ReadEvent(reader))["result"]!["structuredContent"]!;
                    Assert.AreEqual(reason, result.Value<string>("code"));
                    Assert.IsFalse(result.ToString().Contains("private client message"));
                    Assert.IsFalse(File.Exists(path));
                }
                foreach (var allow in new[] { false, true })
                {
                    using var stream = await mcp.Post(call, session, true);
                    Assert.AreEqual("text/event-stream", stream.Content.Headers.ContentType.MediaType);
                    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(), Encoding.UTF8);
                    var prompt = await mcp.ReadEvent(reader);
                    Assert.AreEqual("elicitation/create", prompt.Value<string>("method"));
                    var schema = prompt["params"]!["requestedSchema"]!;
                    var description = schema.Value<string>("description")!;
                    StringAssert.Contains(description, "https://example.test");
                    StringAssert.Contains(description, path);
                    Assert.IsFalse(description.Contains("private=yes"));
                    Assert.IsNull(schema["properties"]!["file_access"]!["default"]);
                    var reply = new JObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = prompt["id"]!.DeepClone(),
                        ["result"] = new JObject { ["action"] = "accept", ["content"] = new JObject { ["confirmation"] = "已完成，继续" } },
                    };
                    using var wrongForm = await mcp.Post(reply, session);
                    Assert.AreEqual(HttpStatusCode.BadRequest, wrongForm.StatusCode);
                    reply["result"]!["content"] = new JObject { ["file_access"] = allow ? "允许本次共享" : "拒绝" };
                    using var wrongSession = await mcp.Post(reply, other);
                    Assert.AreEqual(HttpStatusCode.BadRequest, wrongSession.StatusCode);
                    // The path does not even exist until we decide to approve it.
                    if (allow) File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                    using var answer = await mcp.Post(reply, session);
                    Assert.AreEqual(HttpStatusCode.Accepted, answer.StatusCode);
                    if (allow)
                    {
                        var chunk = await BrowserUseWire.ReadAsync(host, token);
                        Assert.AreEqual("file_chunk", chunk.Value<string>("method"));
                        await Respond(chunk, new JObject { ["received"] = 3 });
                    }
                    var result = (await mcp.ReadEvent(reader))["result"]!["structuredContent"]!;
                    Assert.AreEqual(allow ? "prepared" : "file_access_denied", result.Value<string>(allow ? "status" : "code"));
                    if (allow)
                    {
                        var assign = mcp.Call(7, "browser_set_files", new JObject
                        {
                            ["page_id"] = page, ["capture_id"] = args["capture_id"], ["node_id"] = "n1",
                            ["file_ids"] = new JArray(result["files"]![0]!["file_id"]!), ["mode"] = "input",
                        });
                        using var denied = await mcp.Post(assign, other);
                        StringAssert.Contains(await denied.Content.ReadAsStringAsync(), "files_expired");
                    }
                    using var repeated = await mcp.Post(reply, session);
                    Assert.AreEqual(HttpStatusCode.BadRequest, repeated.StatusCode);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task BrowserHandoffPromptsTheOwningMcpClientAndWaitsForConfirmation(bool automatic)
        {
            using var server = new BrowserUseServer(Path.GetTempPath(), "", 0);
            using var mcp = new McpClient(server);
            var deadline = mcp.deadline;
            Assert.IsNotNull(await mcp.Connect(new JObject { ["elicitation"] = new JObject { ["url"] = new JObject() } }));
            var session = await mcp.Connect(new JObject { ["elicitation"] = new JObject { ["form"] = new JObject() } });
            var otherSession = await mcp.Connect(new JObject { ["elicitation"] = new JObject() });
            Assert.IsNotNull(session);
            Assert.IsNotNull(otherSession);
            Assert.AreNotEqual(session, otherSession);
            using var host = new NamedPipeClientStream(".", BrowserUseNativeHost.PipeName(server.BoundPort), PipeDirection.InOut, PipeOptions.Asynchronous);
            await host.ConnectAsync(5_000, deadline.Token);
            await BrowserUseWire.WriteAsync(host, new JObject
            {
                ["type"] = "share", ["version"] = 1, ["instance_id"] = Guid.NewGuid().ToString("D"),
                ["instance_label"] = "A", ["url"] = "https://example.test/login?challenge=private", ["title"] = "Login",
                ["workflow"] = automatic, ["verification_handoff"] = automatic,
            }, deadline.Token);
            var hello = await BrowserUseWire.ReadAsync(host, deadline.Token);
            Assert.AreEqual("ready", hello.Value<string>("type"));
            var page = new JObject { ["page_id"] = hello.Value<string>("page_id") };
            var handoff = new JObject(page) { ["reason"] = "verification", ["challenge"] = "slider" };
            async Task ReplyToPage(string method, JObject result)
            {
                var request = await BrowserUseWire.ReadAsync(host, deadline.Token);
                Assert.AreEqual(method, request.Value<string>("method"));
                await BrowserUseWire.WriteAsync(host, new JObject
                {
                    ["type"] = "response", ["id"] = request["id"]!.DeepClone(), ["result"] = result,
                }, deadline.Token);
            }
            string? handoffId = null;
            foreach (var confirm in new[] { false, true })
            {
                var call = automatic ? mcp.Call(2, "browser_observe", page) : mcp.Call(2, "browser_request_handoff", handoff);
                var pending = mcp.Post(call, session, stream: true);
                if (automatic && handoffId == null)
                    await ReplyToPage("observe", new JObject { ["verification_required"] = "slider" });
                using var stream = await pending;
                Assert.AreEqual("text/event-stream", stream.Content.Headers.ContentType.MediaType);
                using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(), Encoding.UTF8);
                var prompt = await mcp.ReadEvent(reader);
                Assert.AreEqual("elicitation/create", prompt.Value<string>("method"));
                var form = prompt["params"]!;
                var target = form["_meta"]![BrowserUseElicitation.HandoffMetadata]!.Value<string>("id");
                Assert.IsTrue(BrowserUseTools.IsReferenceId(target));
                var message = form.Value<string>("message");
                StringAssert.Contains(message, "YTray 请求你完成登录滑块验证");
                StringAssert.Contains(message, "example.test");
                Assert.IsFalse(message!.Contains("challenge=private"));
                Assert.IsFalse(message!.Contains("最多等待"));
                var choices = form["requestedSchema"]!["properties"]!["confirmation"]!["enum"]!;
                var answer = new JObject
                {
                    ["action"] = "accept", ["content"] = new JObject { ["confirmation"] = choices[confirm ? 0 : 1]!.DeepClone() },
                };
                var reply = new JObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = prompt["id"]!.DeepClone(),
                    ["result"] = answer,
                };

                using var duplicate = await mcp.Post(mcp.Call(3, "browser_request_handoff", handoff), session);
                duplicate.EnsureSuccessStatusCode();
                Assert.AreEqual("application/json", duplicate.Content.Headers.ContentType.MediaType);
                var paused = JObject.Parse(await duplicate.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                handoffId = paused.Value<string>("handoff_id");
                Assert.AreEqual(handoffId, target);
                Assert.AreEqual("waiting_for_user", paused.Value<string>("state"));
                using var blocked = await mcp.Post(mcp.Call(4, "browser_observe", page), session);
                var barrier = JObject.Parse(await blocked.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                Assert.AreEqual("handoff_required", barrier.Value<string>("code"));
                using var wrongClient = await mcp.Post(reply, otherSession);
                Assert.AreEqual(HttpStatusCode.BadRequest, wrongClient.StatusCode);
                if (automatic && !confirm)
                {
                    var resume = server.ResumeHandoffAsync(target!, deadline.Token);
                    await ReplyToPage("check_verification", new JObject { ["verification_required"] = "slider" });
                    Assert.AreEqual("verification_pending", (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => resume)).Code);
                    Assert.AreEqual("waiting_for_user", server.GetWorkflow()["tasks"]!.Single().Value<string>("state"));
                }
                var callerResult = mcp.ReadEvent(reader);
                Assert.AreNotSame(callerResult, await Task.WhenAny(callerResult, Task.Delay(100, deadline.Token)));
                var completing = mcp.Post(reply, session);
                if (automatic && confirm) await ReplyToPage("check_verification", new JObject());
                using var accepted = await completing;
                Assert.AreEqual(HttpStatusCode.Accepted, accepted.StatusCode);

                var completed = await callerResult;
                Assert.AreEqual(2, completed.Value<int>("id"));
                var result = completed["result"]!["structuredContent"]!;
                Assert.AreEqual(handoffId, result.Value<string>("handoff_id"));
                Assert.AreEqual(page.Value<string>("page_id"), result.Value<string>("page_id"));
                Assert.AreEqual(confirm ? "resumed" : "waiting_for_user", result.Value<string>("state"));
                Assert.AreEqual(!confirm, result.Value<bool>("requires_user_action"));
                Assert.IsTrue(result.Value<bool>("elicitation_sent"));
                // Wait for the response stream to close and release its pending prompt.
                Assert.IsNull(await reader.ReadLineAsync());
            }
            using var waited = await mcp.Post(mcp.Call(5, "browser_wait_handoff", new JObject { ["handoff_id"] = handoffId }), session);
            var outcome = JObject.Parse(await waited.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
            Assert.AreEqual("resumed", outcome.Value<string>("status"));
            if (automatic)
            {
                var pending = mcp.Post(mcp.Call(8, "browser_observe", page), session);
                await ReplyToPage("observe", new JObject { ["title"] = "Signed in" });
                using var resumed = await pending;
                var observed = JObject.Parse(await resumed.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                Assert.AreEqual(page.Value<string>("page_id"), observed.Value<string>("page_id"));
                Assert.AreEqual("Signed in", observed.Value<string>("title"));
            }

            using var disconnected = await mcp.Post(mcp.Call(6, "browser_request_handoff", handoff), session, stream: true);
            using var disconnectedReader = new StreamReader(await disconnected.Content.ReadAsStreamAsync(), Encoding.UTF8);
            var disconnectedPrompt = await mcp.ReadEvent(disconnectedReader);
            host.Dispose();
            while (true)
            {
                using var list = await mcp.Post(mcp.Call(7, "browser_list_pages", new JObject()), session);
                var result = JObject.Parse(await list.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                if (!result["pages"]!.HasValues)
                {
                    StringAssert.Contains((string)result["hint"]!, "extension_ready=false");
                    break;
                }
                await Task.Delay(20, deadline.Token);
            }
            using var answered = await mcp.Post(new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = disconnectedPrompt["id"]!.DeepClone(),
                ["result"] = new JObject
                {
                    ["action"] = "accept", ["content"] = new JObject { ["confirmation"] = "已完成，继续" },
                },
            }, session);
            Assert.AreEqual(HttpStatusCode.Accepted, answered.StatusCode);
            var failed = (await mcp.ReadEvent(disconnectedReader))["result"]!;
            Assert.IsTrue(failed.Value<bool>("isError"));
            Assert.AreEqual("handoff_page_unavailable", failed["structuredContent"]!.Value<string>("code"));
            Assert.IsTrue(failed["structuredContent"]!.Value<bool>("requires_user_action"));
        }

        [TestMethod]
        public void BrowserUseConfigurationSurvivesRestartAndRotatesWhenDisabled()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-browser-access-" + Guid.NewGuid().ToString("N"));
            var access = new YTray.Core.SystemControl.ControlAccessStore(directory, "BrowserUse");
            try
            {
                var original = access.Open(restore: false);
                Assert.AreEqual(original, new YTray.Core.SystemControl.ControlAccessStore(directory, "BrowserUse").Open(restore: true));
                access.Clear();
                Assert.AreNotEqual(original, access.Open(restore: true));
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public async Task BrowserUseMcpRequiresBearerAndRoutesOnlyToExplicitShare()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-browser-use-tests-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                var enrollment = new BrowserUseEnrollment(directory);
                var instance = Guid.NewGuid();
                var ticket = enrollment.Issue(instance);
                Assert.IsTrue(new BrowserUseEnrollment(directory).Accepts(instance, ticket));
                Assert.IsFalse(enrollment.Accepts(Guid.NewGuid(), ticket));
                using var server = new BrowserUseServer(directory, "", 0, enrollment: enrollment);
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var endpoint = server.Endpoint;
                using var unauthorized = await client.PostAsync(endpoint, Json(new JObject()));
                Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
                var entry = JObject.Parse(server.ConfigurationJSON)["mcpServers"]!["ytray-browser"]!;
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)entry["headers"]!["Authorization"]!);
                using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = Json(new JObject()) })
                {
                    request.Headers.TryAddWithoutValidation("Origin", "https://example.test");
                    using var forbidden = await client.SendAsync(request);
                    Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
                }
                async Task<JObject> Call(string name, JObject arguments)
                {
                    using var response = await client.PostAsync(endpoint, Json(new JObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                        ["params"] = new JObject { ["name"] = name, ["arguments"] = arguments },
                    }));
                    response.EnsureSuccessStatusCode();
                    return (JObject)JObject.Parse(await response.Content.ReadAsStringAsync())["result"]!;
                }
                async Task<JArray> Pages() => (JArray)(await Call("browser_list_pages", new JObject()))["structuredContent"]!["pages"]!;
                Assert.AreEqual(0, (await Pages()).Count);
                var share = new JObject
                {
                    ["type"] = "share", ["version"] = 1, ["instance_id"] = instance.ToString("D"),
                    ["instance_label"] = "A", ["url"] = "http://example.test/", ["title"] = "Fixture",
                    ["workflow"] = true, ["action_evidence"] = true, ["frame_capture"] = true,
                };
                NamedPipeClientStream NewPipe() => new NamedPipeClientStream(".", BrowserUseNativeHost.PipeName(server.BoundPort),
                    PipeDirection.InOut, PipeOptions.Asynchronous);
                using (var host = NewPipe())
                {
                    await host.ConnectAsync(5_000, deadline.Token);
                    await BrowserUseWire.WriteAsync(host, share, deadline.Token);
                    var hello = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("ready", (string?)hello["type"]);
                    var shared = (await Call("browser_list_pages", new JObject()))["structuredContent"]!;
                    StringAssert.Contains((string)shared["hint"]!, "Only shared tabs");
                    var pageId = (string?)shared["pages"]!.First?["page_id"];
                    StringAssert.Matches(pageId, new System.Text.RegularExpressions.Regex(@"^p[0-9a-f]{8}-1$"));
                    var denied = await Call("browser_observe", new JObject { ["page_id"] = "p999" });
                    Assert.AreEqual(true, (bool?)denied["isError"]);
                    Assert.AreEqual("page_not_shared", (string?)denied["structuredContent"]?["code"]);
                    Assert.IsFalse(server.GetWorkflow()["tasks"]!.HasValues);
                    var pending = Call("browser_observe", new JObject { ["page_id"] = pageId });
                    var request = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("observe", (string?)request["method"]);
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = request["id"]!.DeepClone(), ["result"] = new JObject { ["title"] = "Fixture", ["frame_id"] = 2 },
                    }, deadline.Token);
                    var observed = await pending;
                    Assert.AreEqual(false, (bool?)observed["isError"]);
                    Assert.AreEqual("Fixture", (string?)observed["structuredContent"]?["title"]);
                    Assert.AreEqual(pageId, server.GetWorkflow()["tasks"]!.Single().Value<string>("page_id"));
                    Assert.AreEqual(false, (bool?)(await Pages()).First?["managed"]);

                    var noSearch = await Call("browser_observe", new JObject { ["page_id"] = pageId, ["query"] = "Note" });
                    Assert.AreEqual("extension_update_required", noSearch["structuredContent"]!.Value<string>("code"));
                    var noFiles = await Call("browser_request_files", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = observed["structuredContent"]!["capture_id"]!.DeepClone(),
                        ["paths"] = new JArray(@"C:\fixtures\cover.png"),
                    });
                    Assert.AreEqual("file_transfer_unavailable", noFiles["structuredContent"]!.Value<string>("code"));
                    var oldAppend = await Call("browser_type", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = observed["structuredContent"]!["capture_id"]!.DeepClone(),
                        ["node_id"] = "n1", ["mode"] = "append", ["text"] = "more",
                    });
                    Assert.AreEqual("extension_update_required", oldAppend["structuredContent"]!.Value<string>("code"));

                    var apply = Call("browser_type", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = observed["structuredContent"]!["capture_id"]!.DeepClone(),
                        ["node_id"] = "n1", ["text"] = "70", ["wait_for"] = "70%",
                    });
                    var input = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("type", input.Value<string>("method"));
                    Assert.IsNull(input["params"]!["observe_after"]);
                    Assert.IsNull(input["params"]!["wait_for"]);
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = input["id"]!.DeepClone(),
                        ["result"] = new JObject { ["status"] = "applied", ["range_value"] = "70" },
                    }, deadline.Token);
                    var check = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("observe", check.Value<string>("method"));
                    Assert.AreEqual("70%", check["params"]!.Value<string>("wait_for"));
                    Assert.AreEqual(2, check["params"]!.Value<int>("frame_id"));
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = check["id"]!.DeepClone(),
                        ["result"] = new JObject { ["text"] = "70%", ["wait_status"] = "ready" },
                    }, deadline.Token);
                    var updated = (await apply)["structuredContent"]!;
                    Assert.AreEqual("70", updated.Value<string>("range_value"));
                    Assert.AreEqual(input["params"]!.Value<string>("action_id"), updated.Value<string>("action_id"));
                    Assert.AreEqual("70%", updated["observation"]!.Value<string>("text"));
                    Assert.AreEqual(check["params"]!.Value<string>("capture_id"), updated["observation"]!.Value<string>("capture_id"));
                    Assert.AreNotEqual(observed["structuredContent"]!.Value<string>("capture_id"), updated["observation"]!.Value<string>("capture_id"));

                    var scrollArgs = new JObject { ["page_id"] = pageId, ["delta_y"] = 75 };
                    var inFlight = Call("browser_scroll", scrollArgs);
                    var scroll = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("scroll", scroll.Value<string>("method"));
                    var handoff = (JObject)(await Call("browser_request_handoff", new JObject
                    {
                        ["page_id"] = pageId, ["reason"] = "manual",
                    }))["structuredContent"]!;
                    Assert.AreEqual("pausing", handoff.Value<string>("state"));
                    var handoffId = handoff.Value<string>("handoff_id")!;
                    Assert.AreEqual("handoff_pending",
                        (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => server.ResumeHandoffAsync(handoffId, deadline.Token))).Code);
                    var blocked = await Call("browser_scroll", scrollArgs);
                    Assert.AreEqual("handoff_required", blocked["structuredContent"]!.Value<string>("code"));
                    Assert.AreEqual(handoffId, blocked["structuredContent"]!.Value<string>("handoff_id"));

                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = scroll["id"]!.DeepClone(), ["result"] = new JObject(),
                    }, deadline.Token);
                    var paused = await inFlight;
                    Assert.AreEqual(false, (bool?)paused["isError"]);
                    Assert.AreEqual("handoff_required", paused["structuredContent"]!.Value<string>("observation_error"));
                    Assert.AreEqual(scroll["params"]!.Value<string>("action_id"), paused["structuredContent"]!.Value<string>("action_id"));
                    Assert.AreEqual("waiting_for_user", server.GetWorkflow()["handoffs"]!.First!.Value<string>("state"));
                    var waiting = Call("browser_wait_handoff", new JObject { ["handoff_id"] = handoffId });
                    await server.ResumeHandoffAsync(handoffId, deadline.Token);
                    Assert.AreEqual("resumed", (await waiting)["structuredContent"]!.Value<string>("status"));

                    var fresh = Call("browser_observe", new JObject { ["page_id"] = pageId });
                    var observing = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = observing["id"]!.DeepClone(), ["result"] = new JObject(),
                    }, deadline.Token);
                    var originalCapture = (await fresh)["structuredContent"]!["capture_id"]!.DeepClone();
                    var unknown = Call("browser_click", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = originalCapture, ["node_id"] = "n1", ["observe_after"] = true,
                    });
                    var lost = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = lost["id"]!.DeepClone(),
                        ["error"] = new JObject { ["code"] = "action_unconfirmed" },
                    }, deadline.Token);
                    var response = await unknown;
                    var receipt = response["structuredContent"]!;
                    Assert.AreEqual("unverified", receipt.Value<string>("status"));
                    Assert.AreEqual("action_unconfirmed", receipt.Value<string>("verification_error"));
                    StringAssert.Contains(response["content"]!.First!.Value<string>("text")!, "verification_error=action_unconfirmed");
                    Assert.IsFalse(receipt.Value<bool>("automatic_replay_allowed"));
                    Assert.AreEqual(lost["params"]!.Value<string>("action_id"), receipt.Value<string>("action_id"));
                    var stale = await Call("browser_click", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = originalCapture, ["node_id"] = "n1",
                    });
                    Assert.AreEqual("stale_node", stale["structuredContent"]!.Value<string>("code"));
                    fresh = Call("browser_observe", new JObject { ["page_id"] = pageId });
                    observing = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = observing["id"]!.DeepClone(), ["result"] = new JObject(),
                    }, deadline.Token);
                    var click = Call("browser_click", new JObject
                    {
                        ["page_id"] = pageId, ["capture_id"] = (await fresh)["structuredContent"]!["capture_id"]!.DeepClone(),
                        ["node_id"] = "n1",
                        ["expect"] = new JObject { ["expected_text"] = "Saved", ["require_readback"] = true },
                    });
                    var dispatch = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("click", dispatch.Value<string>("method"));
                    var actionId = dispatch["params"]!.Value<string>("action_id");
                    await BrowserUseWire.WriteAsync(host, new JObject
                    {
                        ["type"] = "response", ["id"] = dispatch["id"]!.DeepClone(), ["result"] = new JObject { ["status"] = "dispatched" },
                    }, deadline.Token);
                    var verification = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    Assert.AreEqual("verify", verification.Value<string>("method"));
                    Assert.AreEqual(actionId, verification["params"]!.Value<string>("action_id"));
                    Assert.IsTrue(verification["params"]!.Value<bool>("require_readback"));
                    // Terminate the page channel during verification without leaving
                    // a Windows async pipe read pending in the test process.
                    await BrowserUseWire.WriteAsync(host, new JObject { ["type"] = "unexpected" }, deadline.Token);
                    var interrupted = await click;
                    Assert.IsTrue(interrupted.Value<bool>("isError"));
                    Assert.AreEqual(actionId, interrupted["structuredContent"]!.Value<string>("action_id"));
                    Assert.AreEqual("unverified", interrupted["structuredContent"]!.Value<string>("status"));
                    StringAssert.Contains(interrupted["content"]!.First!.Value<string>("text")!, actionId);
                }
                using (var host = NewPipe())
                {
                    await host.ConnectAsync(5_000, deadline.Token);
                    await BrowserUseWire.WriteAsync(host, share, deadline.Token);
                    var hello = await BrowserUseWire.ReadAsync(host, deadline.Token);
                    var page = hello.Value<string>("page_id")!;
                    // The pipe reader can receive ready before the server's
                    // write continuation marks the page connected.
                    while (!(await Pages()).Any(item => item.Value<string>("page_id") == page))
                        await Task.Delay(10, deadline.Token);
                    server.PauseForUser(page);
                    var task = server.GetWorkflow()["tasks"]!.Single();
                    Assert.AreEqual(page, task.Value<string>("page_id"));
                    Assert.IsNull(task["url"]);
                    var handoffId = task.Value<string>("handoff_id")!;
                    var waiting = Call("browser_wait_handoff", new JObject { ["handoff_id"] = handoffId });
                    server.StopTask(page);
                    Assert.AreEqual("stopped", (await waiting)["structuredContent"]!.Value<string>("status"));
                    Assert.AreEqual("stopped", server.GetWorkflow()["tasks"]!.Single().Value<string>("state"));
                    var blocked = await Call("browser_observe", new JObject { ["page_id"] = page });
                    Assert.AreEqual("task_stopped", blocked["structuredContent"]!.Value<string>("code"));
                    await Assert.ThrowsExactlyAsync<BrowserUseException>(() => server.ResumeHandoffAsync(handoffId, deadline.Token));
                }
                JArray remaining;
                do { remaining = await Pages(); if (remaining.Count != 0) await Task.Delay(30, deadline.Token); }
                while (remaining.Count != 0);
                using (var host = NewPipe())
                {
                    await host.ConnectAsync(5_000, deadline.Token);
                    share["managed_ticket"] = enrollment.Issue(Guid.NewGuid());
                    await BrowserUseWire.WriteAsync(host, share, deadline.Token);
                    Assert.AreEqual("rejected", (string?)(await BrowserUseWire.ReadAsync(host, deadline.Token))["type"]);
                    Assert.AreEqual(0, (await Pages()).Count);
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [TestMethod]
        public void BrowserOpenAcceptsAutomaticOrExplicitSelectionAndRequiresAnHttpUrl()
        {
            var target = Guid.NewGuid().ToString("D");
            const string url = "https://example.test/";
            (string Method, JObject Arguments) Parse(JObject args) => BrowserUseTools.Parse(new JObject
            {
                ["name"] = "browser_open", ["arguments"] = args,
            });
            Assert.AreEqual("open", Parse(new JObject { ["url"] = url }).Method);
            Assert.AreEqual("open", Parse(new JObject { ["url"] = url, ["group_name"] = "Task" }).Method);
            Assert.AreEqual("open", Parse(new JObject { ["url"] = url, ["instance_id"] = target }).Method);
            Assert.AreEqual("open", Parse(new JObject { ["url"] = url, ["runtime_id"] = target, ["use_proxy"] = true }).Method);
            Assert.AreEqual("open", Parse(new JObject { ["url"] = url, ["runtime_id"] = target, ["background"] = true }).Method);
            var background = Parse(new JObject { ["url"] = url, ["instance_id"] = target, ["background"] = true, ["group_name"] = "Task" });
            Assert.IsTrue(background.Arguments.Value<bool>("background"));
            Assert.AreEqual("Task", background.Arguments.Value<string>("group_name"));
            foreach (var invalid in new[]
            {
                new JObject(),
                new JObject { ["url"] = url, ["group_id"] = target },
                new JObject { ["url"] = url, ["use_proxy"] = true },
                new JObject { ["url"] = url, ["instance_id"] = target, ["runtime_id"] = target },
                new JObject { ["url"] = url, ["instance_id"] = target, ["use_proxy"] = true },
                new JObject { ["url"] = url, ["instance_id"] = "A" },
                new JObject { ["url"] = "file:///C:/test.txt", ["instance_id"] = target },
                new JObject { ["url"] = "https://user:secret@example.test/", ["instance_id"] = target },
                new JObject { ["url"] = url, ["instance_id"] = target, ["background"] = "true" },
                new JObject { ["url"] = url, ["instance_id"] = target, ["group_name"] = " " },
                new JObject { ["url"] = url, ["instance_id"] = target, ["group_name"] = "Task", ["group_id"] = target },
                new JObject { ["url"] = url, ["instance_id"] = target, ["group_id"] = "native-group-id" },
            })
                Assert.AreEqual("invalid_arguments", Assert.ThrowsExactly<BrowserUseException>(() => Parse(invalid)).Code);
        }

        [TestMethod]
        public async Task InstanceChannelsCheckEachGrantAndCloseOnlyTheAffectedPage()
        {
            var root = Path.Combine(Path.GetTempPath(), "ytray-channels-" + Guid.NewGuid().ToString("N"));
            try
            {
                var enrollment = new BrowserUseEnrollment(root);
                var instance = Guid.NewGuid();
                using var server = new BrowserUseServer(root, "", 0, enrollment: enrollment);
                using var mcp = new McpClient(server);
                var token = mcp.deadline.Token;
                var session = await mcp.Connect(new JObject());
                using var host = new NamedPipeClientStream(".", BrowserUseNativeHost.PipeName(server.BoundPort),
                    PipeDirection.InOut, PipeOptions.Asynchronous);
                await host.ConnectAsync(5_000, token);
                async Task<JObject> Exchange(JObject frame)
                {
                    await BrowserUseWire.WriteAsync(host, frame, token);
                    return await BrowserUseWire.ReadAsync(host, token);
                }
                var hello = new JObject
                {
                    ["type"] = "instance", ["version"] = 1, ["page_channels"] = true,
                    ["instance_id"] = instance.ToString("D"), ["managed_ticket"] = enrollment.Issue(instance),
                };
                Assert.AreEqual(true, (bool?)(await Exchange(hello))["page_channels"]);
                var a = Guid.NewGuid().ToString("N");
                var b = Guid.NewGuid().ToString("N");
                var share = new JObject(hello)
                {
                    ["type"] = "share", ["channel"] = a, ["title"] = "One", ["instance_label"] = "Test",
                    ["url"] = "https://example.test/one", ["workflow"] = true,
                };
                var other = Guid.NewGuid();
                foreach (var wrong in new[]
                {
                    new JObject(share) { ["managed_ticket"] = enrollment.Issue(other) },
                    new JObject(share) { ["managed_ticket"] = enrollment.Issue(other), ["instance_id"] = other.ToString("D") },
                    new JObject(share) { ["open_id"] = Guid.NewGuid().ToString("N") },
                    new JObject(share) { ["resume_channel"] = b },
                })
                {
                    var rejected = await Exchange(wrong);
                    Assert.AreEqual("rejected", (string?)rejected["type"]);
                    Assert.AreEqual(a, (string?)rejected["channel"]);
                }
                var first = await Exchange(share);
                var second = await Exchange(new JObject(share) { ["channel"] = b, ["url"] = "https://example.test/two" });
                Assert.AreEqual(a, (string?)first["channel"]);
                Assert.AreEqual(b, (string?)second["channel"]);
                Assert.AreNotEqual((string?)first["page_id"], (string?)second["page_id"]);
                var one = mcp.Post(mcp.Call(2, "browser_observe", new JObject { ["page_id"] = first["page_id"] }), session);
                var requestA = await BrowserUseWire.ReadAsync(host, token);
                var two = mcp.Post(mcp.Call(3, "browser_observe", new JObject { ["page_id"] = second["page_id"] }), session);
                var requestB = await BrowserUseWire.ReadAsync(host, token);
                Assert.AreEqual(a, (string?)requestA["channel"]);
                Assert.AreEqual(b, (string?)requestB["channel"]);
                // No cross-delivery even with a valid request ID from another page.
                var reply = new JObject { ["type"] = "response", ["channel"] = a, ["id"] = requestB["id"],
                    ["result"] = new JObject { ["title"] = "Wrong" } };
                Assert.AreEqual("closed", (string?)(await Exchange(reply))["type"]);
                await BrowserUseWire.WriteAsync(host, reply, token);
                reply["channel"] = b;
                reply["result"]!["title"] = "Right";
                await BrowserUseWire.WriteAsync(host, reply, token);
                using var failed = await one;
                using var ok = await two;
                var failure = JObject.Parse(await failed.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                Assert.AreEqual("page_disconnected", (string?)failure["code"]);
                var view = JObject.Parse(await ok.Content.ReadAsStringAsync())["result"]!["structuredContent"]!;
                Assert.AreEqual("Right", (string?)view["title"]);
                Assert.AreEqual("closed", (string?)(await Exchange(new JObject { ["type"] = "close", ["channel"] = b }))["type"]);
                for (var i = 0; i < 18; i++)
                {
                    var key = Guid.NewGuid().ToString("N");
                    Assert.AreEqual("ready", (string?)(await Exchange(new JObject(share) { ["channel"] = key }))["type"]);
                    Assert.AreEqual("closed", (string?)(await Exchange(new JObject { ["type"] = "close", ["channel"] = key }))["type"]);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public async Task ConcurrentQueriesWaitForTheirOwnCaptureButActionsNeverQueue()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            var name = "ytray-observe-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepting = pipe.WaitForConnectionAsync(token);
            await peer.ConnectAsync(5_000, token);
            await accepting;
            var instance = Guid.NewGuid();
            var directory = Path.Combine(Path.GetTempPath(), name);
            var enrollment = new BrowserUseEnrollment(directory);
            string ticket;
            try { ticket = enrollment.Issue(instance); }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            using var page = new BrowserUseSession(pipe, new JObject
            {
                ["type"] = "share", ["version"] = 1, ["instance_id"] = instance.ToString("D"),
                ["instance_label"] = "Test", ["url"] = "https://example.test/", ["title"] = "Editor",
                ["managed_ticket"] = ticket,
            }, "p1", enrollment);
            var ready = BrowserUseWire.ReadAsync(peer, token);
            await page.SendReadyAsync(token);
            await ready;
            Task<JObject> Query(string text, CancellationToken ct) =>
                page.CallAsync("observe", new JObject { ["query"] = text }, ct);
            void Complete(JObject request) => page.Receive(new JObject
            {
                ["type"] = "response", ["id"] = request["id"], ["result"] = new JObject(),
            });

            var first = Query("title", token);
            var a = await BrowserUseWire.ReadAsync(peer, token);
            var second = Query("drafts", token);
            Assert.IsFalse(second.IsCompleted);
            Assert.AreEqual("page_busy", (await Assert.ThrowsExactlyAsync<BrowserUseException>(
                () => page.CallAsync("click", new JObject(), token))).Code);
            Assert.AreEqual("page_busy", (await Assert.ThrowsExactlyAsync<BrowserUseException>(
                () => page.CallAsync("observe", new JObject { ["wait_for"] = "editor" }, token))).Code);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var dropped = Query("cancelled", cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => dropped);
            Complete(a);
            var b = await BrowserUseWire.ReadAsync(peer, token);
            Assert.AreEqual("drafts", (string?)b["params"]?["query"]);
            Complete(b);
            Assert.AreEqual((string?)a["params"]?["capture_id"], (string?)(await first)["capture_id"]);
            Assert.AreEqual((string?)b["params"]?["capture_id"], (string?)(await second)["capture_id"]);
            Assert.AreEqual((string?)b["params"]?["capture_id"], page.CaptureId);
            Assert.AreNotEqual((string?)a["params"]?["capture_id"], page.CaptureId);

            foreach (var handoff in new[] { false, true })
            {
                var active = Query("active", token);
                var c = await BrowserUseWire.ReadAsync(peer, token);
                var stale = Query("previous document", token);
                if (handoff) page.ResetAfterHandoff();
                else page.Receive(new JObject
                {
                    ["type"] = "page_changed", ["url"] = "https://example.test/next", ["title"] = "Next",
                });
                Complete(c);
                await active;
                Assert.AreEqual("stale_document", (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => stale)).Code);
                Assert.IsNull(page.CaptureId);
            }
        }

        [TestMethod]
        public async Task FileApprovalRequiresTheSameDraftAndCheckedBody()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            var name = "ytray-files-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepting = pipe.WaitForConnectionAsync(token);
            await peer.ConnectAsync(5_000, token);
            await accepting;
            using var page = new BrowserUseSession(pipe, new JObject
            {
                ["type"] = "share", ["version"] = 1, ["instance_id"] = Guid.NewGuid().ToString("D"),
                ["instance_label"] = "Test", ["url"] = "https://example.test/", ["title"] = "Editor",
            }, "p1", null);
            var ready = BrowserUseWire.ReadAsync(peer, token);
            await page.SendReadyAsync(token);
            await ready;
            var client = new BrowserUseClient { NewDraft = true };
            var other = new BrowserUseClient { NewDraft = true };
            foreach (var state in new[] { "check_body", "blank_body", "check_result", "body_present", "read_only", "check_title" })
            {
                var args = new JObject();
                client.ProtectDraft("observe", args, true);
                var read = page.CallAsync("observe", args, token);
                var request = await BrowserUseWire.ReadAsync(peer, token);
                page.Receive(new JObject { ["type"] = "response", ["id"] = request["id"],
                    ["result"] = new JObject { ["draft_state"] = state } });
                var capture = (string)(await read)["capture_id"]!;
                page.RequireCapture(capture, new BrowserUseClient());
                Assert.ThrowsExactly<BrowserUseException>(() => page.RequireCapture(capture, other));
                if (state is "blank_body" or "body_present") page.RequireCapture(capture, client);
                else Assert.AreEqual("draft_check_required", Assert.ThrowsExactly<BrowserUseException>(
                    () => page.RequireCapture(capture, client)).Code);
            }
        }

        [TestMethod]
        public async Task TimedOutReadKeepsShareAndCannotReplaceNewObservation()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            var name = "ytray-observe-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepting = pipe.WaitForConnectionAsync(token);
            await peer.ConnectAsync(5_000, token);
            await accepting;
            using var page = new BrowserUseSession(pipe, new JObject
            {
                ["type"] = "share", ["version"] = 1, ["instance_id"] = Guid.NewGuid().ToString("D"),
                ["instance_label"] = "Test", ["url"] = "https://example.test/", ["title"] = "Editor",
            }, "p1", null);
            var ready = BrowserUseWire.ReadAsync(peer, token);
            await page.SendReadyAsync(token);
            await ready;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            var first = page.CallAsync("observe", new JObject(), read.Token);
            var old = await BrowserUseWire.ReadAsync(peer, token);
            read.Cancel();
            Assert.AreEqual("page_timeout", (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => first)).Code);
            Assert.IsTrue(page.IsConnected);
            Assert.AreEqual("stale_node", (await Assert.ThrowsExactlyAsync<BrowserUseException>(
                () => page.CallAsync("type", new JObject(), token))).Code);
            var next = page.CallAsync("observe", new JObject(), token);
            var current = await BrowserUseWire.ReadAsync(peer, token);
            JObject Reply(JObject request) => new JObject
            {
                ["type"] = "response", ["id"] = request["id"], ["result"] = new JObject(),
            };
            page.Receive(Reply(old));
            Assert.IsNull(page.CaptureId);
            page.Receive(Reply(current));
            Assert.AreEqual((string?)current["params"]?["capture_id"], (string?)(await next)["capture_id"]);
            Assert.ThrowsExactly<InvalidDataException>(() => page.Receive(Reply(old)));
            using var action = CancellationTokenSource.CreateLinkedTokenSource(token);
            var click = page.CallAsync("click", new JObject(), action.Token);
            await BrowserUseWire.ReadAsync(peer, token);
            action.Cancel();
            Assert.AreEqual("page_timeout", (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => click)).Code);
            Assert.IsFalse(page.IsConnected);
        }

        [TestMethod]
        public async Task InstanceOpenClaimsOnePageForTheRequestedOrigin()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-browser-open-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var enrollment = new BrowserUseEnrollment(directory);
                var instance = Guid.NewGuid();
                var pipeName = "ytray-browser-open-" + instance.ToString("N");
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                using var peer = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                var accepting = pipe.WaitForConnectionAsync(deadline.Token);
                await peer.ConnectAsync(5_000, deadline.Token);
                await accepting;
                var hello = new JObject { ["version"] = 1, ["instance_id"] = instance.ToString("D"), ["managed_ticket"] = enrollment.Issue(Guid.NewGuid()), ["open_options"] = true };
                Assert.ThrowsExactly<InvalidDataException>(() => new BrowserUseInstanceConnection(pipe, hello, enrollment));
                hello["managed_ticket"] = enrollment.Issue(instance);
                using var connection = new BrowserUseInstanceConnection(pipe, hello, enrollment);
                var helloReceived = BrowserUseWire.ReadAsync(peer, deadline.Token);
                await connection.SendReadyAsync(deadline.Token);
                Assert.AreEqual("ready", (string?)(await helloReceived)["type"]);
                var receive = connection.ReceiveAsync(deadline.Token);
                var url = new Uri("https://example.test/search");
                var open = connection.OpenAsync(url, deadline.Token, background: true, groupName: "Task");
                var request = await BrowserUseWire.ReadAsync(peer, deadline.Token);
                var id = (string)request["id"]!;
                Assert.AreEqual(url.AbsoluteUri, (string?)request["params"]?["url"]);
                Assert.AreEqual(true, (bool?)request["params"]?["background"]);
                Assert.AreEqual("Task", (string?)request["params"]?["group_name"]);
                Assert.AreEqual("instance_busy", (await Assert.ThrowsExactlyAsync<BrowserUseException>(() => connection.OpenAsync(url, deadline.Token))).Code);
                Assert.IsFalse(connection.TryClaimPage(Guid.NewGuid().ToString("N"), "https://example.test"));
                Assert.IsFalse(connection.TryClaimPage(id, "https://other.test"));
                Assert.IsTrue(connection.TryClaimPage(id, "https://example.test"));
                Assert.IsFalse(connection.TryClaimPage(id, "https://example.test"));
                await BrowserUseWire.WriteAsync(peer, new JObject
                {
                    ["type"] = "response", ["id"] = id, ["result"] = new JObject { ["page_id"] = "p123" },
                }, deadline.Token);
                Assert.AreEqual((id, "p123"), await open);
                Assert.IsFalse(connection.TryClaimPage(id, "https://example.test"));
                // A bad reply terminates the reader deterministically. Windows can keep the read
                // pending when the async pipe peer is disposed from another thread.
                await BrowserUseWire.WriteAsync(peer, new JObject { ["type"] = "unexpected" }, deadline.Token);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => receive);
            }
            finally { Directory.Delete(directory, true); }
        }

        private static StringContent Json(JObject value) => new StringContent(value.ToString(Formatting.None), Encoding.UTF8, "application/json");
    }
}
