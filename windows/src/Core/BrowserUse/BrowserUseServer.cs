#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;
using YTray.Models;
using YTray.Native;
using HttpRequest = YTray.Core.SystemControl.ControlGateway.HttpRequest;
using HttpResponse = YTray.Core.SystemControl.ControlGateway.HttpResponse;

namespace YTray.Core.BrowserUse
{
    internal sealed class BrowserUseServer : IDisposable
    {
        internal const int Port = 51374;
        private const string Path = "/browser/mcp";
        private const int ConnectionLimit = 16;
        private const int SharedPageLimit = 16;
        private const int InstanceLimit = 16;
        private static readonly string[] ProtocolVersions = { "2025-11-25", "2025-06-18", "2025-03-26" };
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly SemaphoreSlim _connections = new SemaphoreSlim(ConnectionLimit);
        private readonly SemaphoreSlim _pipeConnections = new SemaphoreSlim(SharedPageLimit + InstanceLimit + 4);
        private readonly SemaphoreSlim _focus = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _fileApproval = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _automaticOpen = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _pageSlots = new SemaphoreSlim(SharedPageLimit);
        private readonly SemaphoreSlim _instanceSlots = new SemaphoreSlim(InstanceLimit);
        private readonly ConcurrentDictionary<string, BrowserUseSession> _sessions = new ConcurrentDictionary<string, BrowserUseSession>();
        private readonly ConcurrentDictionary<Guid, BrowserUseInstanceConnection> _instances = new ConcurrentDictionary<Guid, BrowserUseInstanceConnection>();
        // A physical disconnect can only restore previously live grants once.
        // Never retain captures, selected nodes, approvals or pending calls.
        private readonly List<(Guid Instance, string Channel, string Url, string? Group)> _resumable = new();
        private readonly BrowserUseWorkflow _workflow = new BrowserUseWorkflow();
        private readonly BrowserUseElicitation _elicitation = new BrowserUseElicitation();
        private readonly TcpListener _listener;
        private readonly BrowserUseNativeHost? _host;
        private readonly string _authorization;
        private readonly BrowserUseEnrollment? _enrollment;
        private readonly InstanceStore? _store;
        private readonly Dispatcher? _dispatcher;
        private readonly string _pageIdPrefix = "p" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-";
        private long _nextPageId;
        private BrowserUseSession? _focusedPage;
        internal string Endpoint { get; }
        internal int BoundPort { get; }
        internal string ConfigurationJSON => new JObject
        {
            ["mcpServers"] = new JObject
            {
                ["ytray-browser"] = new JObject
                {
                    ["type"] = "http", ["url"] = Endpoint,
                    ["headers"] = new JObject { ["Authorization"] = _authorization },
                },
            },
        }.ToString(Formatting.Indented);

        internal BrowserUseServer(string directory, string executable, int port = Port,
            string? accessToken = null, BrowserUseEnrollment? enrollment = null, InstanceStore? store = null)
        {
            _authorization = "Bearer " + (accessToken ?? ControlJson.Secret());
            _enrollment = enrollment;
            _store = store;
            _dispatcher = store == null ? null : Dispatcher.CurrentDispatcher;
            _listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                McpListener.Start(_listener, ConnectionLimit);
                BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                Endpoint = "http://127.0.0.1:" + BoundPort + Path;
                if (!string.IsNullOrEmpty(executable))
                {
                    _host = new BrowserUseNativeHost(directory, executable, BoundPort);
                    _host.Register();
                }
                _ = Task.Run(AcceptHttpAsync);
                _ = Task.Run(AcceptBrowserAsync);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private async Task AcceptHttpAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    if (_connections.Wait(0)) _ = HandleClientAsync(client);
                    else client.Dispose();
                }
                catch (Exception) when (_shutdown.IsCancellationRequested) { return; }
                catch (SocketException error) { DiagnosticLog.Error("browser-use.http.accept", error); return; }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                using var close = deadline.Token.Register(client.Close);
                try
                {
                    var stream = client.GetStream();
                    var request = await ControlGateway.ReadAsync(stream, deadline.Token).ConfigureAwait(false);
                    deadline.CancelAfter(TimeSpan.FromSeconds(70));
                    var result = await HandleRequestAsync(stream, request, deadline).ConfigureAwait(false);
                    if (result != null)
                        await ControlGateway.WriteAsync(stream, result, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is OperationCanceledException) { }
                catch (Exception error) { DiagnosticLog.Error("browser-use.http.request", error); }
                finally { _connections.Release(); }
            }
        }

