#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    internal sealed class BrowserUseException : Exception
    {
        internal string Code { get; }
        internal Guid? InstanceId { get; }
        internal string? HandoffId { get; }
        internal BrowserUseException(string code, string message, Guid? instanceId = null, string? handoffId = null, Exception? inner = null) : base(message, inner)
        {
            Code = code;
            InstanceId = instanceId;
            HandoffId = handoffId;
        }
    }

    internal sealed class BrowserUseSession : IDisposable
    {
        private readonly object _files = new object();
        private BrowserUseClient? _fileOwner;
        private string[] _approved = Array.Empty<string>();

        internal void RecordFiles(BrowserUseClient client, JToken files)
        {
            lock (_files)
            {
                _approved = files.Select(file => (string)file["file_id"]!).ToArray();
                _fileOwner = client;
            }
        }

        internal bool OwnsFiles(BrowserUseClient client, JToken ids)
        {
            lock (_files) return _fileOwner == client && ids.All(id => _approved.Contains((string)id!));
        }

        private readonly BrowserUseInstanceConnection? _instance;
        private readonly string? _channel;
        private readonly Action? _releaseChannel;
        private readonly NamedPipeServerStream _pipe;
        private readonly object _gate = new object();
        private readonly TaskCompletionSource<bool> _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _observations = new SemaphoreSlim(1, 1);
        private long _captureSequence;
        private long _documentVersion;
        private int _handoffGeneration;
        internal int HandoffGeneration { get { lock (_gate) return _handoffGeneration; } }
        private bool _requiresObservation;
        private readonly LinkedList<JObject> _selections = new LinkedList<JObject>();
        private string? _captureId;
        private string? _draftFilesScope;
        private int _captureFrame;
        private TaskCompletionSource<JObject>? _pending;
        private string? _pendingId;
        private readonly HashSet<string> _expiredReads = new HashSet<string>();
        private string? _pendingCaptureId;
        private readonly bool _managed;
        private volatile bool _closed;
        internal string Id { get; }
        internal Guid InstanceId { get; }
        internal string Origin { get; }
        internal string? OpenRequestId { get; }
        internal string? OpenerActionId { get; }
        internal bool Managed => _managed;
        internal bool SupportsTabSelection { get; }
        internal bool SupportsWorkflow { get; }
        internal bool SupportsActionEvidence { get; }
        internal bool SupportsFrameCapture { get; }
        internal bool SupportsVerificationHandoff { get; }
        internal bool SupportsFiles { get; }
        internal bool SupportsAppend { get; }
        internal bool SupportsNewDraft { get; }
        internal bool SupportsMarkdownPaste { get; }
        internal bool SupportsFill { get; }
        internal bool SupportsTargetedObservation { get; }
        internal string WorkflowScope { get; }
        internal long DocumentVersion { get { lock (_gate) return _documentVersion; } }
        internal string? CaptureId { get { lock (_gate) return _captureId; } }
        internal bool HasBeenObserved { get { lock (_gate) return _captureSequence > 0; } }
        private JObject _info;
        internal JObject Info { get { lock (_gate) return (JObject)_info.DeepClone(); } }
        internal bool IsConnected => !_closed && _ready.Task.Status == TaskStatus.RanToCompletion && _ready.Task.Result;

        internal BrowserUseSession(NamedPipeServerStream pipe, JObject share, string pageId, BrowserUseEnrollment? enrollment,
            BrowserUseInstanceConnection? connection = null, string? channel = null, Action? releaseChannel = null)
        {
            _instance = connection;
            _channel = channel;
            _releaseChannel = releaseChannel;
            _pipe = pipe;
            Id = pageId;
            var instanceId = ReadString(share, "instance_id", 36);
            if ((string?)share["type"] != "share" || share["version"]?.Type != JTokenType.Integer
                || (int?)share["version"] != 1 || !Guid.TryParseExact(instanceId, "D", out var instance))
                throw new InvalidDataException("Invalid Browser Use grant");
            InstanceId = instance;
            SupportsTabSelection = share["select_tab"]?.Type == JTokenType.Boolean && share.Value<bool>("select_tab");
            SupportsWorkflow = share["workflow"]?.Type == JTokenType.Boolean && share.Value<bool>("workflow");
            SupportsActionEvidence = SupportsWorkflow && share["action_evidence"]?.Type == JTokenType.Boolean && share.Value<bool>("action_evidence");
            SupportsFrameCapture = SupportsActionEvidence && share["frame_capture"]?.Type == JTokenType.Boolean && share.Value<bool>("frame_capture");
            SupportsVerificationHandoff = SupportsWorkflow && share["verification_handoff"]?.Type == JTokenType.Boolean && share.Value<bool>("verification_handoff");
            var ticket = share["managed_ticket"];
            _managed = ticket != null;
            if (_managed && (ticket?.Type != JTokenType.String || enrollment?.Accepts(instance, (string?)ticket) != true))
                throw new InvalidDataException("This browser was not enrolled by YTray.");
            if (connection != null && (!_managed || connection.Id != instance))
                throw new InvalidDataException("Page does not belong to this browser connection.");
            SupportsFiles = _managed && SupportsActionEvidence && SupportsVerificationHandoff
                && share["file_transfer"]?.Type == JTokenType.Boolean && share.Value<bool>("file_transfer");
            SupportsTargetedObservation = share["targeted_observation"]?.Type == JTokenType.Boolean && share.Value<bool>("targeted_observation");
            SupportsFill = _managed && SupportsActionEvidence && SupportsVerificationHandoff
                && share["form_fill"]?.Type == JTokenType.Boolean && share.Value<bool>("form_fill");
            SupportsNewDraft = SupportsActionEvidence && share["new_draft"]?.Type == JTokenType.Boolean && share.Value<bool>("new_draft");
            SupportsMarkdownPaste = SupportsActionEvidence && share["markdown_paste"]?.Type == JTokenType.Boolean && share.Value<bool>("markdown_paste");
            SupportsAppend = SupportsActionEvidence && share["append_input"]?.Type == JTokenType.Boolean && share.Value<bool>("append_input");
            var url = ReadString(share, "url", 8_192);
            Origin = ReadOrigin(url);
            if (_managed && share["opener_action_id"] != null)
                OpenerActionId = ReadString(share, "opener_action_id", 32);
            if (share["open_id"] != null)
                OpenRequestId = ReadString(share, "open_id", 32);
            _info = new JObject
            {
                ["page_id"] = Id,
                ["instance_id"] = instanceId,
                ["instance_label"] = ReadString(share, "instance_label", 32),
                ["title"] = ReadString(share, "title", 1_000),
                ["url"] = url,
                ["managed"] = _managed,
                ["query_supported"] = SupportsTargetedObservation,
            };
            if (share["extension_version"]?.Type == JTokenType.String && Version.TryParse((string?)share["extension_version"], out var version))
                _info["extension_version"] = version.ToString();
            WorkflowScope = Id;
            if (_managed && share["group_id"] != null)
            {
                var groupId = ReadString(share, "group_id", 36);
                if (!Guid.TryParseExact(groupId, "D", out var group)) throw new InvalidDataException("Invalid Browser Use tab group");
                WorkflowScope = BrowserUseWorkflow.GroupScope(InstanceId, group);
                _info["group_id"] = groupId;
                _info["group_name"] = ReadString(share, "group_name", 80);
            }
        }

        private static string ReadOrigin(string url)
        {
            if (!BrowserUseTools.TryPageUrl(url, out var uri))
                throw new InvalidDataException("Invalid Browser Use URL");
            return BrowserUseTools.Origin(uri);
        }

        internal static string ReadString(JObject message, string field, int max)
        {
            if (message[field]?.Type == JTokenType.String && (string?)message[field] is string value && value.Length <= max)
                return value;
            throw new InvalidDataException("Invalid Browser Use field: " + field);
        }

        internal async Task SendReadyAsync(CancellationToken cancellation)
        {
            var ready = new JObject { ["type"] = "ready", ["version"] = 1, ["page_id"] = Id };
            if (SupportsWorkflow) ready["workflow"] = true;
            if (SupportsActionEvidence) ready["action_evidence"] = true;
            if (SupportsFrameCapture) ready["frame_capture"] = true;
            if (SupportsVerificationHandoff) ready["verification_handoff"] = true;
            await SendAsync(ready, cancellation).ConfigureAwait(false);
            _ready.TrySetResult(true);
        }

        internal void RequireCapture(string capture, BrowserUseClient client)
        {
            lock (_gate)
            {
                if (_closed || _captureId == null || capture != _captureId)
                    throw new BrowserUseException("stale_node", "Observe this page again before sharing files.");
                if (client.NewDraft && _draftFilesScope != client.EditorScope)
                    throw new BrowserUseException("draft_check_required", "No files requested. Use detail=editor to check the title and body, including any editable frame. Require blank_body or body_present.");
            }
        }

        internal void ResetAfterHandoff()
        {
            lock (_gate)
            {
                _handoffGeneration++;
                InvalidateCapture();
                _selections.Clear();
            }
            lock (_files) { _fileOwner = null; _approved = Array.Empty<string>(); }
        }

        internal void InvalidateCapture()
        {
            lock (_gate)
            {
                _captureId = null;
                _pendingCaptureId = null;
                _requiresObservation = true;
            }
        }

        internal JObject[] Selections()
        {
            lock (_gate) return IsConnected ? _selections.Select(item => (JObject)item.DeepClone()).ToArray() : Array.Empty<JObject>();
        }

        internal bool HasSelection(string id)
        {
            lock (_gate) return IsConnected && _selections.Any(item => item.Value<string>("id") == id);
        }

        internal async Task ReceiveAsync(CancellationToken cancellation)
        {
            while (true)
            {
                var response = await BrowserUseWire.ReadAsync(_pipe, cancellation).ConfigureAwait(false);
                Receive(response);
            }
        }

        internal void Receive(JObject response)
        {
            TaskCompletionSource<JObject> reply;
            lock (_gate)
            {
                var type = (string?)response["type"];
                if (_managed && (type == "page_changed" || type == "page_metadata"))
                {
                    var url = ReadString(response, "url", 8_192);
                    if (!string.Equals(ReadOrigin(url), Origin, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Browser Use navigation crossed the enrolled origin");
                    _info["url"] = url;
                    _info["title"] = ReadString(response, "title", 1_000);
                    if (type == "page_changed")
                    {
                        _documentVersion++;
                        _captureId = null;
                        _pendingCaptureId = null;
                        _selections.Clear();
                    }
                    return;
                }
                if (SupportsWorkflow && type == "element_selected")
                {
                    var selectionId = ReadString(response, "id", 32);
                    if (!BrowserUseTools.IsReferenceId(selectionId))
                        throw new InvalidDataException("Invalid browser selection ID");
                    _selections.AddFirst(new JObject
                    {
                        ["id"] = selectionId, ["page_id"] = Id, ["instance_id"] = InstanceId.ToString("D"),
                        ["instance_label"] = _info["instance_label"]!.DeepClone(),
                        ["label"] = ReadString(response, "label", 120),
                        ["selected_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    });
                    if (_selections.Count > 12) _selections.RemoveLast();
                    return;
                }
                if (type == "response" && response["id"]?.Type == JTokenType.String && _expiredReads.Remove((string)response["id"]!))
                    return;
                if (type != "response" || _pending == null || (string?)response["id"] != _pendingId
                    || (!(response["result"] is JObject) && !(response["error"] is JObject)))
                    throw new InvalidDataException("Unexpected Browser Use response");
                reply = _pending;
                if (_pendingCaptureId != null && response["result"] is JObject result && response["error"] == null)
                {
                    _captureId = _pendingCaptureId;
                    if ((string?)result["draft_state"] is not ("blank_body" or "body_present")) _draftFilesScope = null;
                    _captureFrame = SupportsFrameCapture ? result.Value<int?>("frame_id") ?? 0 : 0;
                    result["capture_id"] = _captureId;
                }
                _pending = null;
                _pendingId = null;
                _pendingCaptureId = null;
            }
            // An observation can resume synchronously. Release the session
            // lock before invoking any continuation, including cancellation.
            reply.TrySetResult(response);
        }

        private Task SendAsync(JObject frame, CancellationToken cancellation)
        {
            if (_instance == null) return BrowserUseWire.WriteAsync(_pipe, frame, cancellation);
            frame["channel"] = _channel;
            return _instance.WriteAsync(frame, cancellation);
        }

        // A cancellation can race the end of a read and the next request.
        // Serialize native frames so their length prefixes cannot interleave.
        private async Task WriteRequestAsync(JObject frame)
        {
            await _writer.WaitAsync().ConfigureAwait(false);
            try { await SendAsync(frame, CancellationToken.None).ConfigureAwait(false); }
            finally { _writer.Release(); }
        }

        internal Task<JObject> CallAsync(string method, JObject arguments, CancellationToken cancellation,
            string? followCapture = null, Task? stopWaiting = null)
        {
            // A client may batch independent queries. Never queue actions, hover
            // probes, long waits or the readback tied to an action's capture.
            if (method == "observe" && followCapture == null && stopWaiting == null
                && arguments["wait_for"] == null && arguments["probe_toolbar"] == null)
                return ObserveAsync(arguments, cancellation);
            return CallCoreAsync(method, arguments, cancellation, followCapture, stopWaiting);
        }

        private async Task<JObject> ObserveAsync(JObject arguments, CancellationToken cancellation)
        {
            long document;
            int handoff;
            lock (_gate)
            {
                document = _documentVersion;
                handoff = _handoffGeneration;
            }
            if (!await _observations.WaitAsync(TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false))
                throw new BrowserUseException("page_busy", "Observe this page one query at a time.");
            try
            {
                cancellation.ThrowIfCancellationRequested();
                return await CallCoreAsync("observe", arguments, cancellation, null, null, document, handoff).ConfigureAwait(false);
            }
            finally { _observations.Release(); }
        }

        private async Task<JObject> CallCoreAsync(string method, JObject arguments, CancellationToken cancellation,
            string? followCapture, Task? stopWaiting, long? document = null, int handoff = 0)
        {
            if (!await _ready.Task.ConfigureAwait(false))
                throw new BrowserUseException("page_not_shared", "The page is no longer shared.");
            // A simple observation only projects its reply. Avoid queueing a
            // second worker per read. Keep actions and cancellable waits isolated.
            var reply = new TaskCompletionSource<JObject>(method == "observe" && stopWaiting == null && followCapture == null
                ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);
            var id = Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                if (_closed) throw new BrowserUseException("page_not_shared", "The page is no longer shared.");
                if (document != null && (document != _documentVersion || handoff != _handoffGeneration))
                    throw new BrowserUseException("stale_document", "The document changed while waiting. Observe it again.");
                if (_pending != null) throw new BrowserUseException("page_busy", "Another operation is running on this page.");
                if ((_managed || _requiresObservation) && method is ("click" or "type" or "fill" or "scroll" or "set_files" or "file_chunk") && _captureId == null)
                    throw new BrowserUseException("stale_node", "Observe the selected tab before operating it.");
                if (method is "observe" or "observe_selection")
                {
                    if (followCapture != null)
                    {
                        if (_captureId != followCapture)
                            throw new BrowserUseException("stale_node", "The original observation changed after dispatch.");
                        if (_captureFrame > 0) arguments["frame_id"] = _captureFrame;
                    }
                    _captureId = null;
                    // No live capture until the reply confirms a checked editor in this scope.
                    _draftFilesScope = method == "observe" ? (string?)arguments["draft_scope"] : null;
                    _pendingCaptureId = Id + "c" + (++_captureSequence).ToString(CultureInfo.InvariantCulture);
                    arguments["capture_id"] = _pendingCaptureId;
                }
                else if (arguments["capture_id"] != null && (string?)arguments["capture_id"] != _captureId)
                    throw new BrowserUseException("stale_node", "The capture ID does not belong to the latest observation of this page. Observe it again.");
                _pending = reply;
                _pendingId = id;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            // A slow snapshot must not revoke the tab grant. Only a completed
            // read request can be abandoned. Failed writes and actions whose
            // effects are uncertain still close the channel.
            var sent = false;
            using var abort = deadline.Token.Register(() =>
            {
                var readOnly = Volatile.Read(ref sent) && method == "observe" && arguments.Value<bool?>("probe_toolbar") != true;
                lock (_gate)
                {
                    if (_pending != reply) return;
                    // Bound the outstanding IDs if the worker stops responding.
                    if (readOnly && _expiredReads.Count < 4)
                    {
                        _expiredReads.Add(id);
                        _pending = null;
                        _pendingId = null;
                        InvalidateCapture();
                    }
                    else readOnly = false;
                }
                if (readOnly)
                    reply.TrySetException(new BrowserUseException("page_timeout",
                        "The observation timed out. Observe this same page again before acting."));
                else Dispose();
            });
            JObject response;
            try
            {
                await WriteRequestAsync(new JObject
                {
                    ["type"] = "request", ["id"] = id, ["method"] = method, ["params"] = arguments,
                }).ConfigureAwait(false);
                if (stopWaiting != null && await Task.WhenAny(reply.Task, stopWaiting).ConfigureAwait(false) == stopWaiting)
                    await WriteRequestAsync(new JObject { ["type"] = "cancel_observation", ["id"] = id }).ConfigureAwait(false);
                Volatile.Write(ref sent, true);
                response = await reply.Task.ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is OperationCanceledException)
            {
                Dispose();
                throw new BrowserUseException(deadline.IsCancellationRequested ? "page_timeout" : "page_disconnected",
                    "The browser connection ended during the operation. List available pages and observe the page before retrying.");
            }
            if (response["error"] is JObject failure)
                throw new BrowserUseException((string?)failure["code"] ?? "page_operation_failed", (string?)failure["message"] ?? "Browser operation failed.");
            // Transfer ownership out of the envelope. JSON.NET deep-clones
            // tokens that still have a parent when attached to the MCP result.
            var result = (JObject)response["result"]!;
            response["result"] = null;
            return result;
        }

        public void Dispose()
        {
            TaskCompletionSource<JObject>? pending;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                if (_instance == null) _pipe.Dispose();
                _ready.TrySetResult(false);
                pending = _pending;
                _pending = null;
            }
            _releaseChannel?.Invoke();
            pending?.TrySetCanceled();
        }
    }
}
