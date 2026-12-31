import AppKit
import Combine
import Foundation
import Security

enum MCPServerPhase: Equatable {
    case stopped
    case starting
    case running
    case failed(String)
}

@MainActor
final class YTrayMCPController: ObservableObject {
    static let host = "127.0.0.1"
    static let defaultPort = 51_373
    static let enabledKey = "ytray.mcp.enabled.v1"
    static let portKey = "ytray.mcp.port.v1"

    @Published private(set) var isEnabled: Bool
    @Published var draftPort: String
    @Published private(set) var configuredPort: Int
    @Published private(set) var phase: MCPServerPhase = .stopped
    @Published private(set) var validationMessage: String?

    private let store: InstanceStore
    private let defaults: UserDefaults
    private let token: String
    private lazy var router = YTrayMCPRouter(store: store)
    var browserUse: BrowserUse { router.browserUse }
    private var server: MCPHTTPServer?
    private var serverGeneration = UUID()

    init(store: InstanceStore, defaults: UserDefaults = .standard) {
        self.store = store
        self.defaults = defaults
        let savedPort = defaults.integer(forKey: Self.portKey)
        let initialPort = (1_024...65_535).contains(savedPort) ? savedPort : Self.defaultPort
        configuredPort = initialPort
        draftPort = String(initialPort)
        isEnabled = defaults.object(forKey: Self.enabledKey) as? Bool ?? true
        token = Self.loadOrCreateToken(applicationDirectory: store.applicationDirectory)
    }

    var endpoint: String { "http://\(Self.host):\(configuredPort)/mcp" }

    var statusText: String {
        switch phase {
        case .stopped: return isEnabled ? "未启动" : "已关闭"
        case .starting: return "启动中"
        case .running: return "运行中 · \(configuredPort)"
        case .failed(let message): return message
        }
    }

    var statusColor: NSColor {
        switch phase {
        case .running: return .systemGreen
        case .failed: return .systemRed
        case .starting: return .systemOrange
        case .stopped: return .secondaryLabelColor
        }
    }

    func startIfEnabled() {
        reconcileServices()
    }

    func setEnabled(_ enabled: Bool) {
        isEnabled = enabled
        if !enabled {
            browserUse.close()
            router.fileApproval.close()
        }
        defaults.set(enabled, forKey: Self.enabledKey)
        reconcileServices()
    }

    func reconcileServices() {
        if isEnabled || store.systemControl.isActive {
            if phase != .running { start() }
        } else {
            stop()
        }
    }

    @discardableResult
    func applyPort() -> Bool {
        let value = draftPort.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let port = Int(value), (1_024...65_535).contains(port) else {
            validationMessage = "端口需为 1024–65535"
            return false
        }
        validationMessage = nil
        draftPort = String(port)
        guard port != configuredPort else {
            if isEnabled && phase != .running { start() }
            return true
        }
        configuredPort = port
        defaults.set(port, forKey: Self.portKey)
        if isEnabled || store.systemControl.isActive { start() }
        return true
    }

    func stop() {
        router.fileApproval.close()
        browserUse.close()
        serverGeneration = UUID()
        server?.stop()
        server = nil
        phase = .stopped
    }

    var toolDefinitions: [[String: Any]] { router.toolDefinitions }

    var browserService: MCPClientConfig.Service {
        .init(.browser, url: endpoint, token: token)
    }

    func runningServices(computer: SystemControlController) -> [MCPClientConfig.Service] {
        var result: [MCPClientConfig.Service] = []
        if store.isMCPAvailable { result.append(.init(.identity, url: MCPServer.endpoint)) }
        if phase == .running {
            if isEnabled { result.append(browserService) }
            if let service = computer.mcpService(port: configuredPort) { result.append(service) }
        }
        return result
    }

    var configurationJSON: String {
        get throws { try MCPClientConfig.render([browserService], client: .cursor, preview: false) }
    }

    private func start() {
        router.fileApproval.close()
        let generation = UUID()
        serverGeneration = generation
        server?.stop()
        server = nil
        phase = .starting
        let candidate = MCPHTTPServer(port: configuredPort) { [weak self] request in
            guard let self else { return .text(503, "YTray is stopping") }
            return await self.handle(request, generation: generation)
        }
        do {
            try candidate.start()
            server = candidate
            phase = .running
        } catch {
            phase = .failed(error.localizedDescription)
        }
    }