        private async Task AcceptBrowserAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = CreatePipe();
                    // Closing the async pipe cancels overlapped I/O. Passing the
                    // same cancellation to the pipe can race CancelIoEx with disposal.
                    using (var stop = _shutdown.Token.Register(pipe.Dispose))
                        await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                    if (!_pipeConnections.Wait(0)) continue;
                    _ = HandleBrowserAsync(pipe);
                    pipe = null;
                }
                catch (Exception) when (_shutdown.IsCancellationRequested) { return; }
                catch (Exception error) { DiagnosticLog.Error("browser-use.pipe.accept", error); return; }
                finally { pipe?.Dispose(); }
            }
        }

        private NamedPipeServerStream CreatePipe()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("无法识别当前 Windows 用户");
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(BrowserUseNativeHost.PipeName(BoundPort), PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                4096, 4096, security);
        }

        private async Task HandleBrowserAsync(NamedPipeServerStream pipe)
        {
            BrowserUseSession? session = null;
            using (pipe)
            using (_shutdown.Token.Register(pipe.Dispose))
            {
                try
                {
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        using var abort = deadline.Token.Register(pipe.Dispose);
                        var share = await BrowserUseWire.ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false);
                        if ((string?)share["type"] == "instance")
                        {
                            abort.Dispose();
                            await HandleInstanceAsync(pipe, share, deadline.Token).ConfigureAwait(false);
                            return;
                        }
                        session = RegisterPage(pipe, share);
                        await session.SendReadyAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    await session.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is OperationCanceledException) { }
                catch (InvalidDataException error) when (session == null)
                {
                    DiagnosticLog.Warning("browser-use.pipe.enrollment", error.Message);
                    try
                    {
                        await BrowserUseWire.WriteAsync(pipe, new JObject { ["type"] = "rejected" },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception) { /* the browser already closed */ }
                }
                catch (Exception error) { DiagnosticLog.Error("browser-use.pipe.session", error); }
                finally
                {
                    session?.Dispose();
                    if (session != null) RemovePage(session);
                    _pipeConnections.Release();
                }
            }
        }

        private BrowserUseSession RegisterPage(NamedPipeServerStream pipe, JObject share,
            BrowserUseInstanceConnection? connection = null, string? channel = null)
        {
            if (!_pageSlots.Wait(0)) throw new InvalidDataException("The Browser Use page limit has been reached.");
            try
            {
                var pageId = _pageIdPrefix + Interlocked.Increment(ref _nextPageId).ToString(CultureInfo.InvariantCulture);
                var page = new BrowserUseSession(pipe, share, pageId, _enrollment, connection, channel,
                    connection == null ? null : () => ReleaseChannel(connection, channel!));
                if (share["resume_channel"] != null)
                {
                    var previous = BrowserUseSession.ReadString(share, "resume_channel", 32);
                    lock (_resumable)
                    {
                        if (connection == null || page.OpenRequestId != null || page.OpenerActionId != null
                            || !_resumable.Remove((connection.Id, previous, (string)share["url"]!, (string?)share["group_id"])))
                            throw new InvalidDataException("The previous page grant is no longer valid.");
                    }
                }
                if (page.OpenRequestId is string openId && (!page.Managed
                    || !_instances.TryGetValue(page.InstanceId, out var instance)
                    || (instance.SupportsChannels && instance != connection)
                    || !instance.TryClaimPage(openId, page.Origin)))
                    throw new InvalidDataException("This tab does not match a pending Browser Use request.");
                if (!_sessions.TryAdd(page.Id, page)) throw new InvalidDataException("Duplicate Browser Use page");
                return page;
            }
            catch { _pageSlots.Release(); throw; }
        }

        private void RemovePage(BrowserUseSession page)
        {
            if (!_sessions.TryRemove(page.Id, out _)) return;
            _workflow.Disconnected(page, _sessions.Values);
            _pageSlots.Release();
        }

        private void ReleaseChannel(BrowserUseInstanceConnection connection, string channel)
        {
            if (!connection.Pages.TryRemove(channel, out var page)) return;
            RemovePage(page);
            if (connection.IsConnected) _ = NotifyClosedAsync(connection, channel);
        }

        private static async Task NotifyClosedAsync(BrowserUseInstanceConnection connection, string channel)
        {
            try
            {
                await connection.WriteAsync(new JObject { ["channel"] = channel, ["type"] = "closed" },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { connection.Dispose(); }
        }

        private async Task RoutePageAsync(NamedPipeServerStream pipe, BrowserUseInstanceConnection connection,
            string channel, JObject message)
        {
            if (connection.Pages.TryGetValue(channel, out var page))
            {
                if ((string?)message["type"] == "close") { page.Dispose(); return; }
                try { page.Receive(message); }
                catch (InvalidDataException) { page.Dispose(); }
                return;
            }
            // Ignore late responses after a single page was revoked or timed out.
            if ((string?)message["type"] != "share") return;
            try { page = RegisterPage(pipe, message, connection, channel); }
            catch (InvalidDataException)
            {
                await connection.WriteAsync(new JObject { ["type"] = "rejected", ["channel"] = channel },
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }
            // Only this connection's single reader can add channels.
            connection.Pages[channel] = page;
            await page.SendReadyAsync(CancellationToken.None).ConfigureAwait(false);
        }

        private async Task HandleInstanceAsync(NamedPipeServerStream pipe, JObject hello, CancellationToken handshake)
        {
            var connection = new BrowserUseInstanceConnection(pipe, hello, _enrollment);
            if (!_instanceSlots.Wait(0)) throw new InvalidDataException("The Browser Use instance limit has been reached.");
            var added = false;
            try
            {
                added = _instances.TryAdd(connection.Id, connection);
                if (!added) throw new InvalidDataException("This browser instance is already connected.");
                using (handshake.Register(pipe.Dispose)) await connection.SendReadyAsync(CancellationToken.None).ConfigureAwait(false);
                await connection.ReceiveAsync(CancellationToken.None,
                    (channel, message) => RoutePageAsync(pipe, connection, channel, message)).ConfigureAwait(false);
            }
            finally
            {
                connection.Dispose();
                if (added)
                {
                    var pages = connection.Pages.ToArray();
                    lock (_resumable)
                    {
                        _resumable.RemoveAll(item => item.Instance == connection.Id);
                        foreach (var pair in pages)
                        {
                            var page = pair.Value;
                            if (!page.IsConnected || !_workflow.CanReconnect(page)) continue;
                            var info = page.Info;
                            _resumable.Add((connection.Id, pair.Key, (string)info["url"]!, (string?)info["group_id"]));
                        }
                        if (_resumable.Count > SharedPageLimit * InstanceLimit)
                            _resumable.RemoveRange(0, _resumable.Count - SharedPageLimit * InstanceLimit);
                    }
                    foreach (var pair in pages) pair.Value.Dispose();
                    _instances.TryRemove(connection.Id, out _);
                }
                _instanceSlots.Release();
            }
        }

        private async Task<HttpResponse?> HandleRequestAsync(Stream stream, HttpRequest request, CancellationTokenSource deadline)
        {
            var cancellation = deadline.Token;
            if (request.Path != Path) return new HttpResponse(404, "");
            var host = new Uri(Endpoint).Authority;
            if (!string.Equals(request.Header("Host"), host, StringComparison.OrdinalIgnoreCase) || request.Header("Origin") != null)
                return new HttpResponse(403, "");
            if (!ControlJson.EqualSecret(request.Header("Authorization") ?? "", _authorization))
                return new HttpResponse(401, "", new System.Collections.Generic.Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" });
            var session = request.Header(BrowserUseElicitation.SessionHeader);
            var client = session == null ? new BrowserUseClient() : _elicitation.TouchSession(session);
            if (client == null) return new HttpResponse(404, "");
            if (request.Method == "DELETE" && session != null)
            {
                _elicitation.CloseSession(session);
                return new HttpResponse(200, "");
            }
            if (request.Method != "POST")
                return new HttpResponse(405, "", new System.Collections.Generic.Dictionary<string, string> { ["Allow"] = "POST, DELETE" });
            var mediaType = request.Header("Content-Type")?.Split(';')[0].Trim();
            if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return new HttpResponse(415, "");

            JObject rpc;
            try { rpc = JObject.Parse(request.Body); }
            catch (JsonException) { return Error(null, -32700, "Parse error", 400); }
            var id = rpc["id"];
            if (rpc["jsonrpc"]?.Type != JTokenType.String || (string?)rpc["jsonrpc"] != "2.0"
                || (id != null && id.Type != JTokenType.String && id.Type != JTokenType.Integer))
                return Error(null, -32600, "Invalid request", 400);
            var method = rpc["method"]?.Type == JTokenType.String ? (string?)rpc["method"] : null;
            var protocol = request.Header("MCP-Protocol-Version");
            if (method != "initialize" && protocol != null && !ProtocolVersions.Contains(protocol))
                return Error(id, -32600, "Unsupported MCP protocol version", 400);
            if (method == null)
                return rpc["method"] == null && _elicitation.Receive(session, rpc) ? new HttpResponse(202, "")
                    : Error(null, -32600, "Invalid or expired MCP response", 400);
            if (id == null)
            {
                if (method == "notifications/cancelled" && rpc["params"] is JObject notification
                    && notification["requestId"] is JToken requestId
                    && client.Waits.TryGetValue(requestId.ToString(Formatting.None), out var wait))
                    wait.TrySetResult(true);
                return new HttpResponse(202, "");
            }
            if (rpc["params"] != null && !(rpc["params"] is JObject))
                return Error(id, -32602, "params must be an object");
            var parameters = rpc["params"] as JObject ?? new JObject();
            string? newSession = null;
            JObject result;
            switch (method)
            {
                case "initialize":
                    var requested = parameters["protocolVersion"]?.Type == JTokenType.String
                        ? (string?)parameters["protocolVersion"] : null;
                    var negotiated = requested != null && ProtocolVersions.Contains(requested) ? requested : ProtocolVersions[0];
                    result = new JObject
                    {
                        ["protocolVersion"] = negotiated,
                        ["capabilities"] = new JObject { ["tools"] = new JObject() },
                        ["serverInfo"] = new JObject { ["name"] = "ytray-browser", ["title"] = "YTray 浏览器", ["version"] = YTrayBuildInfo.Version },
                        ["instructions"] = "For an existing browser start with browser_list_pages {}. For new drafts open a fresh editor with new_draft=true. Check detail=editor before typing. After changes, use the returned observation.editors and draft_state when present. Read again for pending uploads, incomplete evidence or changes. Only start with a blank body and title. Use browser_type separately, format=markdown for rich bodies, plain Markdown for source. Stop writes on conflicts. For visible new tabs set background=false and verify observation.visibility. New tabs group by MCP session. Omit group fields unless the user requests a specific group. Specify task_id only to separate concurrent tasks. Reuse the returned instance and page. Actions include a fresh observation by default. Use its capture_id, nodes and text to continue or verify without redundant reads. If truncated, read only what is missing. Re-observe after navigation, errors or user handoff. Never repeat an uncertain write. Page changes do not prove persistence. Verify saves by reading back the stored record. For local files observe the target, request one authorized batch via browser_request_files, wait for its in-chat approval, then use browser_set_files in the same session. Do not approve, ask separately, or retry a denial. Never switch profiles or activate windows without permission. When a new result page already shows the saved record, check it directly. Use browser_verify_action for unresolved outcomes. Use browser_request_handoff and browser_wait_handoff for manual steps.",
                    };
                    result["instructions"] = (string?)result["instructions"] + " " + BrowserUseTools.HandoffInstructions;
                    newSession = _elicitation.OpenSession(parameters["capabilities"] as JObject ?? new JObject(), negotiated);
                    if (newSession != null && parameters["clientInfo"] is JObject info && info["name"]?.Type == JTokenType.String
                        && _elicitation.TouchSession(newSession) is BrowserUseClient opened)
                    {
                        var name = new string(((string)info["name"]!).Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
                        if (name.Length > 0) opened.DisplayName = name;
                    }
                    break;
                case "ping": result = new JObject(); break;
                case "tools/list": result = new JObject { ["tools"] = BrowserUseTools.Definitions.DeepClone() }; break;
                case "tools/call":
                    var streaming = false;
                    async Task<bool> AskFiles(BrowserUseSession page, string[] paths)
                    {
                        using var prompt = _elicitation.TryBegin(session, request.Header("Accept"), null)
                            ?? throw new BrowserUseException("file_approval_unavailable", "Use a client with MCP form elicitation. No files were read. Do not retry automatically.");
                        streaming = true;
                        return await AskFilesAsync(stream, prompt, page, paths, deadline).ConfigureAwait(false);
                    }
                    var key = id.ToString(Formatting.None);
                    TaskCompletionSource<bool>? waitSignal = null;
                    if (parameters["name"]?.Type == JTokenType.String && (string?)parameters["name"] == "browser_observe" && parameters["arguments"] is JObject args && args["wait_for"] != null)
                    {
                        waitSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (!client.Waits.TryAdd(key, waitSignal)) return Error(id, -32600, "Duplicate request ID");
                    }
                    try { result = await CallToolAsync(parameters, client, AskFiles, cancellation, waitSignal?.Task).ConfigureAwait(false); }
                    finally { if (waitSignal != null) client.Waits.TryRemove(key, out _); }
                    RecordToolActivity(parameters, result, client);
                    if (result["structuredContent"] is JObject content && content["observation"] is JObject inline)
                        client.Project(inline, "full", null);
                    if (streaming)
                    {
                        await BrowserUseElicitation.WriteEventAsync(stream, RpcResult(id, result), cancellation).ConfigureAwait(false);
                        return null;
                    }
                    if (parameters["name"]?.Type == JTokenType.String && BrowserUseTools.AllowsHandoffPrompt((string?)parameters["name"])
                        && result["structuredContent"] is JObject handoff && handoff["handoff_id"]?.Type == JTokenType.String)
                    {
                        if (await TryWriteHandoffPromptAsync(stream, request, id, handoff, deadline).ConfigureAwait(false))
                            return null;
                        result = BrowserUseTools.HandoffResult(handoff);
                    }
                    break;
                default: return Error(id, -32601, "Method not found");
            }
            var response = Json(RpcResult(id, result));
            if (newSession != null) response.Headers[BrowserUseElicitation.SessionHeader] = newSession;
            return response;
        }

        private async Task<bool> TryWriteHandoffPromptAsync(Stream stream, HttpRequest request, JToken callId, JObject handoff, CancellationTokenSource deadline)
        {
            var cancellation = deadline.Token;
            var id = handoff.Value<string>("handoff_id")!;
            if (_workflow.GetHandoffSignals(id) is not { } signals) return false;
            using var prompt = _elicitation.TryBegin(request.Header(BrowserUseElicitation.SessionHeader), request.Header("Accept"), id);
            if (prompt == null) return false;

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var disconnected = WaitForDisconnectAsync(stream, waiting.Token);
            try
            {
                await Task.WhenAny(signals.Ready, prompt.Reply.Task, disconnected).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (!signals.Ready.IsCompleted || prompt.Reply.Task.IsCompleted || disconnected.IsCompleted) return false;
                handoff["state"] = "waiting_for_user";
                if (signals.Finished.IsCompleted)
                {
                    SetHandoffOutcome(handoff, signals.Finished.Result);
                    return false;
                }

                await BrowserUseElicitation.SendAsync(stream, prompt, BrowserUseElicitation.FormRequest(prompt, handoff), cancellation).ConfigureAwait(false);
                handoff["elicitation_sent"] = true;
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                var settled = Task.WhenAny(signals.Finished, prompt.Reply.Task, disconnected);
                while (!settled.IsCompleted)
                {
                    var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), waiting.Token);
                    if (await Task.WhenAny(settled, heartbeat).ConfigureAwait(false) == settled) break;
                    cancellation.ThrowIfCancellationRequested();
                    await BrowserUseElicitation.KeepAliveAsync(stream, cancellation).ConfigureAwait(false);
                }

                cancellation.ThrowIfCancellationRequested();
                var completed = await settled.ConfigureAwait(false);
                if (completed == disconnected) return true;
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                if (completed == prompt.Reply.Task && await prompt.Reply.Task.ConfigureAwait(false))
                    await ResumeConfirmedHandoffAsync(id, handoff, cancellation).ConfigureAwait(false);
                if (signals.Finished.IsCompleted) SetHandoffOutcome(handoff, signals.Finished.Result);
                await BrowserUseElicitation.WriteEventAsync(stream, RpcResult(callId, BrowserUseTools.HandoffResult(handoff)), cancellation)
                    .ConfigureAwait(false);
                return true;
            }
            finally { waiting.Cancel(); }
        }

        private static async Task WaitForDisconnectAsync(Stream stream, CancellationToken cancellation)
        {
            try { await stream.ReadAsync(new byte[1], 0, 1, cancellation).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is OperationCanceledException) { }
        }

        private async Task ResumeConfirmedHandoffAsync(string id, JObject handoff, CancellationToken cancellation)
        {
            try
            {
                await ResumeHandoffAsync(id, cancellation).ConfigureAwait(false);
                SetHandoffOutcome(handoff, "resumed");
            }
            catch (BrowserUseException error) when (error.Code == "verification_pending")
            {
                handoff["user_message"] = error.Message;
            }
            catch (BrowserUseException error)
            {
                handoff["code"] = error.Code;
                handoff["message"] = error.Message;
                handoff["state"] = "resume_failed";
                handoff["user_message"] = "原浏览器标签页已无法继续，请重新选择目标页面。";
            }
        }

        private static void SetHandoffOutcome(JObject handoff, string outcome)
        {
            handoff["state"] = outcome;
            if (outcome == "resume_failed")
            {
                handoff["code"] = "handoff_page_unavailable";
                handoff["user_message"] = "原浏览器标签页已无法继续，请重新选择目标页面。";
                return;
            }
            if (outcome == "resumed") handoff["requires_observation"] = true;
            handoff["requires_user_action"] = false;
            handoff.Remove("code");
            handoff.Remove("user_message");
            if (outcome == "stopped")
            {
                handoff["code"] = "task_stopped";
                handoff["message"] = "The user stopped this task. Do not continue.";
            }
        }

        private void RecordToolActivity(JObject parameters, JObject result, BrowserUseClient client)
        {
            if (_dispatcher == null || _dispatcher.HasShutdownStarted) return;
            var args = parameters["arguments"] as JObject;
            var content = result["structuredContent"] as JObject;
            var pageId = args?["page_id"] ?? content?["page_id"];
            Guid? id = null;
            if (pageId?.Type == JTokenType.String && _sessions.TryGetValue((string)pageId!, out var page) && page.Managed)
                id = page.InstanceId;
            else if (Guid.TryParse((args?["instance_id"] ?? content?["instance_id"])?.ToString(), out var instance))
                id = instance;
            var name = parameters["name"]?.Type == JTokenType.String ? (string?)parameters["name"] : null;
            var action = McpToolTitles.Title(name ?? "MCP");
            var succeeded = result["isError"]?.Value<bool>() != true;
            _dispatcher.BeginInvoke(new Action(() => _store?.RecordBrowserActivity(id, client.ActivityId, client.DisplayName, action, succeeded)));
        }

        private async Task<JObject> CallToolAsync(JObject parameters, BrowserUseClient client,
            Func<BrowserUseSession, string[], Task<bool>> askFiles, CancellationToken cancellation, Task? stopWaiting)
        {
            try
            {
                var (method, arguments) = BrowserUseTools.Parse(parameters);
                if (method == "list_pages")
                {
                    var instance = arguments["instance_id"] is JToken id ? Guid.Parse((string)id!) : (Guid?)null;
                    var group = (string?)arguments["group_id"];
                    var pages = new JArray(_sessions.Values.Where(page => page.IsConnected
                            && (instance == null || page.InstanceId == instance)).OrderBy(page => page.Id.Length)
                        .ThenBy(page => page.Id, StringComparer.Ordinal).Select(page => page.Info)
                        .Where(info => group == null || string.Equals((string?)info["group_id"], group, StringComparison.OrdinalIgnoreCase)));
                    if (group != null)
                    {
                        foreach (var info in pages)
                        {
                            info["requires_observation"] = true;
                            if (_workflow.LastAction((string)info["page_id"]!) is JObject action) info["last_action"] = action;
                        }
                    }
                    return BrowserUseTools.Result(new JObject
                    {
                        ["pages"] = pages,
                        ["hint"] = pages.Count == 0
                            ? group != null ? "Group unavailable. List shared pages before continuing. Do not replay writes."
                            : "Check browser_list_instances once. If extension_ready=false, wait for instance synchronization to finish before considering a restore in YTray. Do not switch profiles. If connected, open an HTTP(S) tab. For an unmanaged browser, use Share this page."
                            : group == null ? "Only shared tabs are listed. Restored background tabs may be absent. For a missing site, use browser_open with a confirmed URL in the same instance." : null,
                    });
                }
                if (method == "list_runtimes" || method == "list_instances" || method == "list_environments" || method == "open")
                {
                    var store = _store ?? throw new BrowserUseException("instance_management_unavailable", "This MCP server is not attached to YTray instance management.");
                    if (method == "open")
                    {
                        if ((bool?)arguments["new_draft"] == true)
                        {
                            if (client.Expires == default)
                                throw new BrowserUseException("session_required", "Initialize and reuse an MCP session for new_draft.");
                            client.NewDraft = true;
                        }
                        arguments.Remove("new_draft");
                        var startedAt = Stopwatch.GetTimestamp();
                        var opened = await client.OpenAsync(arguments, async input =>
                        {
                            // A client can leave grouping to the host. A popup still
                            // belongs to the click's scope, never a new site group.
                            if (input["switch_action_id"] is JValue follow && input["group_id"] == null)
                            {
                                var click = _workflow.FindAction((string)follow!);
                                if (click.Method != "click" || click.InstanceId != Guid.Parse((string)input["instance_id"]!)
                                    || !_sessions.TryGetValue(click.PageId, out var source) || !source.IsConnected
                                    || source.WorkflowScope != click.Scope || source.DocumentVersion != click.DocumentVersion)
                                    throw new BrowserUseException("target_unavailable", "The editor switch source is no longer available.");
                                if (source.Info["group_id"] is JValue sourceGroup)
                                    input["group_id"] = sourceGroup.DeepClone();
                            }
                            var group = (string?)input["group_id"];
                            using var operation = group == null ? null : _workflow.Enter(BrowserUseWorkflow.GroupScope(
                                Guid.Parse((string)input["instance_id"]!), Guid.Parse(group)));
                            return await OpenPageAsync(store, input, cancellation).ConfigureAwait(false);
                        }, cancellation).ConfigureAwait(false);
                        var openedPage = FindPage((string)opened["page_id"]!);
                        var action = _workflow.Start(openedPage, method, startedAt);
                        _workflow.Complete(action, opened, null);
                        if (client.NewDraft) opened["new_draft"] = true;
                        opened["action_id"] = action.Id;
                        return await FinishPageActionAsync(openedPage, opened, TakeObservation(arguments), null, cancellation).ConfigureAwait(false);
                    }
                    var list = await OnDispatcherAsync(() => method switch
                    {
                        "list_runtimes" => new JObject { ["runtimes"] = new JArray(store.Runtimes.Select(runtime => McpServer.RuntimeJson(runtime, store.DefaultRuntime?.Id))) },
                        "list_environments" => new JObject { ["environments"] = new JArray(store.BrowserEnvironments.Select(environment => new JObject {
                            ["environment_id"] = environment.Id, ["name"] = environment.Name, ["runtime_id"] = environment.RuntimeId,
                            ["language"] = environment.RandomizeOnLaunch ? null : environment.Language,
                            ["timezone"] = environment.RandomizeOnLaunch ? null : environment.TimeZone,
                            ["randomize_on_launch"] = environment.RandomizeOnLaunch, ["network"] = environment.Network.ToString()
                        })) },
                        _ => new JObject { ["instances"] = new JArray(store.RunningInstances.Select(DescribeInstance)) },
                    }, cancellation).ConfigureAwait(false);
                    return BrowserUseTools.Result(list);
                }
                if (method == "verify_action")
                {
                    var verification = await VerifyActionAsync(arguments, cancellation).ConfigureAwait(false);
                    return BrowserUseTools.Result(verification, verification["code"] != null);
                }
                if (method == "wait_handoff")
                    return BrowserUseTools.Result(await _workflow.WaitForHandoffAsync((string)arguments["handoff_id"]!, cancellation).ConfigureAwait(false));
                if (method == "observe_selection")
                {
                    var selection = (string)arguments["selection_id"]!;
                    var selected = _sessions.Values.FirstOrDefault(page => page.HasSelection(selection))
                        ?? throw new BrowserUseException("stale_selection", "The selected element has expired. Ask the user to select it again.");
                    using var reading = _workflow.Enter(selected.WorkflowScope);
                    var observation = await selected.CallAsync(method, arguments, cancellation).ConfigureAwait(false);
                    observation["page_id"] = selected.Id;
                    return PageResult(selected, observation);
                }
                var session = FindPage((string)arguments["page_id"]!);
                if (method == "request_handoff")
                {
                    var handoff = _workflow.RequestHandoff(session, (string)arguments["reason"]!, (string?)arguments["challenge"]);
                    handoff["handoff_id"] = handoff["id"]!.DeepClone();
                    return BrowserUseTools.HandoffResult(handoff);
                }
                client.ProtectDraft(method, arguments, session.SupportsNewDraft);
                if (method == "observe" && arguments["query"] != null && !session.SupportsTargetedObservation)
                    throw new BrowserUseException("extension_update_required", "Update the extension or observe without query.");
                if (method == "observe" && (int?)arguments["frame_id"] > 0 && !session.SupportsFrameCapture)
                    throw new BrowserUseException("extension_update_required", "Update the browser extension to observe frames.");
                if (method is "request_files" or "set_files" && !session.SupportsFiles)
                    throw new BrowserUseException("file_transfer_unavailable", "Use an updated extension in a browser launched by YTray.");
                if (method == "request_files")
                    return await RequestFilesAsync(session, client, arguments, askFiles, cancellation).ConfigureAwait(false);
                if (method == "set_files" && !session.OwnsFiles(client, arguments["file_ids"]!))
                    throw new BrowserUseException("files_expired", "Use files approved for this page in the same MCP session.");
                if (method == "type" && arguments["format"] != null && !session.SupportsMarkdownPaste)
                    throw new BrowserUseException("extension_update_required", "Update the extension before pasting formatted Markdown.");
                if (method == "type" && (string?)arguments["mode"] == "append" && !session.SupportsAppend)
                    throw new BrowserUseException("extension_update_required", "Update the extension before appending text.");
                if (method == "fill" && !session.SupportsFill)
                    throw new BrowserUseException("extension_update_required", "Use browser_type individually or update the managed extension.");
                if ((method == "observe" && (string?)arguments["detail"] == "editor")
                    || (method == "click" && (bool?)arguments["draft_only"] == true))
                    arguments["editor_scope"] = client.EditorScope;
                if (method is "click" or "type" or "fill" or "scroll" or "set_files")
                {
                    return await RunPageActionAsync(session, method, arguments, cancellation).ConfigureAwait(false);
                }
                using var availability = _workflow.Enter(session.WorkflowScope);
                var detail = (string?)arguments["detail"] ?? "full";
                var since = (string?)arguments["since_capture"];
                // An older extension may ignore the hint. Project still enforces the requested detail.
                if (detail != "summary" && detail != "editor") arguments.Remove("detail");
                arguments.Remove("since_capture");
                if (method == "observe") arguments["document_scope"] = true;
                var result = method == "focus"
                    ? await FocusPageAsync(session, arguments, cancellation).ConfigureAwait(false)
                    : await session.CallAsync(method, arguments, cancellation, stopWaiting: stopWaiting).ConfigureAwait(false);
                result["page_id"] = session.Id;
                if (method == "observe")
                {
                    var scope = arguments["query"] != null ? "query:" + arguments["query"]
                        : arguments["wait_for"] != null ? "wait:" + arguments["wait_for"] : "";
                    if (session.HandoffGeneration != 0) scope = session.HandoffGeneration.ToString(CultureInfo.InvariantCulture) + "/" + scope;
                    var standalone = result["verification_required"] == null && result["code"] == null && result["action_id"] == null;
                    client.Project(result, detail, since, scope, takeOwnership: standalone);
                    if (standalone) return BrowserUseTools.Result(result, serializeObservation: true);
                }
                return PageResult(session, result);
            }
            catch (BrowserUseException error)
            {
                if (error.HandoffId != null && parameters["name"]?.Type == JTokenType.String
                    && BrowserUseTools.AllowsHandoffPrompt((string?)parameters["name"]) && _workflow.FindHandoff(error.HandoffId) is JObject handoff)
                {
                    handoff["handoff_id"] = error.HandoffId;
                    handoff["code"] = error.Code;
                    return BrowserUseTools.HandoffResult(handoff);
                }
                var failure = new JObject { ["code"] = error.Code, ["message"] = error.Message };
                if (error.InstanceId is Guid instanceId) failure["instance_id"] = instanceId.ToString("D");
                if (error.HandoffId != null) failure["handoff_id"] = error.HandoffId;
                return BrowserUseTools.Result(failure, true);
            }
        }

        private static async Task<bool> AskFilesAsync(Stream stream, BrowserUseElicitation.Prompt prompt,
            BrowserUseSession page, string[] paths, CancellationTokenSource deadline)
        {
            var cancellation = deadline.Token;
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var disconnected = WaitForDisconnectAsync(stream, waiting.Token);
            try
            {
                await BrowserUseElicitation.SendAsync(stream, prompt, BrowserUseElicitation.FileForm(page.Origin, paths), cancellation)
                    .ConfigureAwait(false);
                // The client pauses its active tool timeout while the user decides.
                deadline.CancelAfter(TimeSpan.FromMinutes(6));
                var expired = Task.Delay(TimeSpan.FromMinutes(5), waiting.Token);
                var settled = Task.WhenAny(prompt.Reply.Task, disconnected, expired);
                while (!settled.IsCompleted)
                {
                    if (await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(15), waiting.Token)).ConfigureAwait(false) == settled) break;
                    cancellation.ThrowIfCancellationRequested();
                    await BrowserUseElicitation.KeepAliveAsync(stream, cancellation).ConfigureAwait(false);
                }
                cancellation.ThrowIfCancellationRequested();
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                if (await settled.ConfigureAwait(false) == expired)
                    throw new BrowserUseException("file_approval_expired", "File approval expired. Do not retry automatically.");
                return !disconnected.IsCompleted && await prompt.Reply.Task.ConfigureAwait(false);
            }
            finally { waiting.Cancel(); }
        }

        private async Task<JObject> RequestFilesAsync(BrowserUseSession page, BrowserUseClient client, JObject args,
            Func<BrowserUseSession, string[], Task<bool>> askFiles, CancellationToken cancellation)
        {
            var paths = args["paths"]!.Values<string>().Select(path => path!).ToArray();
            var capture = (string)args["capture_id"]!;
            using (_workflow.Enter(page.WorkflowScope)) page.RequireCapture(capture, client);
            if (!_fileApproval.Wait(0))
                throw new BrowserUseException("file_approval_unavailable", "Another file request is pending.");
            try
            {
                var result = await BrowserUseFiles.ShareAsync(paths, capture, async () =>
                {
                    var approved = _store == null
                        ? await askFiles(page, paths).ConfigureAwait(false)
                        : await OnDispatcherAsync(() => _store.SystemControl.ConfirmFileAccessAsync(() => askFiles(page, paths)), cancellation).Unwrap().ConfigureAwait(false);
                    if (approved)
                    {
                        using (_workflow.Enter(page.WorkflowScope)) page.RequireCapture(capture, client);
                    }
                    return approved;
                }, async chunk =>
                {
                    using var operation = _workflow.Enter(page.WorkflowScope);
                    return await page.CallAsync("file_chunk", chunk, cancellation).ConfigureAwait(false);
                }, cancellation).ConfigureAwait(false);
                page.RecordFiles(client, result["files"]!);
                return PageResult(page, result);
            }
            finally { _fileApproval.Release(); }
        }

        private static async Task<bool> HasVerificationAsync(BrowserUseSession page, CancellationToken cancellation) =>
            (string?)(await page.CallAsync("check_verification", new JObject(), cancellation).ConfigureAwait(false))["verification_required"] == "slider";

        private JObject PageResult(BrowserUseSession page, JObject result)
        {
            result["page_id"] = page.Id;
            if (!page.SupportsVerificationHandoff || (string?)result["verification_required"] != "slider")
                return BrowserUseTools.Result(result, result["code"] != null);
            var handoff = _workflow.RequestHandoff(page, "verification", "slider");
            handoff["handoff_id"] = handoff["id"]!.DeepClone();
            if (result["status"] != null || result["group_id"] != null)
                handoff["action_dispatched"] = true;
            if (result["action_id"] != null) handoff["action_id"] = result["action_id"]!.DeepClone();
            return BrowserUseTools.HandoffResult(handoff);
        }

        private BrowserUseSession FindPage(string id) => _sessions.TryGetValue(id, out var page) && page.IsConnected
            ? page
            : throw new BrowserUseException("page_not_shared", "The page is not shared. List the currently shared pages.");

        internal static JObject? TakeObservation(JObject args)
        {
            var observe = (bool?)args["observe_after"] != false || args["wait_for"] != null;
            args.Remove("observe_after");
            if (!observe) return null;
            var request = new JObject();
            if (args["switch_action_id"] != null) request["detail"] = "editor";
            // Only a protected write carries the server-owned draft scope.
            // Capture the same editor and frame as an explicit read would.
            if ((string?)args["draft_scope"] is string scope)
            {
                request["detail"] = "editor";
                request["draft_scope"] = scope;
                request["editor_scope"] = scope;
            }
            if (args["wait_for"] != null) request["wait_for"] = args["wait_for"]!.DeepClone();
            args.Remove("wait_for");
            return request;
        }

        private async Task<JObject> FinishPageActionAsync(BrowserUseSession page, JObject result, JObject? request,
            string? capture, CancellationToken cancellation)
        {
            // A receipt survives a failed read. A fresh DOM snapshot cannot promote
            // a dispatch to a verified save, and never authorizes a replay.
            if (request == null || result["code"] != null || (result["switch_to"] != null && (string?)result["new_tab"] == "observed")
                || result["verification_required"] != null || result["handoff_id"] != null)
                return PageResult(page, result);
            if (result["switch_to"] != null) request["detail"] = "editor";
            var source = page;
            try
            {
                if ((string?)result["opened_page_id"] is string target)
                {
                    var opened = FindPage(target);
                    if (!page.Managed || !opened.Managed || opened.Id == page.Id || opened.InstanceId != page.InstanceId
                        || opened.OpenerActionId == null || opened.OpenerActionId != (string?)result["action_id"]
                        || opened.HasBeenObserved || (page.Info["group_id"] != null && opened.WorkflowScope != page.WorkflowScope))
                        throw new BrowserUseException("target_unavailable", "List shared pages to identify the opened tab.");
                    page = opened;
                    capture = null;
                }
                using var reading = _workflow.Enter(page.WorkflowScope);
                var view = await page.CallAsync("observe", request, cancellation, capture).ConfigureAwait(false);
                if (view["verification_required"] != null)
                    result["verification_required"] = view["verification_required"]!.DeepClone();
                else if (view["capture_id"] == null)
                    result["observation_error"] = "stale_document";
                else
                {
                    view["page_id"] = page.Id;
                    if (view["nodes"] is JArray nodes && nodes.Count > 24)
                    {
                        view["nodes"] = new JArray(nodes.Take(24));
                        view["truncated"] = true;
                    }
                    if ((string?)view["text"] is string text && text.Length > 1200)
                    {
                        view["text"] = text.Substring(0, char.IsHighSurrogate(text[1199]) ? 1199 : 1200);
                        view["truncated"] = true;
                    }
                    result["observation"] = view;
                }
            }
            catch (BrowserUseException error)
            {
                result["observation_error"] = error.Code;
                if (error.HandoffId != null) result["handoff_id"] = error.HandoffId;
            }
            return PageResult(result["verification_required"] != null ? page : source, result);
        }

        private async Task<JObject> RunPageActionAsync(BrowserUseSession page, string method, JObject arguments, CancellationToken cancellation)
        {
            var observe = TakeObservation(arguments);
            var capture = (string?)arguments["capture_id"] ?? page.CaptureId;
            var expected = arguments["expect"] as JObject;
            arguments.Remove("expect");
            if (expected != null && !page.SupportsActionEvidence)
                throw new BrowserUseException("extension_update_required", "Update the browser extension before clicking with expected results.");
            if (method == "type" && !page.SupportsActionEvidence
                && (arguments["input_method"] != null || (string?)arguments["mode"] == "insert"))
                throw new BrowserUseException("extension_update_required", "Update the browser extension to use native input.");

            BrowserUseWorkflow.ActionReceipt action;
            JObject result;
            using (var operation = _workflow.Enter(page.WorkflowScope))
            {
                var write = expected?.Value<bool>("require_readback") == true
                    || (string?)expected?["expected_request"]?["method"] is "POST" or "PUT" or "PATCH" or "DELETE";
                action = _workflow.Start(page, method, requireReadback: write);
                if (page.SupportsWorkflow) arguments["action_id"] = action.Id;
                try
                {
                    result = await page.CallAsync(method, arguments, cancellation).ConfigureAwait(false);
                    var blocked = (string?)result["verification_required"] == "slider";
                    _workflow.Complete(action, result, blocked && result["status"] == null ? "verification_required" : null,
                        verifying: expected != null && !blocked);
                    result.Remove("preview_ready");
                    result["action_id"] = action.Id;
                    if (blocked) return PageResult(page, result);
                }
                catch (BrowserUseException error) when (error.Code is "action_unconfirmed" or "page_timeout" or "page_disconnected")
                {
                    page.InvalidateCapture();
                    _workflow.Complete(action, null, error.Code);
                    return PageResult(page, IncompleteVerification(action, error));
                }
                catch (Exception error)
                {
                    _workflow.Complete(action, null, (error as BrowserUseException)?.Code ?? "page_operation_failed");
                    throw;
                }
            }
            if (expected == null) return await FinishPageActionAsync(page, result, observe, capture, cancellation).ConfigureAwait(false);

            expected["action_id"] = action.Id;
            JObject verification;
            try { verification = await VerifyActionAsync(expected, cancellation).ConfigureAwait(false); }
            catch (BrowserUseException error)
            {
                // The dispatch already returned. Preserve the receipt even if
                // the page disconnects or the user pauses before verification.
                verification = IncompleteVerification(action, error);
            }
            foreach (var property in verification.Properties())
                result[property.Name] = property.Value.DeepClone();
            return await FinishPageActionAsync(page, result, observe, capture, cancellation).ConfigureAwait(false);
        }

        private async Task<JObject> VerifyActionAsync(JObject arguments, CancellationToken cancellation)
        {
            var action = _workflow.FindAction((string)arguments["action_id"]!);
            BrowserUseSession page;
            var parameters = (JObject)arguments.DeepClone();
            long? readDocument = null;
            if ((string?)parameters["readback_action_id"] is string readbackId)
            {
                var readback = _workflow.FindAction(readbackId);
                page = FindPage(readback.LinkedPageId ?? readback.PageId);
                readDocument = readback.LinkedPageId == null ? readback.DocumentVersion : 0;
                var validDocument = page.DocumentVersion == readDocument
                    && (readback.LinkedPageId == null || (page.Managed && page.OpenerActionId == readback.Id));
                if (!_workflow.CanUseReadback(action, readback) || !validDocument || page.Id == action.PageId
                    || page.InstanceId != action.InstanceId || page.Origin != action.Origin
                    || (action.Scope != action.PageId && page.WorkflowScope != action.Scope))
                    throw new BrowserUseException("readback_unavailable", "Open a fresh read-only result page in this task after the verification result.");
                parameters.Remove("readback_action_id");
                parameters.Remove("expected_request");
                parameters.Remove("require_readback");
                parameters["action_id"] = readback.Id;
                parameters["opened_page"] = true;
            }
            else
            {
                page = FindPage(action.PageId);
                if (action.RequireReadback) parameters["require_readback"] = true;
                if (action.Method == "open")
                {
                    if (parameters["expected_request"] != null || parameters.Value<bool>("require_readback"))
                        throw new BrowserUseException("invalid_arguments", "Verify an opened page by its text or URL.");
                    parameters["opened_page"] = true;
                }
            }
            if (!page.SupportsActionEvidence)
                throw new BrowserUseException("extension_update_required", "Update the browser extension to verify action outcomes.");

            var result = new JObject
            {
                ["action_id"] = action.Id, ["page_id"] = action.PageId, ["status"] = "unverified",
                ["reason"] = "condition_not_observed",
            };
            if (page.Id != action.PageId) result["readback_page_id"] = page.Id;
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                using (var reading = _workflow.Enter(action.Scope))
                using (var readback = page.WorkflowScope != action.Scope ? _workflow.Enter(page.WorkflowScope) : null)
                {
                    try
                    {
                        var check = await page.CallAsync("verify", (JObject)parameters.DeepClone(), cancellation).ConfigureAwait(false);
                        if (readDocument != null && page.DocumentVersion != readDocument)
                            throw new BrowserUseException("readback_unavailable", "The result page changed during verification.");
                        foreach (var field in new[] { "dom_changed", "url_changed" })
                            if (check[field]?.Type == JTokenType.Boolean) result[field] = check[field]!.DeepClone();
                        if (check["http_status"]?.Type == JTokenType.Integer && check.Value<int>("http_status") is >= 100 and <= 599)
                            result["http_status"] = check["http_status"]!.DeepClone();
                        var reason = check.Value<string>("reason");
                        if (reason != null) result["reason"] = reason;
                        var status = check.Value<string>("status");
                        if (status is "verified" or "observed" or "failed" or "unverified")
                        {
                            result["status"] = status;
                            if (status == "verified") result.Remove("reason");
                            break;
                        }
                    }
                    catch (BrowserUseException error) when (error.Code is "stale_document" or "page_busy") { }
                }
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(5)) break;
                await Task.Delay(200, cancellation).ConfigureAwait(false);
            }
            return CompleteVerification(action, result);
        }

        private JObject IncompleteVerification(BrowserUseWorkflow.ActionReceipt action, BrowserUseException error)
        {
            var result = new JObject
            {
                ["action_id"] = action.Id, ["page_id"] = action.PageId, ["status"] = "unverified",
                ["reason"] = error.Code == "handoff_required" ? "verification_paused" : "verification_interrupted",
            };
            if (error.Code is "action_unconfirmed" or "page_timeout" or "page_disconnected")
                result["verification_error"] = error.Code;
            if (error.HandoffId != null) result["handoff_id"] = error.HandoffId;
            return CompleteVerification(action, result);
        }

        private JObject CompleteVerification(BrowserUseWorkflow.ActionReceipt action, JObject result)
        {
            var outcome = result.Value<string>("status");
            if (outcome != "verified")
            {
                result["requires_observation"] = true;
                result["automatic_replay_allowed"] = false;
                if (_sessions.TryGetValue(action.PageId, out var original)) original.InvalidateCapture();
            }
            if (outcome == "failed")
            {
                result["code"] = "verification_failed";
                result["message"] = $"The request returned HTTP {result.Value<int>("http_status")}. Check the saved state before repeating the action.";
            }
            else if (outcome == "unverified")
            {
                result["code"] = "verification_unconfirmed";
                result["message"] = "The outcome is unknown. Open a fresh read-only result page and check the saved state before continuing.";
            }
            else if (outcome == "observed")
            {
                result["message"] = "Open a fresh read-only result page and verify the saved state with readback_action_id.";
            }
            _workflow.RecordVerification(action, result);
            return result;
        }

        internal JObject GetWorkflow() => _workflow.Snapshot(_sessions.Values);

        internal void PauseForUser(string pageId) => _workflow.RequestHandoff(FindPage(pageId), "manual");

        internal void StopTask(string pageId) => _workflow.Stop(FindPage(pageId));

        internal async Task ResumeHandoffAsync(string id, CancellationToken cancellation)
        {
            var handoff = _workflow.FindHandoff(id);
            if ((string?)handoff?["reason"] == "verification"
                && _sessions.TryGetValue(_workflow.GetHandoffPage(id), out var page)
                && page.IsConnected && page.SupportsVerificationHandoff
                && await HasVerificationAsync(page, cancellation).ConfigureAwait(false))
                throw new BrowserUseException("verification_pending", "原标签页仍在等待滑块验证。完成验证后可以继续原任务。");
            _workflow.Resume(id, _sessions.Values);
        }

        internal Task<JObject> FocusHandoffAsync(string id, CancellationToken cancellation) =>
            FocusPageAsync(FindPage(_workflow.GetHandoffPage(id)), new JObject(), cancellation);

        internal async Task<JObject> PreviewActionAsync(string id, CancellationToken cancellation)
        {
            var action = _workflow.FindAction(id, preview: true);
            var page = FindPage(action.PageId);
            if (!page.Managed || _store == null)
                throw new BrowserUseException("preview_unavailable", "Page previews require a YTray-managed browser.");
            using var operation = _workflow.Enter(page.WorkflowScope);
            var previewParams = new JObject { ["action_id"] = id };
            if (page.DocumentVersion != action.DocumentVersion)
                throw new BrowserUseException("preview_stale", "The page has changed since the action.");
            var before = await page.CallAsync("preview_state", (JObject)previewParams.DeepClone(), cancellation).ConfigureAwait(false);
            var port = await OnDispatcherAsync(() => _store.ResolveBrowserUseDebugPort(page.InstanceId), cancellation).ConfigureAwait(false);
            var image = await ScreenshotService.CaptureBrowserUsePreviewAsync(port, before, cancellation).ConfigureAwait(false);
            var after = await page.CallAsync("preview_state", previewParams, cancellation).ConfigureAwait(false);
            if (page.DocumentVersion != action.DocumentVersion || !JToken.DeepEquals(before, after))
                throw new BrowserUseException("preview_stale", "The page changed while generating the preview.");
            return new JObject { ["image"] = image, ["bounds"] = before["bounds"]!.DeepClone() };
        }

        private async Task<JObject> FocusPageAsync(BrowserUseSession session, JObject arguments, CancellationToken cancellation)
        {
            // Concurrent sessions share a single Windows foreground window.
            await _focus.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var window = _store != null && session.Managed && session.SupportsTabSelection
                    ? await OnDispatcherAsync(() => _store.ResolveBrowserUseWindow(session.InstanceId), cancellation).ConfigureAwait(false)
                    : IntPtr.Zero;
                var previous = _focusedPage;
                if (previous != null && previous != session && previous.SupportsTabSelection && previous.IsConnected)
                {
                    try { await previous.CallAsync("clear_feedback", new JObject(), cancellation).ConfigureAwait(false); }
                    catch (BrowserUseException error) when (error.Code is "page_not_shared" or "stale_document" or "page_busy")
                    {
                        // A closed or navigating document clears its own feedback.
                        // A concurrent action still clears feedback on window blur.
                    }
                }
                JObject result;
                if (window == IntPtr.Zero)
                {
                    // Chromium can identify the exact window when a profile has several.
                    result = await session.CallAsync("focus", arguments, cancellation).ConfigureAwait(false);
                }
                else
                {
                    // Complete tab selection before activating the native window. A second
                    // window activation after Chromium starts processing its visibility
                    // transition can leave the foreground page classified as hidden.
                    await session.CallAsync("select_tab", arguments, cancellation).ConfigureAwait(false);
                    await OnDispatcherAsync(async () =>
                    {
                        if (!session.IsConnected)
                            throw new BrowserUseException("page_not_shared", "The page is no longer shared.", session.InstanceId);
                        if (_store!.ResolveBrowserUseWindow(session.InstanceId) != window)
                            throw new BrowserUseException("window_changed", "The browser window changed during tab selection.", session.InstanceId);
                        if (!await WindowsApplicationControl.TryBringToForegroundAsync(window, cancellation).ConfigureAwait(false))
                            throw new BrowserUseException("window_not_focused", "Windows did not activate the selected browser window.", session.InstanceId);
                    }, cancellation).Unwrap().ConfigureAwait(false);
                    result = await session.CallAsync("presentation", arguments, cancellation).ConfigureAwait(false);
                    if (!WindowsApplicationControl.IsForeground(window))
                        throw new BrowserUseException("window_not_focused", "The selected browser window lost the foreground.", session.InstanceId);
                    result["window_focused"] = true;
                }
                if ((string?)result["visibility"] != "visible")
                    throw new BrowserUseException("page_not_visible", "The selected tab is not visible. Check whether its window is covered or on another desktop.", session.InstanceId);
                _focusedPage = session;
                return result;
            }
            finally { _focus.Release(); }
        }

        private JObject DescribeInstance(BrowserInstance instance) => new JObject
        {
            ["instance_id"] = instance.Id.ToString("D"),
            ["instance_label"] = instance.DockBadge,
            ["pid"] = instance.ProcessID > 0 ? instance.ProcessID : (int?)null,
            ["name"] = instance.Name,
            ["runtime"] = instance.RuntimeName,
            ["runtime_id"] = instance.RuntimeID.ToString("D"),
            ["environment_id"] = instance.SettingsSnapshot?.Environment?.Id,
            ["environment_name"] = instance.SettingsSnapshot?.Environment?.Name,
            ["environment_language"] = instance.SettingsSnapshot?.Environment?.Language,
            ["environment_timezone"] = instance.SettingsSnapshot?.Environment?.TimeZone,
            ["environment_connected"] = _store?.IsBrowserEnvironmentConnected(instance),
            ["extension_ready"] = _instances.TryGetValue(instance.Id, out var connection) && connection.IsConnected,
            ["tab_options_supported"] = connection?.IsConnected == true && connection.SupportsOpenOptions,
        };

        private Task<T> OnDispatcherAsync<T>(Func<T> action, CancellationToken cancellation) =>
            _dispatcher!.InvokeAsync(action, DispatcherPriority.Normal, cancellation).Task;

        private async Task<JObject> OpenPageAsync(InstanceStore store, JObject arguments, CancellationToken cancellation)
        {
            // Leave time to serialize a structured timeout before the HTTP connection closes.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(65));
            var runtimeId = (string?)arguments["runtime_id"];
            var environmentId = (string?)arguments["environment_id"];
            var instanceId = arguments.Value<string>("instance_id") is string target ? Guid.Parse(target) : (Guid?)null;
            var automatic = instanceId == null && runtimeId == null && environmentId == null;
            var url = new Uri((string)arguments["url"]!);
            var background = (bool?)arguments["background"] != false;
            var groupName = ((string?)arguments["group_name"])?.Trim();
            var groupId = (string?)arguments["group_id"];
            var locked = false;
            try
            {
                // Keep two automatic requests from racing between instance selection and open.
                if (automatic)
                {
                    await _automaticOpen.WaitAsync(deadline.Token).ConfigureAwait(false);
                    locked = true;
                }
                var selected = await OnDispatcherAsync(() =>
                {
                    if (automatic)
                    {
                        var running = store.RunningInstances.Where(item => !item.IsStopping).ToArray();
                        var ready = running
                            .Where(instance => store.IsBrowserEnvironmentConnected(instance)
                                && _instances.TryGetValue(instance.Id, out var connection) && connection.IsConnected
                                && (connection.SupportsOpenOptions || (!background && groupName == null)))
                            .Take(2).ToArray();
                        if (ready.Length > 1)
                            throw new BrowserUseException("instance_required", "Several browsers are available. Use browser_list_instances and specify instance_id for the intended account.");
                        if (ready.Length == 1) return (Id: ready[0].Id, Created: false, Starting: false);
                        // A reconnecting extension does not mean its browser is gone.
                        // Wait for the same profile or fail without starting a different one.
                        if (running.Length > 1)
                            throw new BrowserUseException("instance_required", "No browser is ready. Choose the intended running instance from browser_list_instances.");
                        if (running.Length == 1)
                        {
                            var targetInstance = running[0];
                            var starting = targetInstance.Id == store.LaunchingInstanceID;
                            if (!starting && !store.IsBrowserEnvironmentConnected(targetInstance))
                                throw new BrowserUseException("environment_disconnected", "Restart this instance to restore its saved browser environment.", targetInstance.Id);
                            return (Id: targetInstance.Id, Created: false, Starting: starting);
                        }
                    }
                    if (instanceId == null)
                    {
                        var launched = store.LaunchForBrowserUse(runtimeId == null ? (Guid?)null : Guid.Parse(runtimeId), url,
                            (bool?)arguments["use_proxy"] == true, environmentId == null ? (Guid?)null : Guid.Parse(environmentId));
                        return (Id: launched.Id, Created: true, Starting: true);
                    }
                    var instance = store.RunningInstances.FirstOrDefault(item => item.Id == instanceId && !item.IsStopping);
                    if (instance != null)
                    {
                        if (!store.IsBrowserEnvironmentConnected(instance))
                            throw new BrowserUseException("environment_disconnected", "Restart this instance to restore its saved browser environment.", instanceId);
                        return (Id: instance.Id, Created: false, Starting: false);
                    }
                    throw new BrowserUseException("instance_not_found", "Choose a running instance from browser_list_instances.");
                }, deadline.Token).ConfigureAwait(false);
                var id = selected.Id;
                instanceId = id;

                // A new browser may need to load the extension before the native profile connection appears.
                var connection = await WaitForInstanceAsync(store, id, selected.Starting, deadline.Token).ConfigureAwait(false);
                var (requestId, pageId) = await connection.OpenAsync(url, deadline.Token, background, groupName, groupId,
                    arguments["automatic_groups"] as JArray, (string?)arguments["switch_action_id"])
                    .ConfigureAwait(false);
                if (!_sessions.TryGetValue(pageId, out var page) || page.InstanceId != id || page.OpenRequestId != requestId || !page.IsConnected)
                    throw new BrowserUseException("target_unavailable", "The opened tab is no longer connected. List the instance's pages before retrying.", id);
                var result = page.Info;
                result["created_instance"] = selected.Created;
                return result;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new BrowserUseException("open_timeout", "YTray timed out waiting for the extension or target tab. Check the instance's pages before retrying.", instanceId);
            }
            finally { if (locked) _automaticOpen.Release(); }
        }

        private async Task<BrowserUseInstanceConnection> WaitForInstanceAsync(InstanceStore store, Guid id, bool starting, CancellationToken cancellation)
        {
            var wait = Stopwatch.StartNew();
            var timeout = TimeSpan.FromSeconds(starting ? 43 : 6);
            do
            {
                if (_instances.TryGetValue(id, out var connection) && connection.IsConnected) return connection;
                await OnDispatcherAsync(() =>
                {
                    if (!store.RunningInstances.Any(instance => instance.Id == id && !instance.IsStopping))
                    {
                        if (starting && store.LaunchingInstanceID != id && store.ErrorMessage is string failure)
                            throw new BrowserUseException("launch_failed", failure, id);
                        throw new BrowserUseException("instance_stopped", "The selected instance stopped while waiting for the extension.", id);
                    }
                    return true;
                }, cancellation).ConfigureAwait(false);
                await Task.Delay(150, cancellation).ConfigureAwait(false);
            }
            while (wait.Elapsed < timeout);
            var port = await OnDispatcherAsync(() => store.RunningInstances
                .FirstOrDefault(item => item.Id == id && !item.IsStopping)?.DebugPort ?? 0, cancellation).ConfigureAwait(false);
            var synchronizing = await ScreenshotService.HasBrowserUseBootstrapAsync(port, id).ConfigureAwait(false);
            if (_instances.TryGetValue(id, out var connected) && connected.IsConnected) return connected;
            if (synchronizing)
                throw new BrowserUseException("extension_connecting", "插件启动页仍在同步实例身份。保留当前会话，等待同步结束后用 browser_list_instances 核实 extension_ready，未就绪时不要重开或切换实例。", id);
            throw new BrowserUseException("extension_not_ready", "浏览器插件未接入。停止本次操作，请在 YTray 关闭并恢复原会话。恢复时已加载插件，此后在 Chrome 手动重新加载会断开连接。不要更换实例或改用电脑控制。", id);
        }

        private static HttpResponse Error(JToken? id, int code, string message, int status = 200) =>
            Json(new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message },
            }, status);

        private static JObject RpcResult(JToken id, JObject result) =>
            new JObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

        private static HttpResponse Json(JObject value, int status = 200) =>
            new HttpResponse(status, value.ToString(Formatting.None),
                new System.Collections.Generic.Dictionary<string, string> { ["Content-Type"] = "application/json" });

        public void Dispose()
        {
            try { _shutdown.Cancel(); }
            finally
            {
                _listener.Stop();
                foreach (var session in _sessions.Values) session.Dispose();
                foreach (var instance in _instances.Values) instance.Dispose();
                _host?.Dispose();
            }
        }
    }
}
