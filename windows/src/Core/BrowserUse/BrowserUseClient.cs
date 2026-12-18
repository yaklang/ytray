#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    // One initialized MCP client. Never infer ownership from a page title or
    // a Chrome group name. Clients without a session get a fresh scope per call.
    internal sealed class BrowserUseClient
    {
        internal DateTimeOffset Expires;
        internal bool CanAsk;
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> Waits = new();
        private readonly SemaphoreSlim _opens = new SemaphoreSlim(1, 1);
        private readonly List<(string Task, string Instance, string Id)> _groups = new();
        private readonly object _viewLock = new();
        // A baseline is only a returned view, never a grant to use its old references.
        private readonly List<(JObject View, string Scope, string? Document)> _views = new();

        internal void Project(JObject view, string detail, string? since, string scope = "", bool takeOwnership = false)
        {
            var document = view["document_scope"]?.Value<string>();
            view.Remove("document_scope");
            if (view["capture_id"] == null) return;
            lock (_viewLock)
            {
                bool SameFrame(JObject item) => JToken.DeepEquals(view["page_id"], item["page_id"])
                    && JToken.DeepEquals(view["frame_id"], item["frame_id"]);
                var index = _views.FindIndex(item => SameFrame(item.View));
                var baseline = index < 0 ? default : _views[index];
                if (index >= 0) _views.RemoveAt(index);
                if (detail == "summary")
                {
                    view.Remove("nodes");
                    view.Remove("frames");
                    if ((string?)view["text"] is string text && text.Length > 1200)
                    {
                        view["text"] = text.Substring(0, char.IsHighSurrogate(text[1199]) ? 1199 : 1200);
                        view["truncated"] = true;
                    }
                }
                else if (detail == "interactive") view.Remove("text");
                // Partial projections cannot serve as a full baseline. A standalone
                // full observation is detached and serialized once by the caller.
                // Patches mutate the reply below, so preserve their unmodified view.
                if (detail == "interactive" || detail == "summary") return;
                var snapshot = takeOwnership && detail == "full" ? view : new JObject(view);
                _views.Insert(0, (snapshot, scope, document));
                if (_views.Count > 4) _views.RemoveAt(4);
                if (detail != "changes" && detail != "delta") return;
                var previous = baseline.View;
                if (previous == null || since == null || since != (string?)previous["capture_id"] ||
                    baseline.Scope != scope || baseline.Document != document || (detail == "delta" && document == null) ||
                    !JToken.DeepEquals(view["url"], previous["url"]))
                {
                    view["baseline_reset"] = true;
                    return;
                }
                var unchanged = new JArray();
                foreach (var field in new[] { "text", "nodes", "frames" })
                {
                    if (view[field] == null || !JToken.DeepEquals(view[field], previous[field])) continue;
                    unchanged.Add(field);
                    view.Remove(field);
                }
                if (detail == "delta" && previous["nodes"] is JArray old && view["nodes"] is JArray nodes
                    && previous.Value<bool>("truncated") == view.Value<bool>("truncated"))
                {
                    // Index into the ordered result, not node ids (which can be reassigned).
                    var replacements = new JObject();
                    for (var i = 0; i < nodes.Count; i++)
                        if (i >= old.Count || !JToken.DeepEquals(old[i], nodes[i]))
                            replacements[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = nodes[i]!.DeepClone();
                    var patch = new JObject { ["length"] = nodes.Count, ["replace"] = replacements };
                    if (patch.ToString(Newtonsoft.Json.Formatting.None).Length < nodes.ToString(Newtonsoft.Json.Formatting.None).Length)
                    {
                        view.Remove("nodes");
                        view["node_patch"] = patch;
                    }
                }
                view["unchanged"] = unchanged;
                view["since_capture"] = since;
            }
        }

        internal async Task<JObject> OpenAsync(JObject args, Func<JObject, Task<JObject>> open, CancellationToken token)
        {
            var input = new JObject(args);
            var task = (string?)input["task_id"] ?? "";
            input.Remove("task_id");
            if (input["group_name"] != null || input["group_id"] != null)
                return await open(input).ConfigureAwait(false);

            await _opens.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var instance = (string?)input["instance_id"];
                var existing = _groups.FindIndex(g => g.Task == task && (instance == null ||
                    string.Equals(g.Instance, instance, StringComparison.OrdinalIgnoreCase)));
                if (existing >= 0 && input["runtime_id"] == null && input["environment_id"] == null)
                {
                    input["instance_id"] = _groups[existing].Instance;
                    input["group_id"] = _groups[existing].Id;
                }
                else input["group_name"] = "YTray · " + Guid.NewGuid().ToString("N").Substring(0, 6);

                JObject opened;
                try { opened = await open(input).ConfigureAwait(false); }
                catch (BrowserUseException e) when (e.Code == "group_unavailable" && input["group_id"] != null)
                {
                    _groups.RemoveAt(existing);
                    throw; // Opening a tab may already have succeeded. Never replay it.
                }
                if (opened["instance_id"]?.Value<string>() is string id && opened["group_id"]?.Value<string>() is string group)
                {
                    _groups.RemoveAll(g => g.Task == task && g.Instance == id);
                    _groups.Insert(0, (task, id, group));
                    if (_groups.Count > 64) _groups.RemoveAt(64);
                }
                return opened;
            }
            finally { _opens.Release(); }
        }
    }
}