    private func handle(_ request: MCPHTTPRequest, generation: UUID) async -> MCPHTTPResponse {
        // Accepted sockets can finish reading after the listener has stopped.
        // Check on the same actor as stop/start before admitting any tool work.
        guard generation == serverGeneration, phase == .running else { return .text(503, "YTray MCP has stopped or restarted") }
        let cleanPath = request.path.split(separator: "?", maxSplits: 1).first.map(String.init) ?? request.path
        if cleanPath == "/system/mcp" {
            return await store.systemControl.handleHTTP(request, port: configuredPort)
        }
        guard cleanPath == "/mcp" else { return .text(404, "Not Found") }
        guard isEnabled else { return .text(503, "YTray browser MCP is disabled") }
        guard validHost(request.headers["host"]) else { return .text(403, "Invalid Host") }
        guard validOrigin(request.headers["origin"]) else { return .text(403, "Invalid Origin") }
        guard validAuthorization(request.headers["authorization"]) else {
            return MCPHTTPResponse(
                status: 401,
                headers: ["WWW-Authenticate": "Bearer realm=\"YTray MCP\""]
            )
        }
        if let session = request.headers["mcp-session-id"] {
            guard router.fileApproval.touch(session) else { return MCPHTTPResponse(status: 404) }
            if request.method == "DELETE" {
                router.fileApproval.close(session)
                return MCPHTTPResponse(status: 200)
            }
        }
        guard request.method == "POST" else {
            return MCPHTTPResponse(status: 405, headers: ["Allow": "POST, DELETE"])
        }
        let contentType = request.headers["content-type"]?.split(separator: ";").first?.trimmingCharacters(in: .whitespaces).lowercased()
        guard contentType == "application/json" else {
            return .text(415, "Content-Type must be application/json")
        }
        if let version = request.headers["mcp-protocol-version"],
           !YTrayMCPRouter.supportedProtocolVersions.contains(version) {
            return .text(400, "Unsupported MCP-Protocol-Version")
        }
        return await router.handle(body: request.body, headers: request.headers, events: request.events)
    }

    private func validHost(_ value: String?) -> Bool {
        guard let value else { return false }
        return value.caseInsensitiveCompare("\(Self.host):\(configuredPort)") == .orderedSame
            || value.caseInsensitiveCompare("localhost:\(configuredPort)") == .orderedSame
    }

    private func validOrigin(_ value: String?) -> Bool {
        guard let value else { return true }
        guard let origin = URL(string: value), ["http", "https"].contains(origin.scheme?.lowercased() ?? "") else {
            return false
        }
        return origin.host == Self.host || origin.host?.lowercased() == "localhost"
    }

    private func validAuthorization(_ value: String?) -> Bool {
        guard let value, value.hasPrefix("Bearer ") else { return false }
        let candidate = Data(value.dropFirst("Bearer ".count).utf8)
        let expected = Data(token.utf8)
        guard candidate.count == expected.count else { return false }
        return zip(candidate, expected).reduce(UInt8(0)) { $0 | ($1.0 ^ $1.1) } == 0
    }

    private static func loadOrCreateToken(applicationDirectory: URL) -> String {
        let directory = applicationDirectory.appendingPathComponent("MCP", isDirectory: true)
        let url = directory.appendingPathComponent("token")
        if let value = try? String(contentsOf: url, encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines), value.count >= 32 {
            return value
        }
        var bytes = [UInt8](repeating: 0, count: 32)
        if SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) != errSecSuccess {
            bytes = (0..<32).map { _ in UInt8.random(in: 0...255) }
        }
        let token = Data(bytes).base64EncodedString()
        try? FileManager.default.createDirectory(
            at: directory,
            withIntermediateDirectories: true,
            attributes: [.posixPermissions: 0o700]
        )
        try? FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
        try? Data((token + "\n").utf8).write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        return token
    }
}

@MainActor
final class YTrayMCPRouter {
    let browserUse = BrowserUse()
    let fileApproval = MCPFileApproval()
    static let supportedProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"]

