#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    internal sealed class BrowserUseElicitation
    {
        internal const string SessionHeader = "Mcp-Session-Id";
        internal const string HandoffMetadata = "com.yaklang/ytray-browser-handoff";
        private static readonly byte[] KeepAlive = Encoding.ASCII.GetBytes(": keep-alive\n\n");
        private const string Continue = "已完成，继续";
        private const string StayPaused = "稍后处理，保持暂停";
        private const int SessionLimit = 32;
        // Reserve HTTP connections for the client's reply and other browser calls.
        private const int PromptLimit = 4;
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
        private readonly object _gate = new object();
        private readonly Dictionary<string, DateTimeOffset> _sessions = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private readonly Dictionary<string, Prompt> _pending = new Dictionary<string, Prompt>(StringComparer.Ordinal);

        internal sealed class Prompt : IDisposable
        {
            private readonly BrowserUseElicitation _owner;
            internal string Id { get; } = Guid.NewGuid().ToString("N");
            internal string SessionId { get; }
            internal string HandoffId { get; }
            internal TaskCompletionSource<bool> Reply { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Prompt(BrowserUseElicitation owner, string sessionId, string handoffId)
            {
                _owner = owner;
                SessionId = sessionId;
                HandoffId = handoffId;
            }

            public void Dispose()
            {
                lock (_owner._gate) _owner._pending.Remove(Id);
            }
        }

        internal string? OpenSession(JObject capabilities, string protocol)
        {
            if (protocol == "2025-03-26" || capabilities["elicitation"] is not JObject elicitation
                || (elicitation.HasValues && elicitation["form"] is not JObject)) return null;
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var id in _sessions.Where(item => item.Value <= now && !HasPendingPrompt(item.Key)).Select(item => item.Key).ToArray())
                    _sessions.Remove(id);
                if (_sessions.Count >= SessionLimit) return null;
                var session = Guid.NewGuid().ToString("N");
                _sessions.Add(session, now + SessionLifetime);
                return session;
            }
        }

        internal bool TouchSession(string session)
        {
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_sessions.TryGetValue(session, out var expiry) || (expiry <= now && !HasPendingPrompt(session))) return false;
                _sessions[session] = now + SessionLifetime;
                return true;
            }
        }

        internal void CloseSession(string session)
        {
            lock (_gate)
            {
                _sessions.Remove(session);
                foreach (var prompt in _pending.Values.Where(item => item.SessionId == session).ToArray())
                    prompt.Reply.TrySetResult(false);
            }
        }

        private bool HasPendingPrompt(string session) => _pending.Values.Any(prompt => prompt.SessionId == session);

        internal Prompt? TryBegin(string? session, string? acceptHeader, string handoff)
        {
            if (session == null || acceptHeader?.Split(',').Any(type =>
                string.Equals(type.Split(';')[0].Trim(), "text/event-stream", StringComparison.OrdinalIgnoreCase)) != true)
                return null;
            lock (_gate)
            {
                if (!_sessions.ContainsKey(session) || _pending.Count >= PromptLimit
                    || _pending.Values.Any(item => item.HandoffId == handoff)) return null;
                var prompt = new Prompt(this, session, handoff);
                _pending.Add(prompt.Id, prompt);
                return prompt;
            }
        }

        internal bool Receive(string? session, JObject response)
        {
            if (session == null || response["id"]?.Type != JTokenType.String) return false;
            if (!TryReadAnswer(response["result"] as JObject, out var confirmed) && !(response["error"] is JObject)) return false;
            lock (_gate)
                return _pending.TryGetValue((string)response["id"]!, out var prompt)
                    && prompt.SessionId == session && prompt.Reply.TrySetResult(confirmed);
        }

        internal static bool TryReadAnswer(JObject? answer, out bool confirmed)
        {
            var action = (answer?["action"] as JValue)?.Value as string;
            var choice = ((answer?["content"] as JObject)?["confirmation"] as JValue)?.Value as string;
            confirmed = action == "accept" && choice == Continue;
            return (action == "accept" && choice is Continue or StayPaused) || action is "cancel" or "decline";
        }

        internal static async Task SendAsync(Stream stream, Prompt prompt, JObject handoff, CancellationToken cancellation)
        {
            const string header = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false);
            await WriteEventAsync(stream, new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = prompt.Id, ["method"] = "elicitation/create",
                ["params"] = FormRequest(prompt, handoff),
            }, cancellation).ConfigureAwait(false);
        }

        internal static JObject FormRequest(Prompt prompt, JObject handoff)
        {
            var message = $"{handoff.Value<string>("user_message")}。请在 {handoff.Value<string>("site")} 的浏览器标签页完成后回到此处确认。";
            return new JObject
            {
                ["message"] = message,
                ["_meta"] = new JObject
                {
                    [HandoffMetadata] = new JObject { ["id"] = prompt.HandoffId },
                },
                ["requestedSchema"] = new JObject
                {
                    ["type"] = "object", ["required"] = new JArray("confirmation"),
                    ["properties"] = new JObject
                    {
                        ["confirmation"] = new JObject
                        {
                            ["type"] = "string", ["title"] = "处理结果",
                            ["enum"] = new JArray(Continue, StayPaused),
                        },
                    },
                },
            };
        }

        internal static async Task KeepAliveAsync(Stream stream, CancellationToken cancellation)
        {
            using var write = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            write.CancelAfter(TimeSpan.FromSeconds(10));
            await stream.WriteAsync(KeepAlive, 0, KeepAlive.Length, write.Token).ConfigureAwait(false);
            await stream.FlushAsync(write.Token).ConfigureAwait(false);
        }

        internal static async Task WriteEventAsync(Stream stream, JObject message, CancellationToken cancellation)
        {
            var bytes = Encoding.UTF8.GetBytes("event: message\ndata: " + message.ToString(Formatting.None) + "\n\n");
            await stream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false);
            await stream.FlushAsync(cancellation).ConfigureAwait(false);
        }
    }
}
