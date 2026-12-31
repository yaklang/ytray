#nullable enable
using System;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    internal static class BrowserUseTools
    {
        internal const string HandoffInstructions = "Use the client's structured questions when the requested site, account or record is materially ambiguous. Before an external send, purchase, deletion or permission change that the user has not explicitly authorized, name the target and effect and wait for confirmation. Recognized verification pauses browser actions and prompts the user automatically. Use browser_request_handoff for other human steps. If requires_user_action is true and elicitation_sent is absent, relay user_message through your client's interactive user prompt. Keep the task paused when the user postpones or dismisses the prompt. After state=resumed, observe the same page_id and verify the required state before continuing. Do not repeat a login submission after a handoff.";

        private const string Prefix = "browser_";
        private const string PageIdPattern = @"p(?:[0-9a-f]{8}-)?[1-9][0-9]{0,18}";
        private static readonly Regex PageId = new Regex("^" + PageIdPattern + "$", RegexOptions.CultureInvariant);
        private static readonly Regex CaptureId = new Regex("^" + PageIdPattern + @"c[1-9][0-9]{0,18}$", RegexOptions.CultureInvariant);
        private static readonly Regex NodeId = new Regex(@"^n[0-9a-z]{1,12}$", RegexOptions.CultureInvariant);
        private static readonly Regex ReferenceId = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private static readonly JObject Page = new JObject { ["page_id"] = String("Page ID from browser_list_pages.") };
        private static readonly JObject Open = new JObject
        {
            ["new_draft"] = new JObject { ["type"] = "boolean", ["description"] = "Protect all subsequent browser actions in this MCP session for new drafts. Requires a persistent session. End the session to reset." },
            ["url"] = String("HTTP or HTTPS URL to open."),
            ["switch_action_id"] = String("Use only the switch_target returned by browser_click to attach the exact new editor tab once. Requires instance_id and the exact URL in switch_target."),
            ["instance_id"] = new JObject { ["type"] = "string", ["format"] = "uuid",
                ["description"] = "Copy the full instance UUID from browser_list_instances or browser_list_pages. A display number or badge is not an ID." },
            ["environment_id"] = String("Saved environment ID from browser_list_environments. Applies only when creating an instance."),
            ["runtime_id"] = String("Browser runtime ID from browser_list_runtimes. Starts a new profile."),
            ["use_proxy"] = new JObject { ["type"] = "boolean", ["description"] = "Use the proxy configured in the YTray quick launch widget when starting a new instance. Defaults to false." },
            ["background"] = new JObject { ["type"] = "boolean", ["default"] = true, ["description"] = "false selects the new tab in its window. Use browser_focus only if the user requests foreground activation." },
            ["group_name"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 80, ["description"] = "Create a task tab group with this title." },
            ["task_id"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 96, ["description"] = "Optional separate tab group within this session." },
            ["group_id"] = String("Reuse a Browser Use tab group ID from a previous browser_open result in this instance."),
        };
        private static readonly JObject Node = new JObject
        {
            ["page_id"] = Page["page_id"]!.DeepClone(),
            ["capture_id"] = String("Capture ID from the latest browser_observe on this page."),
            ["node_id"] = String("Node ID from the same observation."),
        };
        private static readonly JObject Observe = new JObject(Page)
        {
            ["detail"] = new JObject { ["type"] = "string", ["enum"] = new JArray("full", "summary", "interactive", "editor", "changes", "delta"),
                ["description"] = "Default full. summary: text. interactive: controls. editor: title, body, images, formatting and empty/truncated flags. Report missing_formatting differences without repeating the paste. Activate click_only controls to reveal the real input. Check editable_body frames. If selection_active=true, changed_since_input=true or value_matches_view=false, check the original text and selection before doing anything else. With since_capture use changes for changed sections or delta for sparse node_patch. Resize prior nodes to length, then apply replace by zero-based index. Reset means use the new full view." },
            ["query"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 160,
                ["description"] = "Find matching controls and a short visible text excerpt now. Returns at most 24 controls, enabled first, plus matched_controls. Omit wait_for." },
            ["since_capture"] = String("Latest capture_id for this page and frame in this session. A missing baseline returns a full view."),
            ["wait_for"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 160,
                ["description"] = "Optional visible text or enabled control label. Wait up to 3 seconds; returns the latest capture and wait_status ready or timeout." },
            ["frame_id"] = new JObject
            {
                ["type"] = "integer", ["minimum"] = 0, ["maximum"] = int.MaxValue,
                ["description"] = "Omit or use 0 for the main document. A positive ID selects a child frame from the previous observation.",
            },
        };
        private static readonly JObject ExpectedOutcome = new JObject
        {
            ["expected_text"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 300 },
            ["expected_url"] = String("Exact HTTP(S) URL of the document."),
            ["require_readback"] = new JObject
            {
                ["type"] = "boolean", ["description"] = "Set true for a write. A page change alone leaves the result unverified until a fresh readback.",
            },
            ["expected_request"] = new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("method", "path"),
                ["description"] = "Match a same-origin request initiated by this action.",
                ["properties"] = new JObject
                {
                    ["method"] = new JObject { ["type"] = "string", ["enum"] = new JArray("GET", "POST", "PUT", "PATCH", "DELETE") },
                    ["path"] = new JObject { ["type"] = "string", ["maxLength"] = 512, ["description"] = "Exact URL path without a query or fragment." },
                },
            },
        };
        private static readonly JObject Click = new JObject(Node)
        {
            ["draft_only"] = new JObject { ["type"] = "boolean", ["description"] = "Draft editing only. Block publishing, deletion and resets. Native submit buttons must explicitly say Save draft. Stop if the action is unclear." },
            ["expect"] = new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["properties"] = ExpectedOutcome.DeepClone(),
                ["oneOf"] = new JArray(Requires("expected_text"), Requires("expected_url")),
                ["description"] = "Optional. Set exactly one of expected_text or expected_url. If unknown, omit expect and inspect observation. require_readback alone is invalid.",
            },
        };
        private static readonly JObject Type = new JObject(Node)
        {
            ["format"] = new JObject { ["type"] = "string", ["enum"] = new JArray("markdown"),
                ["description"] = "Render Markdown in a rich text body. Use mode=replace on a blank body, then mode=append for further text. Omit input_method. Markdown does not support mode=insert. Omit images and any separate title. Check the editor readback." },
            ["empty_only"] = new JObject { ["type"] = "boolean", ["description"] = "Require an empty editor or field before the initial entry." },
            ["text"] = new JObject { ["type"] = "string", ["maxLength"] = 8_000, ["description"] = "Text to enter." },
            ["mode"] = new JObject { ["type"] = "string", ["enum"] = new JArray("replace", "insert", "append"), ["default"] = "replace",
                ["description"] = "Use insert at the caret or selection. Use append for subsequent chunks of long text at the end." },
            ["input_method"] = new JObject { ["type"] = "string", ["enum"] = new JArray("native"),
                ["description"] = "Use native browser editing for controls that require trusted input events." },
        };
        private static readonly JObject Scroll = new JObject(Node)
        {
            ["delta_y"] = new JObject
            {
                ["type"] = "integer", ["minimum"] = -5_000, ["maximum"] = 5_000,
                ["description"] = "Vertical pixels. Omit when scrolling to a node.",
            },
        };

        private static readonly JArray ScrollModes = new JArray(
            new JObject { ["required"] = new JArray("page_id", "delta_y"), ["not"] = new JObject { ["anyOf"] = new JArray(Requires("capture_id"), Requires("node_id")) } },
            new JObject { ["required"] = new JArray("page_id", "capture_id", "node_id"), ["not"] = Requires("delta_y") });

        internal static readonly JArray Definitions = new JArray(
            DefineOpen(),
            Define("list_pages", "List shared tabs only. First call with {}. Restored background tabs may be absent. Never guess an ID. With group_id, resume a live group and see the latest retained action per page. Observe again before continuing. Never replay an uncertain write.", new JObject { ["instance_id"] = Open["instance_id"]!.DeepClone(), ["group_id"] = String("Group UUID from browser_open.") }, true),
            Define("list_instances", "List running YTray instances, pid for matching native windows, runtimes, and extension readiness. An empty list does not require user action. Call browser_open with the URL to start a browser automatically.", new JObject(), true),
            Define("observe", "Read the main document by default. A positive frame_id selects one listed same-origin child frame. Only the latest capture on this page is valid. Re-observe after switching frames.", Observe, true, "page_id"),
            Define("probe_toolbar", "Hover over unnamed editor toolbar buttons to find a visible tooltip such as 图片. No clicks. Use only when a normal query cannot find a named tool.", new JObject(Page)
            {
                ["query"] = Observe["query"]!.DeepClone()
            }, false, "page_id", "query"),
            Define("fill", "Fill 2-4 fields from one capture. Supports text, multiline contenteditable and select by unique label. For multiple=true replace all choices with one label per line. No clicks. On partial, check checked_nodes, unconfirmed_nodes and optional stopped_at. Re-observe missing values. Never replay the batch.", new JObject(Page)
            {
                ["capture_id"] = Node["capture_id"]!.DeepClone(),
                ["fields"] = new JObject
                {
                    ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 4,
                    ["items"] = new JObject
                    {
                        ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("node_id", "text"),
                        ["properties"] = new JObject { ["node_id"] = Node["node_id"]!.DeepClone(), ["text"] = Type["text"]!.DeepClone() },
                    },
                },
            }, false, "page_id", "capture_id", "fields"),
            Define("type", "Enter text in one field. Outside new drafts prefer browser_fill for multiple fields. For select use a unique enabled option label. For multiple=true replace all choices with one label per line. For rich drafts use format=markdown. Preserve source line endings at chunk boundaries. Without a trailing newline, the caret may stay inside the last paragraph. Standalone whitespace appends are blocked in protected drafts. For a range slider, pass an exact numeric text within range.min/max and step. Check range_value after the change. Read back the input result before using it. Returns an action_id.", Type, false, "page_id", "capture_id", "node_id", "text"),
            Define("click", "Click once. For an editor switch or draft, check the site and any draft ID. If switch_target is present, pass it unchanged to browser_open once. Opening just the URL duplicates the tab. Check the new page for editor_mode or saved content. For other links check observation.page_id. Never replay an uncertain click.", Click, false, "page_id", "capture_id", "node_id"),
            Define("list_runtimes", "List browsers installed or configured in YTray. Use a runtime ID to start a new browser instance.", new JObject(), true),
            Define("list_environments", "List saved browser environments for opening a new browser instance.", new JObject(), true),
            Define("focus", "Activate the tab and bring its browser window to the foreground. Use only when the user explicitly asks to see or activate the page.", Page, false, "page_id"),
            Define("request_files", "For new drafts require detail=editor with draft_state blank_body or body_present first. Each batch requires MCP form confirmation. Do not ask separately or retry a denied request. Request one batch for this managed page (12 nonempty files, 8 MiB total). Supply absolute local paths on the YTray computer. Returns file_ids for this page only, valid up to 10 minutes or until navigation or another batch. Grants access only. Do not open an upload dialog to request access. On confirmed expiry, recheck the page and request only outstanding files. Do not replay completed or uncertain deliveries.", new JObject(Page)
            {
                ["capture_id"] = Node["capture_id"]!.DeepClone(),
                ["paths"] = new JObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 12, ["items"] = String("Absolute local file path.") },
            }, false, "page_id", "capture_id", "paths"),
            Define("set_files", "Deliver previously approved files. Use mode=paste for a rich editor body, input only for an observed file input or its associated control, drop for a drop target. A site may upload immediately. input_state describes the control after dispatch (retained, cleared, detached or changed), not upload success. Verify the site before continuing. Never resend based on selected=false. On editor_changed or editor_selection, inspect once and stop edits. Never append placeholder characters, renew or resend to bypass the guard.", new JObject(Node)
            {
                ["file_ids"] = new JObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 12, ["items"] = String("ID from browser_request_files.") },
                ["mode"] = new JObject { ["type"] = "string", ["enum"] = new JArray("input", "paste", "drop"), ["default"] = "input" },
            }, false, "page_id", "capture_id", "node_id", "file_ids"),
            Define("observe_selection", "Resolve the exact element the user highlighted in the extension. Use the returned page_id, capture_id and selected_node.node_id. If the selection is stale, ask the user to select again.", new JObject
            {
                ["selection_id"] = String("Selection ID the user attached to the conversation."),
            }, true, "selection_id"),
            DefineHandoff(),
            Define("wait_handoff", "Wait up to twenty seconds for the user to resume a handoff. Wait again while it is pending. Observe a fresh page when status is resumed.", new JObject
            {
                ["handoff_id"] = String("ID returned by browser_request_handoff."),
            }, true, "handoff_id"),
            DefineVerify(),
            DefineScroll());

        private static JObject String(string description) => new JObject { ["type"] = "string", ["description"] = description };
        private static JObject Requires(string name) => new JObject { ["required"] = new JArray(name) };

        private static JObject Define(string name, string description, JObject properties, bool readOnly, params string[] required)
        {
            var fields = new JObject(properties);
            if (name is "open" or "type" or "fill" or "click" or "set_files" or "scroll")
            {
                fields["observe_after"] = new JObject
                {
                    ["type"] = "boolean", ["default"] = true,
                    ["description"] = "Return a fresh observation with the next capture_id, nodes and visible text in this result. Check it before calling observe again.",
                };
                fields["wait_for"] = Observe["wait_for"]!.DeepClone();
                description += " Returns an observation by default. Set observe_after=false to skip it.";
            }
            return McpToolTitles.AddTo(new JObject
            {
                ["name"] = Prefix + name, ["description"] = description,
                ["inputSchema"] = new JObject
                {
                    ["type"] = "object", ["properties"] = fields, ["additionalProperties"] = false,
                    ["required"] = new JArray(required),
                },
                ["annotations"] = new JObject { ["readOnlyHint"] = readOnly, ["openWorldHint"] = true },
            });
        }

        internal static bool AllowsHandoffPrompt(string? name) => name is "browser_request_handoff" or "browser_open" or "browser_probe_toolbar"
            or "browser_request_files" or "browser_set_files" or "browser_observe" or "browser_observe_selection" or "browser_click" or "browser_fill" or "browser_type" or "browser_scroll";

        private static JObject DefineHandoff()
        {
            return Define("request_handoff", "Pause this task for the user to complete login, verification or a manual step in the browser. Use reason=verification for a slider. YTray presents a confirmation through MCP Elicitation when the client supports it. " + HandoffInstructions, new JObject(Page)
            {
                ["reason"] = new JObject { ["type"] = "string", ["enum"] = new JArray("sign_in", "verification", "manual") },
                ["challenge"] = new JObject { ["type"] = "string", ["enum"] = new JArray("slider"), ["description"] = "Set when the verification visibly requires a slider." },
            }, false, "page_id", "reason");
        }

        private static JObject DefineScroll()
        {
            var tool = Define("scroll", "Scroll a shared page by delta_y pixels or scroll to a node from its latest observation.", Scroll, false, "page_id");
            tool["inputSchema"]!["oneOf"] = ScrollModes.DeepClone();
            return tool;
        }

        private static JObject DefineOpen()
        {
            var tool = Define("open", "For a visible new tab pass background=false and check observation.visibility. The default leaves the current tab selected. Reuses a managed browser or starts the default if none is running. Groups new tabs within this session and returns page_id and observation by default. If opening is uncertain, list pages before retrying.", Open, false, "url");
            tool["inputSchema"]!["oneOf"] = new JArray(
                new JObject { ["required"] = new JArray("instance_id"), ["not"] = new JObject { ["anyOf"] = new JArray(Requires("runtime_id"), Requires("environment_id"), Requires("use_proxy")) } },
                new JObject { ["anyOf"] = new JArray(Requires("runtime_id"), Requires("environment_id")), ["not"] = new JObject { ["anyOf"] = new JArray(Requires("instance_id"), Requires("group_id")) } },
                new JObject { ["not"] = new JObject { ["anyOf"] = new JArray(Requires("instance_id"), Requires("runtime_id"), Requires("environment_id"), Requires("group_id"), Requires("use_proxy")) } });
            return tool;
        }

        private static JObject DefineVerify()
        {
            var tool = Define("verify_action", "Requires expected_text or expected_url. Check a previous action only if the returned observation is insufficient. Use a fresh read-only result page to resolve a pending or interrupted write. Never repeat a submission just because verification timed out.", new JObject(ExpectedOutcome)
            {
                ["action_id"] = String("Action ID returned by Browser Use."),
                ["readback_action_id"] = String("Use the action_id of the link click that opened the read-only result tab, or of a fresh browser_open after an unverified write. Match expected_text on that tab."),
            }, true, "action_id");
            tool["inputSchema"]!["oneOf"] = new JArray(Requires("expected_text"), Requires("expected_url"));
            return tool;
        }

        internal static bool IsReferenceId(string? value) => value != null && ReferenceId.IsMatch(value);

        internal static bool TryPageUrl(string? value, out Uri uri)
        {
            if (value?.Length <= 8_192 && !value.Any(char.IsControl) && Uri.TryCreate(value, UriKind.Absolute, out var parsed)
                && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                && parsed.Host.Length > 0 && parsed.UserInfo.Length == 0)
            {
                uri = parsed;
                return true;
            }
            uri = null!;
            return false;
        }

        internal static string Origin(Uri uri) => new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.GetLeftPart(UriPartial.Authority);

        private static void ValidateId(JObject arguments, string field)
        {
            if (arguments[field] is JToken value && (value.Type != JTokenType.String || !Guid.TryParseExact((string?)value, "D", out _)))
                throw new BrowserUseException("invalid_arguments", field == "instance_id"
                    ? "Copy the exact UUID from browser_list_instances. Use browser_list_pages with {} to list shared tabs across instances."
                    : field + " must be an ID from the corresponding list tool.");
        }

        internal static (string Method, JObject Arguments) Parse(JObject parameters)
        {
            var name = parameters["name"]?.Type == JTokenType.String ? (string?)parameters["name"] : null;
            var tool = Definitions.FirstOrDefault(definition => (string?)definition["name"] == name);
            if (tool == null || name == null) throw new BrowserUseException("unknown_tool", "Unknown Browser Use tool.");
            if (parameters["arguments"] != null && !(parameters["arguments"] is JObject))
                throw new BrowserUseException("invalid_arguments", "arguments must be an object.");
            var arguments = parameters["arguments"] as JObject ?? new JObject();
            var schema = tool["inputSchema"]!;
            if (arguments.Properties().Any(property => schema["properties"]?[property.Name] == null)
                || schema["required"]!.Values<string>().Any(field => arguments[field!] == null))
                throw new BrowserUseException("invalid_arguments", "Check the tool's required and accepted fields.");
            if (arguments["observe_after"] is JToken after && after.Type != JTokenType.Boolean)
                throw new BrowserUseException("invalid_arguments", "observe_after must be a boolean.");
            if ((arguments["new_draft"] ?? arguments["draft_only"] ?? arguments["empty_only"]) is JToken guard && guard.Type != JTokenType.Boolean)
                throw new BrowserUseException("invalid_arguments", "Draft safeguards must be boolean.");
            if (arguments["query"] is JToken query
                && (query.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)query) || query.ToString().Length > 160 || arguments["wait_for"] != null))
                throw new BrowserUseException("invalid_arguments", "Use query with 1-160 characters or wait_for, not both.");
            if (arguments["wait_for"] is JToken wait
                && (wait.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)wait) || wait.ToString().Length > 160
                    || (bool?)arguments["observe_after"] == false))
                throw new BrowserUseException("invalid_arguments", "wait_for requires observation and 1-160 characters.");
            if (name == Prefix + "observe_selection")
            {
                if (arguments["selection_id"]?.Type != JTokenType.String || !IsReferenceId((string?)arguments["selection_id"]))
                    throw new BrowserUseException("invalid_arguments", "Use the selection ID attached by the user.");
                return ("observe_selection", arguments);
            }
            if (name == Prefix + "wait_handoff")
            {
                if (arguments["handoff_id"]?.Type != JTokenType.String || !IsReferenceId((string?)arguments["handoff_id"]))
                    throw new BrowserUseException("invalid_arguments", "Use the handoff ID returned by browser_request_handoff.");
                return ("wait_handoff", arguments);
            }
            if (name == Prefix + "verify_action")
            {
                if (arguments["action_id"]?.Type != JTokenType.String || !IsReferenceId((string?)arguments["action_id"]))
                    throw new BrowserUseException("invalid_arguments", "Use an action_id returned by Browser Use.");
                ValidateExpectedOutcome(arguments);
                if (arguments["readback_action_id"] is JToken readback && (readback.Type != JTokenType.String
                    || !IsReferenceId((string?)readback) || arguments["expected_text"] == null))
                    throw new BrowserUseException("invalid_arguments", "Use the action ID that opened the result page and the saved record's text for readback.");
                return ("verify_action", arguments);
            }
            ValidateId(arguments, "instance_id");
            ValidateId(arguments, "group_id");
            if (name == Prefix + "list_pages" || name == Prefix + "list_instances" || name == Prefix + "list_runtimes" || name == Prefix + "list_environments")
                return (name.Substring(Prefix.Length), arguments);
            if (name == Prefix + "open")
            {
                if (arguments["task_id"] is JToken task && (task.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)task) || task.ToString().Length > 96))
                    throw new BrowserUseException("invalid_arguments", "Use a nonempty task_id of at most 96 characters.");
                ValidateId(arguments, "runtime_id");
                ValidateId(arguments, "environment_id");
                var existingInstance = arguments["instance_id"] != null;
                if (arguments["switch_action_id"] is JToken follow
                    && (!existingInstance || follow.Type != JTokenType.String || !IsReferenceId((string?)follow)
                        || arguments["group_name"] != null || arguments["task_id"] != null))
                    throw new BrowserUseException("invalid_arguments", "Use the switch_target returned by browser_click.");
                var newInstance = arguments["runtime_id"] != null || arguments["environment_id"] != null;
                if ((existingInstance && newInstance)
                    || (arguments["use_proxy"] is JToken proxy && (!newInstance || proxy.Type != JTokenType.Boolean)))
                    throw new BrowserUseException("invalid_arguments", "Use url for automatic browser selection. Use instance_id for a specific running instance or runtime_id and/or environment_id to create a new one.");
                if (arguments["background"] is JToken background && background.Type != JTokenType.Boolean)
                    throw new BrowserUseException("invalid_arguments", "background must be a boolean.");
                if (arguments["group_id"] != null && (!existingInstance || arguments["group_name"] != null))
                    throw new BrowserUseException("invalid_arguments", "Reuse group_id in a running instance, or use group_name to create a group.");
                if (arguments["group_name"] is JToken title && (title.Type != JTokenType.String
                    || title.Value<string>() is not string groupName || string.IsNullOrWhiteSpace(groupName)
                    || groupName.Length > 80 || groupName.Any(char.IsControl)))
                    throw new BrowserUseException("invalid_arguments", "Group names must contain 1 to 80 characters.");
                if (arguments["url"]?.Type != JTokenType.String || !TryPageUrl((string?)arguments["url"], out _))
                    throw new BrowserUseException("invalid_arguments", "Use an absolute HTTP(S) URL without credentials.");
                return ("open", arguments);
            }
            if (arguments["page_id"]?.Type != JTokenType.String || !PageId.IsMatch((string)arguments["page_id"]!))
                throw new BrowserUseException("invalid_arguments", "page_id must be copied from browser_list_pages.");
            if (name == Prefix + "probe_toolbar")
                return ("observe", new JObject(arguments) { ["probe_toolbar"] = true });
            if (name == Prefix + "request_handoff")
            {
                if (arguments["reason"]?.Type != JTokenType.String || (string?)arguments["reason"] is not ("sign_in" or "verification" or "manual"))
                    throw new BrowserUseException("invalid_arguments", "Choose sign_in, verification or manual for the handoff reason.");
                if (arguments["challenge"] is JToken challenge && (challenge.Type != JTokenType.String
                    || (string?)challenge != "slider" || (string?)arguments["reason"] != "verification"))
                    throw new BrowserUseException("invalid_arguments", "Use challenge=slider only with reason=verification.");
                return ("request_handoff", arguments);
            }
            if (name == Prefix + "observe" && arguments["since_capture"] != null && arguments["detail"] == null)
                arguments["detail"] = "changes";
            if (name == Prefix + "observe" && ((arguments["detail"] != null && arguments["detail"]?.ToString() is not ("full" or "summary" or "interactive" or "editor" or "changes" or "delta"))
                || (arguments["since_capture"] is JToken since && (since.Type != JTokenType.String || !CaptureId.IsMatch(since.ToString())))))
                throw new BrowserUseException("invalid_arguments", "Use a supported detail and a valid since_capture ID.");
            if (name == Prefix + "observe" && arguments["frame_id"] is JToken frame
                && (frame.Type != JTokenType.Integer || !int.TryParse(frame.ToString(Formatting.None), out var frameId) || frameId < 0))
                throw new BrowserUseException("invalid_arguments", "Use a frame_id returned by browser_observe.");
            if (name == Prefix + "observe" || name == Prefix + "focus") return (name.Substring(Prefix.Length), arguments);
            if (name == Prefix + "scroll" && arguments["delta_y"] is JToken delta)
            {
                if (arguments["capture_id"] != null || arguments["node_id"] != null
                    || delta.Type != JTokenType.Integer || !int.TryParse(delta.ToString(Formatting.None), out var pixels)
                    || pixels < -5_000 || pixels > 5_000 || pixels == 0)
                    throw new BrowserUseException("invalid_arguments", "delta_y must be a nonzero integer between -5000 and 5000. Omit capture_id and node_id for pixel scrolling.");
                return ("scroll", arguments);
            }
            if (arguments["capture_id"]?.Type != JTokenType.String || !CaptureId.IsMatch((string)arguments["capture_id"]!))
                throw new BrowserUseException("invalid_arguments", "capture_id must be copied from browser_observe.");
            if (name == Prefix + "fill")
            {
                if (arguments["fields"] is not JArray fields || fields.Count is < 2 or > 4
                    || fields.Any(f => f is not JObject item || item.Count != 2
                        || item["node_id"]?.Type != JTokenType.String || !NodeId.IsMatch(item["node_id"]!.ToString())
                        || item["text"]?.Type != JTokenType.String || item["text"]!.ToString().Length > 8000)
                    || fields.Select(f => (string?)f["node_id"]).Distinct().Count() != fields.Count)
                    throw new BrowserUseException("invalid_arguments", "Use 2-4 distinct node_id and text pairs from one capture.");
                return ("fill", arguments);
            }
            if (name == Prefix + "request_files")
            {
                arguments["paths"] = new JArray(BrowserUseFiles.Paths(arguments["paths"]));
                return ("request_files", arguments);
            }
            if (name == Prefix + "set_files")
            {
                if (arguments["file_ids"] is not JArray ids || ids.Count is < 1 or > 12
                    || ids.Any(id => id.Type != JTokenType.String || !IsReferenceId(id.Value<string>()))
                    || ids.Values<string>().Distinct().Count() != ids.Count
                    || (arguments["mode"] is JToken delivery && (delivery.Type != JTokenType.String || (string?)delivery is not ("input" or "paste" or "drop"))))
                    throw new BrowserUseException("invalid_arguments", "Use approved file IDs and input, paste or drop mode.");
            }
            if (arguments["node_id"]?.Type != JTokenType.String || !NodeId.IsMatch((string)arguments["node_id"]!))
                throw new BrowserUseException("invalid_arguments", "node_id must be from browser_observe.");
            if (name == Prefix + "click" && arguments["expect"] is JToken expectation)
            {
                if (expectation is not JObject expected || expected.Properties().Any(property => ExpectedOutcome[property.Name] == null))
                    throw new BrowserUseException("invalid_arguments", "Check the supported fields inside expect.");
                ValidateExpectedOutcome(expected);
            }
            if (name == Prefix + "type")
            {
                if (arguments["text"]?.Type != JTokenType.String || ((string)arguments["text"]!).Length > 8_000)
                    throw new BrowserUseException("invalid_arguments", "text must be a string with at most 8000 characters.");
                if (arguments["mode"] is JToken mode && (mode.Type != JTokenType.String || (string?)mode is not ("replace" or "insert" or "append")))
                    throw new BrowserUseException("invalid_arguments", "Use replace, insert or append for the input mode.");
                if (arguments["format"] is JToken format && (format.Type != JTokenType.String || (string?)format != "markdown"
                    || arguments["input_method"] != null || (string?)arguments["mode"] == "insert"))
                    throw new BrowserUseException("invalid_arguments", "Markdown paste supports blank replace or append only.");
                if (arguments["input_method"] is JToken input && (input.Type != JTokenType.String || (string?)input != "native"))
                    throw new BrowserUseException("invalid_arguments", "Use native for the input method, or omit it.");
            }
            return (name.Substring(Prefix.Length), arguments);
        }

        private static void ValidateExpectedOutcome(JObject arguments)
        {
            var text = arguments["expected_text"];
            var url = arguments["expected_url"];
            if ((text == null) == (url == null)
                || (text != null && (text.Type != JTokenType.String || (string?)text is not string value
                    || string.IsNullOrWhiteSpace(value) || value.Length > 300))
                || (url != null && (url.Type != JTokenType.String || !TryPageUrl((string?)url, out _))))
                throw new BrowserUseException("invalid_arguments", "Supply either 1 to 300 characters of visible text or an exact HTTP(S) URL.");
            if (arguments["expected_request"] is JToken request && !ValidRequestExpectation(request))
                throw new BrowserUseException("invalid_arguments", "Supply a supported HTTP method and a same-origin request path without query or fragment.");
            if (arguments["require_readback"] is JToken readback && readback.Type != JTokenType.Boolean)
                throw new BrowserUseException("invalid_arguments", "require_readback must be a boolean.");
        }

        private static bool ValidRequestExpectation(JToken value)
        {
            if (value is not JObject request || request.Count != 2
                || request["method"]?.Type != JTokenType.String || (string?)request["method"] is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")
                || request["path"]?.Type != JTokenType.String || (string?)request["path"] is not string path)
                return false;
            return path.Length is > 0 and <= 512 && path[0] == '/' && !path.StartsWith("//", StringComparison.Ordinal)
                && !path.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '?' or '#' or '\\');
        }

        internal static JObject HandoffResult(JObject handoff)
        {
            var result = Result(handoff, handoff["code"] != null);
            if (handoff.Value<string>("user_message") is string message)
                ((JArray)result["content"]!).Add(new JObject
                {
                    ["type"] = "text", ["text"] = message,
                    ["annotations"] = new JObject { ["audience"] = new JArray("user", "assistant"), ["priority"] = 1 },
                });
            return result;
        }

        internal static JObject Result(JObject value, bool failed = false, bool serializeObservation = false)
        {
            if (value["action_id"] != null)
            {
                value["automatic_replay_allowed"] = false;
                value["observation_available"] = value["observation"] != null;
            }
            var text = failed ? (string?)value["code"] + ": " + (string?)value["message"] : value.ToString(Formatting.None);
            if (failed && (string?)value["verification_error"] is "action_unconfirmed" or "page_timeout" or "page_disconnected")
                text += " verification_error=" + (string?)value["verification_error"];
            if (failed && value.Value<string>("action_id") is string receipt)
                text += " Action ID: " + receipt;
            if (failed && value.Value<bool>("requires_observation"))
                text += " Observe the original page again before the next action. Do not replay the previous action.";
            return new JObject
            {
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
                // Only reuse JSON generated here. Never insert page text or failure messages as raw JSON.
                ["structuredContent"] = serializeObservation && !failed ? (JToken)new JRaw(text) : value,
                ["isError"] = failed,
            };
        }
    }
}