    private let store: InstanceStore

    init(store: InstanceStore) {
        self.store = store
    }

    func handle(body: Data, headers: [String: String] = [:], events: MCPEventStream? = nil) async -> MCPHTTPResponse {
        let session = headers["mcp-session-id"]
        let object: [String: Any]
        do {
            guard let value = try JSONSerialization.jsonObject(with: body) as? [String: Any] else {
                return jsonRPCError(id: nil, code: -32600, message: "Invalid Request")
            }
            object = value
        } catch {
            return jsonRPCError(id: nil, code: -32700, message: "Parse error")
        }
        guard object["jsonrpc"] as? String == "2.0" else {
            return jsonRPCError(id: object["id"], code: -32600, message: "Invalid Request")
        }
        guard let method = object["method"] as? String else {
            if object["method"] == nil, object["result"] != nil || object["error"] != nil {
                return MCPHTTPResponse(status: fileApproval.receive(session: session, response: object) ? 202 : 400)
            }
            return jsonRPCError(id: object["id"], code: -32600, message: "Invalid Request")
        }
        let id = object["id"]
        if id == nil {
            if method == "notifications/cancelled", let params = object["params"] as? [String: Any],
               let request = params["requestId"] as? AnyHashable {
                fileApproval.client(session)?.cancelWait(request)
            }
            return MCPHTTPResponse(status: 202)
        }
        let params = object["params"] as? [String: Any] ?? [:]
        switch method {
        case "initialize":
            let requested = params["protocolVersion"] as? String
            let version = requested.flatMap { Self.supportedProtocolVersions.contains($0) ? $0 : nil }
                ?? Self.supportedProtocolVersions[0]
            let response = jsonRPCResult(id: id, result: [
                "protocolVersion": version,
                "capabilities": ["tools": ["listChanged": false]],
                "serverInfo": [
                    "name": "YTray", "title": "YTray 浏览器",
                    "version": Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev",
                ],
                "instructions": "For an existing browser start with browser_list_pages {}. For new drafts open a fresh editor with new_draft=true. Check detail=editor before typing. After changes, use the returned observation.editors and draft_state when present. Read again for pending uploads, incomplete evidence or changes. Only start with a blank body and title. Use browser_type separately, format=markdown for rich bodies, plain Markdown for source. Stop writes on conflicts. For visible new tabs set background=false and verify observation.visibility. New tabs group by MCP session. Omit group fields unless the user requests a specific group. Specify task_id only to separate concurrent tasks. Reuse the returned instance and page. Actions include a fresh observation by default. Use its capture_id, nodes and text to continue or verify without redundant reads. If truncated, read only what is missing. Re-observe after navigation, errors or user handoff. Never repeat an uncertain write. Page changes do not prove persistence. Verify saves by reading back the stored record. For local files observe the target, request one authorized batch via browser_request_files, wait for its in-chat approval, then use browser_set_files in the same session. Do not approve, ask separately, or retry a denial. Never switch profiles or activate windows without permission.",
            ])
            let capabilities = params["capabilities"] as? [String: Any] ?? [:]
            guard let sessionID = fileApproval.open(version: version, capabilities: capabilities) else { return response }
            if let info = params["clientInfo"] as? [String: Any], let name = info["name"] as? String {
                let label = String(name.filter { !$0.isNewline }.prefix(40)).trimmingCharacters(in: .whitespaces)
                if !label.isEmpty { fileApproval.client(sessionID)?.displayName = label }
            }
            var responseHeaders = response.headers
            responseHeaders["Mcp-Session-Id"] = sessionID
            return MCPHTTPResponse(status: response.status, headers: responseHeaders, body: response.body)
        case "ping":
            return jsonRPCResult(id: id, result: [:])
        case "tools/list":
            return jsonRPCResult(id: id, result: ["tools": toolDefinitions])
        case "tools/call":
            return await callTool(id: id, params: params, client: fileApproval.client(session) ?? BrowserUse.Client(persistent: false)) { origin, paths in
                try await self.store.systemControl.confirmFileAccess {
                    try await self.fileApproval.ask(session: session, accept: headers["accept"], events: events, origin: origin, paths: paths)
                }
            }
        default:
            return jsonRPCError(id: id, code: -32601, message: "Method not found")
        }
    }

