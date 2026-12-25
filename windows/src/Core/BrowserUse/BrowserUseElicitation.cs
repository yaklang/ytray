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
        private const string AllowFiles = "允许本次共享";
        private const string DenyFiles = "拒绝";
        private const int SessionLimit = 32;
        // Reserve HTTP connections for the client's reply and other browser calls.
        private const int PromptLimit = 4;
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
        private readonly object _gate = new object();
        private readonly Dictionary<string, BrowserUseClient> _sessions = new Dictionary<string, BrowserUseClient>(StringComparer.Ordinal);
        private readonly Dictionary<string, Prompt> _pending = new Dictionary<string, Prompt>(StringComparer.Ordinal);

        internal sealed class Prompt : IDisposable
        {
            private readonly BrowserUseElicitation _owner;
            internal string Id { get; } = Guid.NewGuid().ToString("N");
            internal string SessionId { get; }
            internal string? HandoffId { get; }
            internal TaskCompletionSource<bool> Reply { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Prompt(BrowserUseElicitation owner, string sessionId, string? handoffId)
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
            var canAsk = protocol != "2025-03-26" && capabilities["elicitation"] is JObject elicitation
                && (!elicitation.HasValues || elicitation["form"] is JObject);
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var id in _sessions.Where(item => item.Value.Expires <= now && !HasPendingPrompt(item.Key)).Select(item => item.Key).ToArray())
                    _sessions.Remove(id);
                if (_sessions.Count >= SessionLimit) return null;
                var session = Guid.NewGuid().ToString("N");
                _sessions.Add(session, new BrowserUseClient { CanAsk = canAsk, Expires = now + SessionLifetime });
                return session;
            }
        }

        internal BrowserUseClient? TouchSession(string session)
        {
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_sessions.TryGetValue(session, out var client) || (client.Expires <= now && !HasPendingPrompt(session))) return null;
                client.Expires = now + SessionLifetime;
                return client;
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

        internal Prompt? TryBegin(string? session, string? acceptHeader, string? handoff)
        {
            if (session == null || acceptHeader?.Split(',').Any(type =>
                string.Equals(type.Split(';')[0].Trim(), "text/event-stream", StringComparison.OrdinalIgnoreCase)) != true)
                return null;
            lock (_gate)
            {
                if (!_sessions.TryGetValue(session, out var client) || !client.CanAsk || _pending.Count >= PromptLimit
                    || (handoff != null && _pending.Values.Any(item => item.HandoffId == handoff))) return null;
                var prompt = new Prompt(this, session, handoff);
                _pending.Add(prompt.Id, prompt);
                return prompt;
            }
        }

        internal bool Receive(string? session, JObject response)
        {
            if (session == null || response["id"]?.Type != JTokenType.String) return false;
            lock (_gate)
            {
                if (!_pending.TryGetValue((string)response["id"]!, out var prompt) || prompt.SessionId != session)
                    return false;
                if (response["error"] is JObject error && response["result"] == null)
                {
                    if (prompt.HandoffId != null) return prompt.Reply.TrySetResult(false);
                    // Never echo arbitrary client messages or paths into model output.
                    var limited = ((error["data"] as JObject)?["reason"] as JValue)?.Value as string == "elicitation_limit";
                    var invalid = error["code"]?.Type == JTokenType.Integer && error["code"]!.ToString() == "-32602";
                    var code = limited ? "file_approval_limit" : invalid ? "file_approval_invalid" : "file_approval_unavailable";
                    var reason = limited ? "The client reached its tool question limit."
                        : invalid ? "The client rejected the form schema." : "The client could not process the file approval form.";
                    return prompt.Reply.TrySetException(new BrowserUseException(code,
                        reason + " No files were read. Do not retry automatically."));
                }
                if (response["error"] != null || response["result"] is not JObject answer) return false;
                var action = (answer["action"] as JValue)?.Value as string;
                if (action is "cancel" or "decline") return prompt.Reply.TrySetResult(false);
                if (action != "accept" || answer["content"] is not JObject content || content.Count != 1) return false;
                var files = prompt.HandoffId == null;
                var choice = (content[files ? "file_access" : "confirmation"] as JValue)?.Value as string;
                if (choice == (files ? DenyFiles : StayPaused)) return prompt.Reply.TrySetResult(false);
                return choice == (files ? AllowFiles : Continue) && prompt.Reply.TrySetResult(true);
            }
        }

        internal static async Task SendAsync(Stream stream, Prompt prompt, JObject form, CancellationToken cancellation)
        {
            const string header = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false);
            await WriteEventAsync(stream, new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = prompt.Id, ["method"] = "elicitation/create",
                ["params"] = form,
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

        internal static JObject FileForm(string origin, string[] paths) => new JObject
        {
            ["message"] = $"允许 {origin} 使用 {paths.Length} 个本地文件吗？",
            ["requestedSchema"] = new JObject
            {
                ["type"] = "object",
                ["description"] = $"{origin}\n{string.Join("\n", paths)}\n仅限当前标签页，授权最长 10 分钟。网站可能立即上传文件。",
                ["required"] = new JArray("file_access"),
                ["properties"] = new JObject
                {
                    ["file_access"] = new JObject
                    {
                        ["type"] = "string", ["title"] = "文件共享", ["enum"] = new JArray(DenyFiles, AllowFiles),
                    },
                },
            },
        };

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
