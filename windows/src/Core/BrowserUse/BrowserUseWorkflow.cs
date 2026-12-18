#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    internal sealed class BrowserUseWorkflow
    {
        private readonly object _gate = new object();
        private readonly LinkedList<ActionReceipt> _actions = new LinkedList<ActionReceipt>();
        private readonly Dictionary<string, Handoff> _handoffs = new Dictionary<string, Handoff>(StringComparer.Ordinal);
        private readonly Queue<(string Id, string PageId, string Outcome)> _finished = new Queue<(string, string, string)>();
        private readonly HashSet<string> _stopped = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _active = new Dictionary<string, int>(StringComparer.Ordinal);

        internal sealed class ActionReceipt
        {
            internal string Id { get; } = Guid.NewGuid().ToString("N");
            internal string PageId { get; }
            internal Guid InstanceId { get; }
            internal string Origin { get; }
            internal string Scope { get; }
            internal long DocumentVersion { get; }
            internal string Method { get; }
            internal bool RequireReadback { get; }
            internal long StartedTick { get; }
            internal long? ReadbackAllowedTick { get; set; }
            internal long? DispatchedTick { get; set; }
            internal string? LinkedPageId { get; set; }
            internal JObject Entry { get; }

            internal ActionReceipt(BrowserUseSession page, string method, long startedTick, bool requireReadback)
            {
                PageId = page.Id;
                InstanceId = page.InstanceId;
                Origin = page.Origin;
                Scope = page.WorkflowScope;
                DocumentVersion = page.DocumentVersion;
                Method = method;
                RequireReadback = requireReadback;
                StartedTick = startedTick;
                Entry = Summary(page);
                Entry["id"] = Id;
                Entry["method"] = method;
                Entry["state"] = "running";
                Entry["started_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }

        private sealed class Handoff
        {
            internal string Id { get; } = Guid.NewGuid().ToString("N");
            internal string Scope { get; }
            internal string PageId { get; }
            internal JObject Entry { get; }
            internal TaskCompletionSource<bool> Ready { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<string> Finished { get; } = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Handoff(BrowserUseSession page, string reason, string? challenge)
            {
                Scope = page.WorkflowScope;
                PageId = page.Id;
                Entry = Summary(page);
                Entry["id"] = Id;
                Entry["reason"] = reason;
                if (challenge != null) Entry["challenge"] = challenge;
                Entry["requires_user_action"] = true;
                Entry["user_message"] = (reason, challenge) switch
                {
                    ("verification", "slider") => "YTray 请求你完成登录滑块验证",
                    ("verification", _) => "YTray 请求你完成网页验证",
                    ("sign_in", _) => "YTray 请求你完成网站登录",
                    _ => "YTray 请求你接管浏览器",
                };
                Entry["site"] = new Uri(page.Origin).Authority;
            }
        }

        private sealed class Operation : IDisposable
        {
            private Action? _release;
            internal Operation(Action release) => _release = release;
            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }

        internal static string GroupScope(Guid instance, Guid group) => instance.ToString("N") + "/" + group.ToString("N");

        internal IDisposable Enter(string scope)
        {
            lock (_gate)
            {
                RequireRunning(scope);
                if (_handoffs.TryGetValue(scope, out var handoff))
                    throw new BrowserUseException("handoff_required", "This browser task is paused. Resume it in the client after the user finishes.", handoffId: handoff.Id);
                _active.TryGetValue(scope, out var count);
                _active[scope] = count + 1;
            }
            return new Operation(() =>
            {
                lock (_gate)
                {
                    if (_active[scope] == 1)
                    {
                        _active.Remove(scope);
                        if (_handoffs.TryGetValue(scope, out var handoff)) handoff.Ready.TrySetResult(true);
                    }
                    else _active[scope]--;
                }
            });
        }

        internal ActionReceipt Start(BrowserUseSession page, string method, long? startedTick = null, bool requireReadback = false)
        {
            var receipt = new ActionReceipt(page, method, startedTick ?? Stopwatch.GetTimestamp(), requireReadback);
            lock (_gate)
            {
                _actions.AddFirst(receipt);
                if (_actions.Count > 60) _actions.RemoveLast();
            }
            return receipt;
        }

        internal void Complete(ActionReceipt action, JObject? result, string? error, bool verifying = false)
        {
            lock (_gate)
            {
                action.Entry["state"] = error != null ? "failed" : verifying ? "verifying"
                    : (string?)result?["status"] == "partial" ? "partial" : "dispatched";
                if (error != null) action.Entry["error_code"] = error;
                else if (action.Method == "click" && (string?)result?["status"] == "dispatched")
                {
                    action.LinkedPageId = (string?)result?["opened_page_id"];
                    if (!verifying) action.DispatchedTick = Stopwatch.GetTimestamp();
                }
                if (result?["label"]?.Type == JTokenType.String && (string?)result["label"] is string label)
                    action.Entry["label"] = label.Substring(0, Math.Min(label.Length, 160));
                action.Entry["can_preview"] = error == null && result?.Value<bool>("preview_ready") == true;
            }
        }

        internal JObject? LastAction(string pageId)
        {
            lock (_gate)
            {
                var latest = _actions.FirstOrDefault(action => action.PageId == pageId);
                return latest == null ? null : new JObject
                {
                    ["action_id"] = latest.Id, ["method"] = latest.Method, ["state"] = (string?)latest.Entry["state"],
                    ["automatic_replay_allowed"] = false,
                };
            }
        }

        internal ActionReceipt FindAction(string id, bool preview = false)
        {
            lock (_gate)
            {
                var action = _actions.FirstOrDefault(item => item.Id == id);
                if (action == null || (string?)action.Entry["state"] is "running" or "failed")
                    throw new BrowserUseException("action_unavailable", "The browser action is unavailable.");
                if (preview && action.Entry.Value<bool>("can_preview") != true)
                    throw new BrowserUseException("preview_unavailable", "This action has no page preview.");
                return action;
            }
        }

        internal void RecordVerification(ActionReceipt action, JObject verification)
        {
            lock (_gate)
            {
                if ((string?)action.Entry["state"] == "verified") return;
                var status = verification.Value<string>("status");
                action.Entry["state"] = status == "failed" ? "verification_failed" : status;
                if ((status is "observed" or "unverified") && action.ReadbackAllowedTick == null)
                    action.ReadbackAllowedTick = Stopwatch.GetTimestamp();
                action.Entry["verification_reason"] = verification["reason"]?.DeepClone();
                if (verification["http_status"] != null)
                    action.Entry["http_status"] = verification["http_status"]!.DeepClone();
            }
        }

        internal bool CanUseReadback(ActionReceipt action, ActionReceipt readback)
        {
            lock (_gate)
            {
                if (readback.Method == "open")
                    return action.ReadbackAllowedTick is long allowed && readback.StartedTick > allowed;
                // Only a later link from the original document may serve as direct readback.
                return readback.LinkedPageId != null && readback.PageId == action.PageId
                    && readback.DocumentVersion == action.DocumentVersion
                    && (string?)action.Entry["state"] is "dispatched" or "observed" or "unverified"
                    && (action.ReadbackAllowedTick ?? action.DispatchedTick) is long after && readback.StartedTick > after
                    && !_actions.Any(item => item.PageId == readback.LinkedPageId);
            }
        }

        internal JObject RequestHandoff(BrowserUseSession page, string reason, string? challenge = null)
        {
            lock (_gate)
            {
                RequireRunning(page.WorkflowScope);
                if (!_handoffs.TryGetValue(page.WorkflowScope, out var handoff))
                {
                    if (_handoffs.Count >= 32)
                        throw new BrowserUseException("handoff_limit", "Resume an existing browser handoff before starting another.");
                    handoff = new Handoff(page, reason, challenge);
                    _handoffs.Add(handoff.Scope, handoff);
                    if (!_active.ContainsKey(handoff.Scope)) handoff.Ready.TrySetResult(true);
                }
                return Describe(handoff);
            }
        }

        internal string GetHandoffPage(string id)
        {
            lock (_gate) return ReadyHandoff(id).PageId;
        }

        internal JObject? FindHandoff(string id)
        {
            lock (_gate)
            {
                var handoff = _handoffs.Values.FirstOrDefault(item => item.Id == id);
                return handoff == null ? null : Describe(handoff);
            }
        }

        internal (Task Ready, Task<string> Finished)? GetHandoffSignals(string id)
        {
            lock (_gate)
            {
                var handoff = _handoffs.Values.FirstOrDefault(item => item.Id == id);
                if (handoff != null) return (handoff.Ready.Task, handoff.Finished.Task);
                var ended = _finished.FirstOrDefault(item => item.Id == id);
                return ended.Id == null ? null : (Task.CompletedTask, Task.FromResult(ended.Outcome));
            }
        }

        internal void Resume(string id, IEnumerable<BrowserUseSession> sessions)
        {
            lock (_gate)
            {
                if (_finished.Any(item => item.Id == id && item.Outcome == "resumed")) return;
                var handoff = ReadyHandoff(id);
                var pages = sessions.Where(page => page.WorkflowScope == handoff.Scope && page.IsConnected).ToArray();
                if (!pages.Any(page => page.Id == handoff.PageId))
                {
                    Finish(handoff, "resume_failed");
                    throw new BrowserUseException("handoff_page_unavailable",
                        "The original tab is no longer connected. Ask the user to select the tab again.", handoffId: id);
                }
                foreach (var page in pages) page.ResetAfterHandoff();
                Finish(handoff, "resumed");
            }
        }

        private void Finish(Handoff handoff, string outcome)
        {
            _handoffs.Remove(handoff.Scope);
            _finished.Enqueue((handoff.Id, handoff.PageId, outcome));
            if (_finished.Count > 32) _finished.Dequeue();
            handoff.Ready.TrySetResult(true);
            handoff.Finished.TrySetResult(outcome);
        }

        private void RequireRunning(string scope)
        {
            if (_stopped.Contains(scope))
                throw new BrowserUseException("task_stopped", "The user stopped this task. Do not retry or change tabs to continue it.");
        }

        // A stop blocks further dispatches, including other tabs in the group.
        // It never closes a user tab or claims that a dispatched write was undone.
        internal void Stop(BrowserUseSession page)
        {
            lock (_gate)
            {
                _stopped.Add(page.WorkflowScope);
                if (_handoffs.TryGetValue(page.WorkflowScope, out var handoff)) Finish(handoff, "stopped");
            }
        }

        internal bool CanReconnect(BrowserUseSession page)
        {
            lock (_gate) return !_stopped.Contains(page.WorkflowScope) && !_handoffs.ContainsKey(page.WorkflowScope);
        }

        internal void Disconnected(BrowserUseSession page, IEnumerable<BrowserUseSession> pages)
        {
            lock (_gate)
            {
                if (!pages.Any(item => item.WorkflowScope == page.WorkflowScope))
                    _stopped.Remove(page.WorkflowScope);
            }
        }

        internal async Task<JObject> WaitForHandoffAsync(string id, CancellationToken cancellation)
        {
            Handoff handoff;
            lock (_gate)
            {
                var completed = _finished.FirstOrDefault(item => item.Id == id);
                if (completed.PageId != null) return HandoffOutcome(id, completed.PageId, completed.Outcome);
                handoff = _handoffs.Values.FirstOrDefault(item => item.Id == id)
                    ?? throw new BrowserUseException("handoff_unavailable", "The browser handoff is unavailable.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            await Task.WhenAny(handoff.Finished.Task, Task.Delay(TimeSpan.FromSeconds(20), timeout.Token)).ConfigureAwait(false);
            timeout.Cancel();
            cancellation.ThrowIfCancellationRequested();
            lock (_gate)
                return HandoffOutcome(id, handoff.PageId, handoff.Finished.Task.IsCompleted
                    ? handoff.Finished.Task.Result : (string)Describe(handoff)["state"]!);
        }

        internal JObject Snapshot(IEnumerable<BrowserUseSession> sessions)
        {
            lock (_gate)
            {
                var pages = sessions.Where(page => page.IsConnected).ToArray();
                var tasks = new JArray();
                foreach (var group in pages.GroupBy(page => page.WorkflowScope))
                {
                    _handoffs.TryGetValue(group.Key, out var handoff);
                    var latest = _actions.FirstOrDefault(item => item.Scope == group.Key);
                    var target = group.FirstOrDefault(page => page.Id == (handoff?.PageId ?? latest?.PageId))
                        ?? group.FirstOrDefault(page => page.HasBeenObserved);
                    if (target == null && !_stopped.Contains(group.Key) && handoff == null && latest == null) continue;
                    target ??= group.First();
                    var item = Summary(target);
                    item["state"] = _stopped.Contains(group.Key) ? "stopped" : handoff == null ? "running" : Describe(handoff)["state"];
                    if (handoff != null) item["handoff_id"] = handoff.Id;
                    tasks.Add(item);
                }
                return new JObject
                {
                    ["tasks"] = tasks,
                    ["activities"] = new JArray(_actions.Select(action => action.Entry.DeepClone())),
                    ["handoffs"] = new JArray(_handoffs.Values.Select(Describe)),
                    ["selections"] = new JArray(sessions.SelectMany(page => page.Selections()).OrderByDescending(item => item.Value<long>("selected_at")).Take(24)),
                };
            }
        }

        private Handoff ReadyHandoff(string id)
        {
            var handoff = _handoffs.Values.FirstOrDefault(item => item.Id == id)
                ?? throw new BrowserUseException("handoff_unavailable", "The browser handoff has already ended.");
            if (_active.ContainsKey(handoff.Scope))
                throw new BrowserUseException("handoff_pending", "Wait for the current browser action to finish.");
            return handoff;
        }

        private JObject Describe(Handoff handoff)
        {
            var item = (JObject)handoff.Entry.DeepClone();
            item["state"] = _active.ContainsKey(handoff.Scope) ? "pausing" : "waiting_for_user";
            return item;
        }

        private static JObject HandoffOutcome(string id, string page, string status) => new JObject
        {
            ["handoff_id"] = id, ["page_id"] = page, ["status"] = status, ["requires_observation"] = status == "resumed",
        };

        private static JObject Summary(BrowserUseSession page)
        {
            var info = page.Info;
            info.Remove("url");
            info.Remove("managed");
            if ((string?)info["title"] is string title && title.Length > 160)
                info["title"] = title.Substring(0, 160);
            return info;
        }
    }
}