    var toolDefinitions: [[String: Any]] {
        let string = ["type": "string"]
        let page = ["page_id": string]
        let node = ["page_id": string, "capture_id": string, "node_id": string]
        let nodeFields = ["page_id", "capture_id", "node_id"]
        func actionSchema(properties: [String: [String: Any]], required: [String]) -> [String: Any] {
            var fields = properties
            fields["observe_after"] = ["type": "boolean", "default": true,
                "description": "Return a fresh observation with the next capture_id, nodes and text. Check it before observing again."]
            fields["wait_for"] = ["type": "string", "minLength": 1, "maxLength": 160,
                "description": "Wait for visible text or an enabled control label. Implies observe_after."]
            return objectSchema(properties: fields, required: required)
        }
        return [
            tool(name: "browser_list_environments", description: "List saved templates for browser_open.", schema: objectSchema()),
            tool(name: "browser_open", description: "Open HTTP(S) in a connected instance. Pass environment_id to launch a new identity from a saved template. For a visible new tab pass background=false and check observation.visibility. The default leaves the current tab selected.",
                 schema: actionSchema(properties: instanceIDProperty.merging(["url": string, "environment_id": string, "background": ["type": "boolean", "default": true,
                    "description": "false selects the new tab in its window. Use browser_focus only if the user requests foreground activation."],
                    "new_draft": ["type": "boolean", "description": "Protect all subsequent browser actions in this MCP session for new drafts. Requires a persistent session. End the session to reset."],
                    "switch_action_id": ["type": "string", "description": "Use only the switch_target returned by browser_click to attach the exact new editor tab once. Requires instance_id and the exact URL in switch_target."],
                    "task_id": ["type": "string", "minLength": 1, "maxLength": 96, "description": "Optional separate tab group within this session."],
                    "group_name": ["type": "string", "minLength": 1, "maxLength": 80, "description": "Create a task tab group."],
                    "group_id": ["type": "string", "description": "Reuse this tab group with its instance_id."]]) { a, _ in a },
                                      required: ["url"]), readOnly: false),
            tool(name: "browser_list_pages", description: "List shared tabs only. First call with {}. Restored background tabs may be absent. Never guess an ID. With group_id, resume a live group and see the latest retained action per page. Observe again before continuing. Never replay an uncertain write.", schema: objectSchema(properties: instanceIDProperty.merging(["group_id": string]) { a, _ in a })),
            tool(name: "browser_list_instances", description: "List running YTray instances, pid for matching native windows and extension readiness.", schema: objectSchema()),
            tool(name: "browser_observe", description: "Read the main document by default. A positive frame_id selects one listed same-origin child frame. Only the latest capture on this page is valid. Re-observe after switching frames.",
                 schema: objectSchema(properties: ["page_id": string, "frame_id": ["type": "integer", "minimum": 0, "description": "Omit or use 0 for the main document. A positive ID selects a child frame from the previous observation."],
                    "detail": ["type": "string", "enum": ["full", "summary", "interactive", "editor", "changes", "delta"],
                               "description": "Default full. summary: text. interactive: controls. editor: title, body, images, formatting and empty/truncated flags. Report missing_formatting differences without repeating the paste. Activate click_only controls to reveal the real input. Check editable_body frames. If selection_active=true, changed_since_input=true or value_matches_view=false, check the original text and selection before doing anything else. With since_capture use changes for changed sections or delta for sparse node_patch. Resize prior nodes to length, then apply replace by zero-based index. Reset means use the new full view."],
                    "query": ["type": "string", "minLength": 1, "maxLength": 160,
                              "description": "Find matching controls and a short visible text excerpt now. Returns at most 24 controls, enabled first, plus matched_controls. Omit wait_for."],
                    "since_capture": ["type": "string", "description": "Latest capture_id for this page and frame in this session. A missing baseline returns a full view."],
                    "wait_for": ["type": "string", "minLength": 1, "maxLength": 160,
                                 "description": "Wait up to 3 seconds for visible text or an enabled control label. Returns wait_status ready or timeout and a fresh capture."]], required: ["page_id"])),
            tool(name: "browser_probe_toolbar", description: "Hover over unnamed editor toolbar buttons to find a visible tooltip such as 图片. No clicks. Use only when a normal query cannot find a named tool.",
                 schema: objectSchema(properties: ["page_id": string, "query": string], required: ["page_id", "query"]), readOnly: false),
            tool(name: "browser_click", description: "Click once. For an editor switch or draft, check the site and any draft ID. If switch_target is present, pass it unchanged to browser_open once. Opening just the URL duplicates the tab. Check the new page for editor_mode or saved content. For other links check observation.page_id. Never replay an uncertain click.",
                 schema: actionSchema(properties: node.merging(["draft_only": ["type": "boolean", "description": "Draft editing only. Block publishing, deletion and resets. Native submit buttons must explicitly say Save draft. Stop if the action is unclear."]]) { current, _ in current }, required: nodeFields), readOnly: false),
            tool(name: "browser_fill", description: "Fill 2-4 fields from one capture. Supports text, multiline contenteditable and select by unique label. For multiple=true replace all choices with one label per line. No clicks. On partial, check checked_nodes, unconfirmed_nodes and optional stopped_at. Re-observe missing values. Never replay the batch.",
                 schema: actionSchema(properties: [
                    "page_id": string, "capture_id": string,
                    "fields": ["type": "array", "minItems": 2, "maxItems": 4,
                               "items": objectSchema(properties: ["node_id": string, "text": ["type": "string", "maxLength": 8000]],
                                                     required: ["node_id", "text"])],
                 ], required: ["page_id", "capture_id", "fields"]), readOnly: false),
            tool(name: "browser_type", description: "Outside new drafts prefer browser_fill for multiple fields. Replace or insert text. Append subsequent chunks at the end of long text. For select use a unique enabled option label. For multiple=true replace all choices with one label per line. For rich drafts use format=markdown. Preserve source line endings at chunk boundaries. Without a trailing newline, the caret may stay inside the last paragraph. Standalone whitespace appends are blocked in protected drafts. For a range slider pass an exact numeric text and check range_value.",
                 schema: actionSchema(properties: [
                    "page_id": string, "capture_id": string, "node_id": string, "text": ["type": "string", "maxLength": 8000],
                    "format": ["type": "string", "enum": ["markdown"], "description": "Render Markdown in a rich text body. Use mode=replace on a blank body, then mode=append for further text. Omit input_method. Markdown does not support mode=insert. Omit images and any separate title. Check the editor readback."],
                    "empty_only": ["type": "boolean"],
                    "mode": ["type": "string", "enum": ["replace", "insert", "append"]], "input_method": ["type": "string", "enum": ["native"]],
                 ], required: nodeFields + ["text"]), readOnly: false),
            tool(name: "browser_request_files", description: "For new drafts require detail=editor with draft_state blank_body or body_present first. Each batch requires MCP form confirmation. Do not ask separately or retry a denied request. Request a batch of up to 12 nonempty files, 8 MiB total. Use absolute paths on the YTray computer. Returns file IDs for this page for up to 10 minutes, until navigation or a new batch. Grants access only. Do not open an upload dialog to request access. On confirmed expiry, recheck the page and request only outstanding files. Do not replay completed or uncertain deliveries.",
                 schema: objectSchema(properties: ["page_id": string, "capture_id": string,
                     "paths": ["type": "array", "items": string, "minItems": 1, "maxItems": 12]],
                     required: ["page_id", "capture_id", "paths"]), readOnly: false),
            tool(name: "browser_set_files", description: "Deliver previously approved files. Use mode=paste for a rich editor body, input only for an observed file input or its associated control, drop for a drop target. A site may upload immediately. input_state describes the control after dispatch (retained, cleared, detached or changed), not upload success. Verify the site before continuing. Never resend based on selected=false. On editor_changed or editor_selection, inspect once and stop edits. Never append placeholder characters, renew or resend to bypass the guard.",
                 schema: actionSchema(properties: [
                     "page_id": string, "capture_id": string, "node_id": string,
                     "file_ids": ["type": "array", "items": string, "minItems": 1, "maxItems": 12],
                     "mode": ["type": "string", "enum": ["input", "paste", "drop"], "default": "input"],
                 ], required: nodeFields + ["file_ids"]), readOnly: false),
            tool(name: "browser_scroll", description: "Scroll the observed page vertically in pixels.",
                 schema: actionSchema(properties: ["page_id": string, "delta_y": ["type": "integer", "minimum": -5000, "maximum": 5000]],
                                      required: ["page_id", "delta_y"]), readOnly: false),
            tool(name: "browser_verify_action", description: "Use expected_text or expected_url. For readback_action_id use the click or open action that opened the result page, with expected_text.",
                 schema: objectSchema(properties: ["action_id": string, "expected_text": ["type": "string", "maxLength": 300],
                    "expected_url": string, "require_readback": ["type": "boolean"], "readback_action_id": string], required: ["action_id"])),
            tool(name: "browser_request_handoff", description: "Pause this page for the user to take over through a client with YTray handoff controls.",
                 schema: objectSchema(properties: ["page_id": string, "reason": ["type": "string", "enum": ["verification", "sign_in", "manual"]]],
                                      required: ["page_id", "reason"]), readOnly: false),
            tool(name: "browser_wait_handoff", description: "Wait up to 20 seconds for the original page to resume.",
                 schema: objectSchema(properties: ["handoff_id": string], required: ["handoff_id"])),
            tool(name: "browser_focus", description: "Focus a shared page only when explicitly requested.",
                 schema: objectSchema(properties: page, required: ["page_id"]), readOnly: false),
            tool(
                name: "list_instances",
                description: "List browser instances currently opened by the user in YTray. Sensitive launch settings and profile paths are omitted.",
                schema: objectSchema()
            ),
            tool(
                name: "get_cdp_info",
                description: "Get the localhost CDP endpoint, browser version metadata, and open targets for a running YTray instance.",
                schema: objectSchema(properties: instanceIDProperty)
            ),
            tool(
                name: "get_page_content",
                description: "Read the title, URL, visible text, and optionally HTML of the active page in a running YTray browser.",
                schema: objectSchema(properties: instanceIDProperty.merging([
                    "max_chars": ["type": "integer", "minimum": 1_000, "maximum": 200_000, "default": 50_000],
                    "include_html": ["type": "boolean", "default": false],
                ]) { _, new in new })
            ),
            tool(
                name: "evaluate_javascript",
                description: "Execute JavaScript in the active page of a running YTray browser and return the CDP Runtime.evaluate result.",
                schema: objectSchema(
                    properties: instanceIDProperty.merging([
                        "expression": ["type": "string", "description": "JavaScript expression, up to 100000 characters"],
                    ]) { _, new in new },
                    required: ["expression"]
                ),
                readOnly: false
            ),
        ].map(MCPToolTitles.localized)
    }

