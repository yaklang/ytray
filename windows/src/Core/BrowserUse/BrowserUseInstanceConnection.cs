#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    // This connection belongs to a browser profile and stays available with only a blank tab open.
    internal sealed class BrowserUseInstanceConnection : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        internal readonly ConcurrentDictionary<string, BrowserUseSession> Pages = new ConcurrentDictionary<string, BrowserUseSession>();
        private PendingOpen? _pending;
        private volatile bool _closed;
        private volatile bool _ready;

        private sealed class PendingOpen
        {
            internal string Id { get; } = Guid.NewGuid().ToString("N");
            internal string Origin { get; }
            internal bool PageClaimed { get; set; }
            internal TaskCompletionSource<JObject> Reply { get; } = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal PendingOpen(Uri url) => Origin = BrowserUseTools.Origin(url);
        }

        internal Guid Id { get; }
        internal bool IsConnected => _ready && !_closed;
        internal bool SupportsChannels { get; }
        internal bool SupportsOpenOptions { get; }
        private bool SupportsEditorSwitch { get; }

        internal BrowserUseInstanceConnection(NamedPipeServerStream pipe, JObject hello, BrowserUseEnrollment? enrollment)
        {
            _pipe = pipe;
            if (hello["version"]?.Type != JTokenType.Integer || (int?)hello["version"] != 1
                || !Guid.TryParseExact(BrowserUseSession.ReadString(hello, "instance_id", 36), "D", out var id)
                || enrollment?.Accepts(id, BrowserUseSession.ReadString(hello, "managed_ticket", 44)) != true)
                throw new InvalidDataException("This browser instance was not enrolled by YTray.");
            Id = id;
            SupportsChannels = hello["page_channels"]?.Type == JTokenType.Boolean && hello.Value<bool>("page_channels");
            SupportsEditorSwitch = hello["editor_switch"]?.Type == JTokenType.Boolean && hello.Value<bool>("editor_switch");
            SupportsOpenOptions = hello["open_options"]?.Type == JTokenType.Boolean && hello.Value<bool>("open_options");
        }

        internal async Task SendReadyAsync(CancellationToken cancellation)
        {
            var ready = new JObject { ["type"] = "ready", ["version"] = 1 };
            if (SupportsChannels) ready["page_channels"] = true;
            await WriteAsync(ready, cancellation).ConfigureAwait(false);
            _ready = true;
        }

        // All channels share one byte stream. A page cancellation must not
        // interrupt a frame that is already being written to another page.
        internal async Task WriteAsync(JObject message, CancellationToken cancellation)
        {
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try { await BrowserUseWire.WriteAsync(_pipe, message, cancellation).ConfigureAwait(false); }
            catch { Dispose(); throw; }
            finally { _writer.Release(); }
        }

        internal bool TryClaimPage(string requestId, string origin)
        {
            lock (_gate)
            {
                if (!IsConnected || _pending?.Id != requestId || _pending.PageClaimed
                    || !string.Equals(_pending.Origin, origin, StringComparison.OrdinalIgnoreCase)) return false;
                _pending.PageClaimed = true;
                return true;
            }
        }

        internal async Task ReceiveAsync(CancellationToken cancellation, Func<string, JObject, Task>? route = null)
        {
            while (true)
            {
                var response = await BrowserUseWire.ReadAsync(_pipe, cancellation).ConfigureAwait(false);
                if (response["channel"] != null)
                {
                    var channel = BrowserUseSession.ReadString(response, "channel", 32);
                    if (!SupportsChannels || route == null || !BrowserUseTools.IsReferenceId(channel))
                        throw new InvalidDataException("Invalid Browser Use channel");
                    await route(channel, response).ConfigureAwait(false);
                    continue;
                }
                lock (_gate)
                {
                    var pending = _pending;
                    // A cancelled open may finish after a newer request. The
                    // page grant still needs to match the current pending ID.
                    if (SupportsChannels && (string?)response["type"] == "response"
                        && (pending == null || pending.Id != (string?)response["id"])) continue;
                    if (pending == null || (string?)response["type"] != "response" || (string?)response["id"] != pending.Id
                        || (!(response["result"] is JObject) && !(response["error"] is JObject)))
                        throw new InvalidDataException("Unexpected Browser Use instance response");
                    pending.Reply.TrySetResult(response);
                }
            }
        }

        internal async Task<(string RequestId, string PageId)> OpenAsync(Uri url, CancellationToken cancellation,
            bool background = true, string? groupName = null, string? groupId = null, JArray? automaticGroups = null, string? switchAction = null)
        {
            if ((background || groupName != null || groupId != null) && !SupportsOpenOptions)
                throw new BrowserUseException("extension_update_required", "Update the browser extension to open background tabs or use tab groups.", Id);
            var options = new JObject { ["url"] = url.AbsoluteUri };
            if (SupportsOpenOptions) options["background"] = background;
            if (groupName != null) options["group_name"] = groupName;
            if (groupId != null) options["group_id"] = groupId;
            if (automaticGroups != null) options["automatic_groups"] = automaticGroups;
            if (switchAction != null)
            {
                if (!SupportsEditorSwitch)
                    throw new BrowserUseException("extension_update_required", "Update the extension to follow an editor switch.", Id);
                options["switch_action_id"] = switchAction;
            }
            var pending = new PendingOpen(url);
            lock (_gate)
            {
                if (!IsConnected) throw new BrowserUseException("instance_disconnected", "The extension connection closed.", Id);
                if (_pending != null) throw new BrowserUseException("instance_busy", "This instance is already opening a tab.", Id);
                _pending = pending;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            using var abort = deadline.Token.Register(() =>
            {
                if (!SupportsChannels) { Dispose(); return; }
                lock (_gate)
                {
                    if (_pending != pending) return;
                    _pending = null;
                    pending.Reply.TrySetCanceled();
                }
            });
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                await WriteAsync(new JObject
                {
                    ["type"] = "request", ["id"] = pending.Id, ["method"] = "open",
                    ["params"] = options,
                }, CancellationToken.None).ConfigureAwait(false);
                var response = await pending.Reply.Task.ConfigureAwait(false);
                if (response["error"] is JObject error)
                    throw new BrowserUseException((string?)error["code"] ?? "open_failed",
                        (string?)error["message"] ?? "The extension could not open the tab.", Id);
                return (pending.Id, BrowserUseSession.ReadString((JObject)response["result"]!, "page_id", 32));
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException
                || error is OperationCanceledException || error is InvalidDataException)
            {
                if (!SupportsChannels) Dispose();
                throw new BrowserUseException(deadline.IsCancellationRequested ? "open_timeout" : "instance_disconnected",
                    "The connection ended while opening the tab. List the instance's pages to check the result before retrying.", Id);
            }
            finally
            {
                lock (_gate) if (_pending == pending) _pending = null;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _pipe.Dispose();
                _pending?.Reply.TrySetCanceled();
            }
        }
    }
}