    private var instanceIDProperty: [String: [String: Any]] {
        ["instance_id": [
            "type": "string",
            "format": "uuid",
            "description": "Copy the full instance UUID from browser_list_instances. A display number or badge is not an ID. Omit for the first browser_list_pages call.",
        ]]
    }

    private func tool(
        name: String,
        description: String,
        schema: [String: Any],
        readOnly: Bool = true
    ) -> [String: Any] {
        [
            "name": name,
            "description": description,
            "inputSchema": schema,
            "annotations": [
                "readOnlyHint": readOnly,
                "destructiveHint": !readOnly,
                "idempotentHint": readOnly,
                "openWorldHint": !readOnly,
            ],
        ]
    }

    private func objectSchema(
        properties: [String: [String: Any]] = [:],
        required: [String] = []
    ) -> [String: Any] {
        var result: [String: Any] = [
            "type": "object",
            "properties": properties,
            "additionalProperties": false,
        ]
        if !required.isEmpty { result["required"] = required }
        return result
    }

    private func callTool(id: Any?, params: [String: Any], client: BrowserUse.Client, confirmFiles: BrowserUse.FileConfirmation) async -> MCPHTTPResponse {
        guard let name = params["name"] as? String else {
            return jsonRPCError(id: id, code: -32602, message: "Missing tool name")
        }
        let arguments = params["arguments"] as? [String: Any] ?? [:]
        var identity = (arguments["instance_id"] as? String).flatMap(UUID.init(uuidString:))
        var succeeded = false
        defer {
            store.recordBrowserActivity(instanceID: identity, clientID: client.activityID, clientName: client.displayName,
                                        action: MCPToolTitles.title(name), succeeded: succeeded)
        }
        do {
            guard params["arguments"] == nil || params["arguments"] is [String: Any] else {
                throw MCPToolError.invalidArguments("arguments 必须为对象")
            }
            if let pageID = arguments["page_id"] as? String {
                identity = browserUse.instanceID(forPage: pageID)
            }
            guard let definition = toolDefinitions.first(where: { $0["name"] as? String == name }),
                  let schema = definition["inputSchema"] as? [String: Any] else {
                return jsonRPCError(id: id, code: -32602, message: "Unknown tool: \(name)")
            }
            // Validate before choosing a browser: an invalid instance_id must not
            // silently become "use the only running instance" for script execution.
            try NativeAXWorker.validate(arguments, schema: schema)
            let output: [String: Any]
            switch name {
            case "list_instances":
                output = ["instances": store.runningInstances.map(instanceSummary)]
            case "browser_list_environments":
                output = ["environments": store.environmentSummaries]
            case "browser_open" where arguments["environment_id"] != nil:
                let resolved = try await browserUse.prepareEnvironment(arguments, store: store)
                identity = (resolved["instance_id"] as? String).flatMap(UUID.init(uuidString:))
                output = try await browserUse.call(name, arguments: resolved, client: client,
                                                   request: id as? AnyHashable, confirmFiles: confirmFiles)
            case "browser_list_instances":
                output = ["instances": store.runningInstances.map { instance in
                    ["instance_id": instance.id.uuidString, "name": instance.name,
                     "pid": Int(instance.processID), "extension_ready": browserUse.connected(instance.id)] as [String: Any]
                }]
            case let method where method.hasPrefix("browser_"):
                output = try await browserUse.call(method, arguments: arguments, client: client, request: id as? AnyHashable, confirmFiles: confirmFiles)
            case "get_cdp_info":
                let instance = try selectedInstance(arguments)
                identity = instance.id
                let version = try await BrowserDevTools.versionInfo(debugPort: instance.debugPort)
                let targets = try await BrowserDevTools.targets(debugPort: instance.debugPort).map { target in
                    [
                        "id": target.id ?? NSNull(),
                        "type": target.type,
                        "title": target.title ?? "",
                        "url": target.url ?? "",
                        "websocket_debugger_url": target.webSocketDebuggerUrl ?? NSNull(),
                    ] as [String: Any]
                }
                output = [
                    "instance": instanceSummary(instance),
                    "cdp": [
                        "host": YTrayMCPController.host,
                        "port": instance.debugPort,
                        "http_endpoint": "http://127.0.0.1:\(instance.debugPort)",
                        "version": version,
                        "targets": targets,
                    ],
                ]
            case "get_page_content":
                let instance = try selectedInstance(arguments)
                identity = instance.id
                let maximum = arguments["max_chars"] as? Int ?? 50_000
                guard (1_000...200_000).contains(maximum) else {
                    throw MCPToolError.invalidArguments("max_chars 需为 1000–200000")
                }
                let content = try await BrowserDevTools.pageContent(
                    debugPort: instance.debugPort,
                    maximumCharacters: maximum,
                    includeHTML: arguments["include_html"] as? Bool ?? false
                )
                output = ["instance_id": instance.id.uuidString, "page": content]
            case "evaluate_javascript":
                let instance = try selectedInstance(arguments)
                identity = instance.id
                guard let expression = arguments["expression"] as? String,
                      !expression.isEmpty, expression.count <= 100_000 else {
                    throw MCPToolError.invalidArguments("expression 不能为空且不能超过 100000 字符")
                }
                let result = try await BrowserDevTools.evaluateJavaScript(
                    debugPort: instance.debugPort,
                    expression: expression
                )
                output = ["instance_id": instance.id.uuidString, "evaluation": result]
            default:
                return jsonRPCError(id: id, code: -32602, message: "Unknown tool: \(name)")
            }
            if let pageID = output["page_id"] as? String {
                identity = browserUse.instanceID(forPage: pageID) ?? identity
            }
            let result = toolResult(output)
            succeeded = result["isError"] as? Bool != true
            return jsonRPCResult(id: id, result: result)
        } catch let failure as MCPFileApproval.Failure {
            return jsonRPCResult(id: id, result: toolResult(
                ["code": failure.rawValue, "error": failure.localizedDescription], isError: true
            ))
        } catch {
            return jsonRPCResult(id: id, result: toolResult(
                ["error": error.localizedDescription],
                isError: true
            ))
        }
    }

    private func selectedInstance(_ arguments: [String: Any]) throws -> BrowserInstance {
        let running = store.runningInstances
        if let value = arguments["instance_id"] as? String {
            guard let id = UUID(uuidString: value), let instance = running.first(where: { $0.id == id }) else {
                throw MCPToolError.invalidArguments("找不到该运行中实例，请先调用 list_instances")
            }
            return instance
        }
        guard running.count == 1, let instance = running.first else {
            if running.isEmpty { throw MCPToolError.unavailable("当前没有 YTray 浏览器实例在运行") }
            throw MCPToolError.invalidArguments("当前有多个运行中实例，请先调用 list_instances 并传入 instance_id")
        }
        return instance
    }

    private func instanceSummary(_ instance: BrowserInstance) -> [String: Any] {
        [
            "id": instance.id.uuidString,
            "name": instance.name,
            "status": instance.status.rawValue,
            "runtime": [
                "name": instance.runtimeName,
                "version": instance.runtimeVersion ?? "",
                "kind": instance.runtimeKind?.rawValue ?? "",
            ],
            "process_id": Int(instance.processID),
            "cdp_host": YTrayMCPController.host,
            "cdp_port": instance.debugPort,
            "page_title": instance.lastPageTitle ?? "",
            "page_url": instance.lastPageURL ?? "",
            "started_at": ISO8601DateFormatter().string(from: instance.startedAt),
        ]
    }

    private func toolResult(_ output: [String: Any], isError: Bool = false) -> [String: Any] {
        var output = output
        let unverified = output["action_id"] != nil && output["status"] as? String == "unverified"
        if unverified {
            output["code"] = "verification_unconfirmed"
            output["message"] = "操作结果未确认。请先重新观察并核对结果，不要重复操作。"
        }
        if output["action_id"] != nil {
            output["automatic_replay_allowed"] = false
            output["observation_available"] = output["observation"] != nil
        }
        let data: Data
        do {
            guard JSONSerialization.isValidJSONObject(output) else { throw MCPToolError.unavailable("MCP 工具结果无法编码") }
            data = try JSONSerialization.data(withJSONObject: output, options: [.sortedKeys])
        } catch {
            return ["content": [["type": "text", "text": error.localizedDescription]], "isError": true]
        }
        return [
            "content": [["type": "text", "text": String(decoding: data, as: UTF8.self)]],
            "structuredContent": output,
            "isError": isError || unverified || output["code"] as? String == "cancelled",
        ]
    }

    private func jsonRPCResult(id: Any?, result: [String: Any]) -> MCPHTTPResponse {
        jsonResponse(["jsonrpc": "2.0", "id": id ?? NSNull(), "result": result])
    }

    private func jsonRPCError(id: Any?, code: Int, message: String) -> MCPHTTPResponse {
        jsonResponse([
            "jsonrpc": "2.0",
            "id": id ?? NSNull(),
            "error": ["code": code, "message": message],
        ])
    }

    private func jsonResponse(_ object: [String: Any]) -> MCPHTTPResponse {
        do {
            let body = try JSONSerialization.data(withJSONObject: object, options: [.sortedKeys])
            return MCPHTTPResponse(
                status: 200,
                headers: ["Content-Type": "application/json"],
                body: body
            )
        } catch {
            return .text(500, "MCP response encoding failed")
        }
    }
}

enum MCPToolError: LocalizedError {
    case invalidArguments(String)
    case unavailable(String)

    var errorDescription: String? {
        switch self {
        case .invalidArguments(let message), .unavailable(let message): return message
        }
    }
}
