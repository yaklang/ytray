import Foundation
import Darwin

// Browser Use and the Yak engine share the extension's DOM implementation.
// Only the local controller owns task transitions. Never select a different
// page when the original document, instance or connection disappears.
@MainActor
final class BrowserUse {
    typealias Object = [String: Any]

    static func automaticGroup(_ url: String) -> (site: String, title: String) {
        let host = URL(string: url)?.host?.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".")) ?? ""
        let title = host.isEmpty ? "YTray" : "YTray · " + host
        return (host, title.count > 80 ? String(title.prefix(79)) + "…" : title)
    }

    final class Client {
        let activityID = UUID()
        var displayName = "客户端"
        private let persistent: Bool
        private(set) var newDraft = false

        init(persistent: Bool = true) { self.persistent = persistent }

        func protectDraft(_ method: String, _ params: inout Object, supported: Bool) throws {
            if method == "open" {
                if let flag = params.removeValue(forKey: "new_draft") {
                    guard let enable = flag as? Bool else { throw MCPToolError.invalidArguments("new_draft 必须为布尔值") }
                    if enable {
                        guard persistent else { throw MCPToolError.unavailable("请初始化并复用 MCP 会话") }
                        newDraft = true
                    }
                }
                return
            }
            guard newDraft else { return }
            if method == "fill" { throw MCPToolError.invalidArguments("新建草稿请用 detail=editor 观察后逐项输入") }
            guard ["click", "type", "set_files", "observe", "request_files"].contains(method) else { return }
            guard supported || method == "observe" else { throw MCPToolError.unavailable("请更新插件后再新建草稿") }
            if method == "click" { params["draft_only"] = true }
            if method == "type" || method == "set_files" || (method == "observe" && params["detail"] as? String == "editor") {
                params["draft_scope"] = editorScope
            }
        }

        fileprivate let editorScope = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        fileprivate var waits: [AnyHashable: () -> Void] = [:]
        func cancelWait(_ id: AnyHashable) { waits[id]?() }
        var groups: [(task: String, site: String, instance: UUID, group: UUID)] = []
        private var views: [(view: Object, scope: String, document: String?)] = []

        func project(_ view: Object, detail: String, since: String?, scope: String = "") -> Object {
            var output = view
            let document = output.removeValue(forKey: "document_scope") as? String
            guard view["capture_id"] != nil else { return output }
            let scope = ["summary", "interactive"].contains(detail) ? detail : scope
            if detail == "summary" {
                output.removeValue(forKey: "nodes")
                output.removeValue(forKey: "frames")
                if let text = view["text"] as? String, text.count > 1200 {
                    output["text"] = String(text.prefix(1200))
                    output["truncated"] = true
                }
            } else if detail == "interactive" { output.removeValue(forKey: "text") }
            let index = views.firstIndex { item in
                view["page_id"] as? String == item.view["page_id"] as? String &&
                    view["frame_id"] as? Int == item.view["frame_id"] as? Int
            }
            let prior = index.map { views.remove(at: $0) }
            views.insert((output, scope, document), at: 0)
            if views.count > 4 { views.removeLast() }
            guard detail == "changes" || detail == "delta" else { return output }
            guard let prior, prior.scope == scope, prior.document == document, detail != "delta" || document != nil,
                  let since, since == prior.view["capture_id"] as? String,
                  view["url"] as? String == prior.view["url"] as? String else {
                output["baseline_reset"] = true
                return output
            }
            let baseline = prior.view
            let unchanged = ["text", "frames", "nodes"].filter { key in
                guard let value = view[key] as? NSObject, let old = baseline[key] else { return false }
                return value.isEqual(old)
            }
            for key in unchanged { output.removeValue(forKey: key) }
            if detail == "delta", let nodes = output["nodes"] as? [Object], let old = baseline["nodes"] as? [Object],
               (view["truncated"] as? Bool ?? false) == (baseline["truncated"] as? Bool ?? false) {
                var replacements: Object = [:]
                for (i, node) in nodes.enumerated() where i >= old.count || !(node as NSDictionary).isEqual(old[i] as NSDictionary) {
                    replacements[String(i)] = node
                }
                let patch: Object = ["length": nodes.count, "replace": replacements]
                if let sparse = try? JSONSerialization.data(withJSONObject: patch),
                   let full = try? JSONSerialization.data(withJSONObject: nodes), sparse.count < full.count {
                    output.removeValue(forKey: "nodes")
                    output["node_patch"] = patch
                }
            }
            output["unchanged"] = unchanged
            output["since_capture"] = since
            return output
        }
    }

    private struct WaitCancelled: Error {}

    private final class Peer {
        weak var fileOwner: Client?
        var approvedFileIDs = Set<String>()
        let instance: UUID
        let id: String
        let socket: FileHandle
        let source: DispatchSourceRead?
        let channel: String?
        let channelTicket: String?
        let supportsEditorSwitch: Bool
        var pages: [String: Peer] = [:]
        var openingOrigin: String?
        var buffer = Data()
        var pending: (id: String, reply: CheckedContinuation<Object, Error>)?
        var title: String
        var url: String
        let openID: String?
        let openerActionID: String?
        let groupID: UUID?
        let groupName: String
        let extensionVersion: String
        let supportsFiles: Bool
        let supportsAppend: Bool
        let supportsNewDraft: Bool
        let supportsMarkdownPaste: Bool
        let supportsFill: Bool
        let supportsTargetedObservation: Bool
        var document = 0
        var capture: String?
        var draftFilesScope: String?
        var captureFrame = 0
        var touched = false
        var stopped = false
        var handoffGeneration = 0
        var handoff: String?
        var reason = "manual"

        init(instance: UUID, id: String, hello: Object, socket: FileHandle, channel: String? = nil) {
            self.channel = channel
            // NativeControlServer has verified this instance and ticket.
            self.supportsEditorSwitch = hello["editor_switch"] as? Bool == true
            self.channelTicket = hello["type"] as? String == "instance" && hello["page_channels"] as? Bool == true
                ? hello["managed_ticket"] as? String : nil
            self.instance = instance
            self.id = id
            self.socket = socket
            self.openID = hello["open_id"] as? String
            self.openerActionID = hello["opener_action_id"] as? String
            self.groupID = UUID(uuidString: hello["group_id"] as? String ?? "")
            self.groupName = String((hello["group_name"] as? String ?? "").prefix(80))
            self.extensionVersion = String((hello["extension_version"] as? String ?? "").prefix(32))
            self.supportsFiles = hello["file_transfer"] as? Bool == true
            self.supportsTargetedObservation = hello["targeted_observation"] as? Bool == true
            self.supportsFill = hello["form_fill"] as? Bool == true
            self.supportsNewDraft = hello["new_draft"] as? Bool == true && hello["action_evidence"] as? Bool == true
            self.supportsMarkdownPaste = hello["markdown_paste"] as? Bool == true
            self.supportsAppend = hello["append_input"] as? Bool == true
            self.title = String((hello["title"] as? String ?? "").prefix(160))
            self.url = hello["url"] as? String ?? ""
            source = channel == nil ? DispatchSource.makeReadSource(fileDescriptor: socket.fileDescriptor, queue: .main) : nil
            source?.setCancelHandler { try? socket.close() }
        }

        func write(_ message: Object) throws {
            var frame = message
            if let channel { frame["channel"] = channel }
            try BrowserEngineNativeHost.writeFrame(frame, to: socket)
        }

        var origin: String? { Self.origin(of: url) }

        static func origin(of address: String) -> String? {
            guard address.utf8.count <= 8192, let url = URL(string: address), let scheme = url.scheme?.lowercased(),
                  url.user == nil, url.password == nil, ["https", "http"].contains(scheme),
                  let host = url.host?.lowercased(), !host.isEmpty else { return nil }
            return "\(scheme)://\(host):\(url.port ?? (scheme == "https" ? 443 : 80))"
        }

        var state: String {
            if stopped { return "stopped" }
            guard handoff != nil else { return "running" }
            return pending == nil ? "waiting_for_user" : "pausing"
        }

        var summary: Object {
            var item: Object = ["instance_id": instance.uuidString, "page_id": id, "title": title, "state": state]
            item["query_supported"] = supportsTargetedObservation
            if !extensionVersion.isEmpty { item["extension_version"] = extensionVersion }
            if let groupID {
                item["group_id"] = groupID.uuidString.lowercased()
                item["group_name"] = groupName
            }
            if let handoff { item["handoff_id"] = handoff }
            return item
        }
    }

    private final class Receipt {
        let id: String
        let page: Peer
        let origin: String?
        let document: Int
        let method: String
        var opened: Bool { method == "open" }
        var state = "dispatched"
        let started: UInt64
        var readbackAfter: UInt64?
        var dispatchedAt: UInt64?
        var linkedPageID: String?

        init(id: String, page: Peer, method: String, started: UInt64 = DispatchTime.now().uptimeNanoseconds) {
            self.id = id
            self.page = page
            self.origin = page.origin
            self.document = page.document
            self.method = method
            self.started = started
        }
    }

    private var peers: [String: Peer] = [:]
    private struct Grant: Equatable {
        let instance: UUID
        let channel: String
        let url: String
        let group: String?
    }
    private var resumable: [Grant] = []
    private var receipts: [Receipt] = []
    private var finished: [Object] = []
    private var sequence = 0
    private var sharingFiles = false
    typealias FileConfirmation = @MainActor (String, [String]) async throws -> Bool

    private let prefix = "p" + UUID().uuidString.prefix(8).lowercased() + "-"

    private func reference() -> String {
        UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
    }

    func instanceID(forPage id: String) -> UUID? { peers[id]?.instance }

    func prepareEnvironment(_ arguments: Object, store: InstanceStore) async throws -> Object {
        guard let environment = arguments["environment_id"] as? String,
              arguments["instance_id"] == nil, arguments["group_id"] == nil, arguments["switch_action_id"] == nil,
              let address = arguments["url"] as? String, Peer.origin(of: address) != nil else {
            throw MCPToolError.invalidArguments("environment_id 仅适用于新身份，请提供 HTTP(S) 地址并移除现有身份或分组参数")
        }
        guard !store.isLaunching else { throw MCPToolError.unavailable("正在启动另一个身份") }
        try Task.checkCancellation()
        // The extension opens the requested URL once, after it attaches to this exact identity.
        let configuration = try store.automationConfiguration(environmentID: environment, runtimeID: nil,
                                                             useProxy: false, url: "about:blank")
        store.launch(mode: .quick, customSettings: configuration, launchUsesProxy: !configuration.proxyServer.isEmpty)
        guard let id = store.launchingInstanceID else {
            throw MCPToolError.unavailable(store.errorMessage ?? "无法启动模板身份")
        }
        for _ in 0..<150 {
            try Task.checkCancellation()
            guard store.runningInstances.contains(where: { $0.id == id }) else { break }
            if connected(id) && store.launchingInstanceID != id {
                var input = arguments
                input.removeValue(forKey: "environment_id")
                input["instance_id"] = id.uuidString
                return input
            }
            try await Task.sleep(for: .milliseconds(200))
        }
        throw MCPToolError.unavailable(store.errorMessage ?? "模板身份未连接浏览器控制插件，请检查身份状态")
    }

    func connected(_ id: UUID) -> Bool { peers[id.uuidString] != nil }

    var tasks: [Object] {
        peers.values.filter { $0.touched }.map(\.summary).sorted { ($0["page_id"] as? String ?? "") < ($1["page_id"] as? String ?? "") }
    }

    func accept(_ hello: Object, instance: UUID, socket: FileHandle) {
        guard hello["version"] as? Int == 1, peers.count < 64, let type = hello["type"] as? String,
              type == "instance" || (type == "share" && Peer.origin(of: hello["url"] as? String ?? "") != nil
                && hello["verification_handoff"] as? Bool == true
                && hello["action_evidence"] as? Bool == true) else { try? socket.close(); return }
        sequence += 1
        let id = type == "instance" ? instance.uuidString : prefix + String(sequence)
        if let old = peers[id] { disconnect(old) }
        let peer = Peer(instance: instance, id: id, hello: hello, socket: socket)
        peers[id] = peer
        peer.source?.setEventHandler { [weak self, weak peer] in
            guard let self, let peer else { return }
            do { try self.receive(peer) } catch { self.disconnect(peer) }
        }
        peer.source?.resume()
        do { try ready(peer, hello) } catch { disconnect(peer) }
    }

    private func ready(_ peer: Peer, _ hello: Object) throws {
        var reply: Object = [
            "type": "ready", "version": 1, "page_id": peer.id, "workflow": true, "action_evidence": true,
            "verification_handoff": true, "frame_capture": hello["frame_capture"] as? Bool == true,
        ]
        if peer.channelTicket != nil { reply["page_channels"] = true }
        try peer.write(reply)
    }

    func close() {
        // The physical owner tears down all its channels. Closing children
        // first would emit per-page notifications on a dying socket.
        for peer in Array(peers.values) where peer.channel == nil { disconnect(peer) }
        resumable.removeAll()
        receipts.removeAll()
        finished.removeAll()
    }

    private func disconnect(_ peer: Peer) {
        guard peers[peer.id] === peer else { return }
        peers[peer.id] = nil
        if let channel = peer.channel {
            if let owner = peers[peer.instance.uuidString], owner.pages[channel] === peer {
                owner.pages[channel] = nil
                try? peer.write(["type": "closed"])
            }
        } else {
            if peer.channelTicket != nil {
                resumable.removeAll { $0.instance == peer.instance }
                for (key, page) in peer.pages {
                    if !page.stopped && page.handoff == nil {
                        resumable.append(Grant(instance: page.instance, channel: key, url: page.url, group: page.groupID?.uuidString))
                    }
                    disconnect(page)
                }
                peer.pages.removeAll()
                if resumable.count > 64 { resumable.removeFirst(resumable.count - 64) }
            }
            peer.source?.cancel()
        }
        peer.pending?.reply.resume(throwing: MCPToolError.unavailable("页面已断开，操作结果未知。请重新观察，勿重复提交。"))
        peer.pending = nil
    }

    private func receive(_ peer: Peer) throws {
        // A dispatch source only guarantees that some bytes can be read.
        // Never wait for the rest of a frame on the UI thread.
        var chunk = [UInt8](repeating: 0, count: 64 * 1024)
        let count = recv(peer.socket.fileDescriptor, &chunk, chunk.count, MSG_DONTWAIT)
        if count < 0 && (errno == EAGAIN || errno == EINTR) { return }
        guard count > 0 else { throw CocoaError(.fileReadCorruptFile) }
        peer.buffer.append(contentsOf: chunk.prefix(count))
        while peer.buffer.count >= 4 {
            let size = peer.buffer.prefix(4).enumerated().reduce(0) { $0 | Int($1.element) << ($1.offset * 8) }
            guard (1...1_048_576).contains(size) else { throw CocoaError(.fileReadCorruptFile) }
            if peer.buffer.count < size + 4 { return }
            let body = peer.buffer.dropFirst(4).prefix(size)
            peer.buffer.removeFirst(size + 4)
            guard let message = try JSONSerialization.jsonObject(with: body) as? Object else { throw CocoaError(.fileReadCorruptFile) }
            if message["channel"] != nil {
                guard let channel = message["channel"] as? String, channel.utf8.count == 32,
                      channel.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
                      let ticket = peer.channelTicket else { throw CocoaError(.fileReadCorruptFile) }
                if let page = peer.pages[channel] {
                    if message["type"] as? String == "close" { disconnect(page); continue }
                    do { try deliver(message, to: page) } catch { disconnect(page) }
                } else if message["type"] as? String == "share" {
                    try share(message, on: peer, channel: channel, ticket: ticket)
                }
            } else {
                try deliver(message, to: peer)
            }
        }
    }

    private func share(_ hello: Object, on owner: Peer, channel: String, ticket: String) throws {
        func reject() throws {
            try owner.write(["type": "rejected", "channel": channel])
        }
        guard peers.count < 64, hello["version"] as? Int == 1,
              UUID(uuidString: hello["instance_id"] as? String ?? "") == owner.instance,
              hello["managed_ticket"] as? String == ticket,
              hello["verification_handoff"] as? Bool == true, hello["action_evidence"] as? Bool == true,
              let url = hello["url"] as? String, let origin = Peer.origin(of: url) else { return try reject() }
        let group = UUID(uuidString: hello["group_id"] as? String ?? "")
        if hello["group_id"] != nil && group == nil { return try reject() }
        if hello["resume_channel"] != nil {
            guard let previous = hello["resume_channel"] as? String, hello["open_id"] == nil,
                  hello["opener_action_id"] == nil,
                  let index = resumable.firstIndex(of: Grant(instance: owner.instance, channel: previous,
                                                            url: url, group: group?.uuidString)) else { return try reject() }
            resumable.remove(at: index)
        }
        if hello["open_id"] != nil {
            guard let id = hello["open_id"] as? String, id == owner.pending?.id,
                  owner.openingOrigin == origin else { return try reject() }
            owner.openingOrigin = nil
        }
        sequence += 1
        let page = Peer(instance: owner.instance, id: prefix + String(sequence), hello: hello, socket: owner.socket, channel: channel)
        owner.pages[channel] = page
        peers[page.id] = page
        try ready(page, hello)
    }

    private func deliver(_ message: Object, to peer: Peer) throws {
        switch message["type"] as? String {
        case "page_changed", "page_metadata":
            guard let url = message["url"] as? String, let origin = peer.origin,
                  Peer.origin(of: url) == origin else { throw CocoaError(.fileReadCorruptFile) }
            if message["type"] as? String == "page_changed" {
                peer.capture = nil
                peer.document += 1
            }
            peer.title = String((message["title"] as? String ?? "").prefix(160))
            peer.url = url
        case "element_selected": return
        case "response":
            if peer.channelTicket != nil, peer.pending?.id != message["id"] as? String { return }
            guard let pending = peer.pending, message["id"] as? String == pending.id else { throw CocoaError(.fileReadCorruptFile) }
            peer.pending = nil
            if let result = message["result"] as? Object {
                pending.reply.resume(returning: result)
            } else {
                peer.capture = nil
                let error = message["error"] as? Object
                if error?["code"] as? String == "cancelled" {
                    pending.reply.resume(throwing: WaitCancelled())
                } else if error?["code"] as? String == "action_unconfirmed" {
                    pending.reply.resume(returning: ["status": "unverified", "reason": "action_unconfirmed"])
                } else if error?["code"] as? String == "group_unavailable", peer.id == peer.instance.uuidString {
                    pending.reply.resume(returning: ["code": "group_unavailable"])
                } else {
                    pending.reply.resume(throwing: MCPToolError.unavailable(error?["message"] as? String ?? "操作未确认，请重新观察"))
                }
            }
        default: throw CocoaError(.fileReadCorruptFile)
        }
    }

    private func send(_ peer: Peer, _ method: String, _ params: Object, requestID: String? = nil) async throws -> Object {
        guard peers[peer.id] === peer, !peer.stopped else { throw MCPToolError.unavailable("原页面不可用") }
        guard peer.pending == nil else { throw MCPToolError.unavailable("页面有操作正在进行") }
        try Task.checkCancellation()
        let id = requestID ?? reference()
        let timeout = Task {
            try await Task.sleep(nanoseconds: 15_000_000_000)
            guard let pending = peer.pending, pending.id == id else { return }
            if peer.channelTicket != nil {
                peer.pending = nil
                peer.openingOrigin = nil
                pending.reply.resume(throwing: MCPToolError.unavailable("打开标签页超时，请先检查已打开的页面"))
            } else { disconnect(peer) }
        }
        defer { timeout.cancel() }
        return try await withCheckedThrowingContinuation { reply in
            peer.pending = (id, reply)
            do {
                if method == "open" { peer.openingOrigin = Peer.origin(of: params["url"] as? String ?? "") }
                try peer.write(["id": id, "type": "request", "method": method, "params": params])
            } catch { disconnect(peer) }
        }
    }

    private func pause(_ peer: Peer, reason: String) -> Object {
        if peer.handoff == nil {
            peer.handoff = reference()
            peer.reason = reason
            peer.touched = true
        }
        var item = peer.summary
        item["reason"] = peer.reason
        item["requires_user_action"] = true
        item["user_message"] = "请在支持 YTray 接管的客户端打开原标签页，完成后点继续。"
        return item
    }

    func control(_ command: String, request: Object) async throws {
        let page = request["pageId"] as? String
        let id = request["id"] as? String
        let peer = command == "pause_browser_task" || command == "stop_browser_task"
            ? page.flatMap { peers[$0] }
            : peers.values.first { id != nil && $0.handoff == id }
        guard let peer, peer.id.hasPrefix("p"), !peer.stopped else { throw MCPToolError.unavailable("任务已结束") }
        switch command {
        case "pause_browser_task": _ = pause(peer, reason: "manual"); return
        case "stop_browser_task": peer.stopped = true
        case "open_browser_handoff": _ = try await send(peer, "focus", [:]); return
        case "resume_browser_handoff":
            let check = try await send(peer, "check_verification", [:])
            guard !peer.stopped, peer.handoff == id, check["verification_required"] == nil else {
                throw MCPToolError.unavailable("请先完成原页面的验证")
            }
        default: throw MCPToolError.invalidArguments("未知任务操作")
        }
        peer.capture = nil
        peer.handoffGeneration += 1
        peer.approvedFileIDs.removeAll()
        peer.fileOwner = nil
        if let handoff = peer.handoff {
            finished.append(["handoff_id": handoff, "page_id": peer.id, "status": peer.stopped ? "stopped" : "resumed", "requires_observation": !peer.stopped])
            if finished.count > 32 { finished.removeFirst() }
            peer.handoff = nil
        }
    }

    private func remember(_ receipt: Receipt) {
        receipts.append(receipt)
        if receipts.count > 60 { receipts.removeFirst() }
    }

    private func verify(_ arguments: Object) async throws -> Object {
        let text = (arguments["expected_text"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines)
        let url = arguments["expected_url"] as? String
        guard let action = receipts.first(where: { $0.id == arguments["action_id"] as? String }),
              !action.page.stopped, (text?.isEmpty == false) != (url?.isEmpty == false) else {
            throw MCPToolError.invalidArguments("请提供有效的动作 ID 和一个预期文本或网址")
        }
        var params = arguments
        var target = action
        if let id = arguments["readback_action_id"] as? String {
            let unavailable = MCPToolError.invalidArguments("请使用同一网站新打开的只读结果页及其预期记录文本")
            guard text?.isEmpty == false, url == nil, let read = receipts.first(where: { $0.id == id }) else { throw unavailable }
            if read.opened {
                guard let after = action.readbackAfter, read.started > after else { throw unavailable }
                target = read
            } else {
                guard let after = action.readbackAfter ?? action.dispatchedAt, read.started > after,
                      ["dispatched", "observed", "unverified"].contains(action.state),
                      read.page === action.page, read.document == action.document,
                      let linked = read.linkedPageID, let opened = peers[linked], opened.document == 0,
                      opened.openerActionID == read.id, !receipts.contains(where: { $0.page === opened }) else { throw unavailable }
                target = Receipt(id: read.id, page: opened, method: "open", started: read.started)
            }
            guard target.page !== action.page, target.page.instance == action.page.instance,
                  action.page.groupID == nil || target.page.groupID == action.page.groupID,
                  action.origin != nil, target.page.origin == action.origin, target.document == target.page.document else { throw unavailable }
            params.removeValue(forKey: "readback_action_id")
            params.removeValue(forKey: "require_readback")
            params["action_id"] = read.id
        }
        if target.opened { params["opened_page"] = true }
        var result: Object = [:]
        for attempt in 0...25 {
            guard !action.page.stopped, !target.page.stopped else { throw MCPToolError.unavailable("任务已停止") }
            if action.page.handoff != nil { return pause(action.page, reason: "manual") }
            if target.page.handoff != nil { return pause(target.page, reason: "manual") }
            if target.opened && target.page.document != target.document { throw MCPToolError.unavailable("结果页已发生变化") }
            result = try await send(target.page, "verify", params)
            guard !action.page.stopped, !target.page.stopped else { throw MCPToolError.unavailable("任务已停止") }
            if target.opened && target.page.document != target.document { throw MCPToolError.unavailable("结果页已发生变化") }
            if result["status"] as? String != "pending" { break }
            if attempt == 25 { result["status"] = "unverified"; break }
            try await Task.sleep(nanoseconds: 200_000_000)
        }
        if result["status"] as? String != "verified" {
            action.page.capture = nil
            result["requires_observation"] = true
            if result["status"] as? String != "failed", action.readbackAfter == nil {
                action.readbackAfter = DispatchTime.now().uptimeNanoseconds
            }
        }
        if action.state != "verified", let status = result["status"] as? String {
            action.state = status == "failed" ? "verification_failed" : status
        }
        result["action_id"] = action.id
        result["page_id"] = action.page.id
        if target !== action { result["readback_page_id"] = target.page.id }
        return result
    }

    private func shareFiles(_ page: Peer, arguments: Object, confirmFiles: FileConfirmation) async throws -> Object {
        guard !sharingFiles, let origin = page.origin, let capture = page.capture,
              arguments["capture_id"] as? String == capture else {
            throw MCPToolError.invalidArguments("请先观察目标页面，一次只能申请一批文件")
        }
        let paths = try BrowserUseFiles.paths(arguments["paths"])
        let document = page.document
        sharingFiles = true
        defer { sharingFiles = false }
        guard try await confirmFiles(origin, paths) else {
            throw MCPFileApproval.Failure.denied
        }
        func check() throws {
            try Task.checkCancellation()
            guard peers[page.id] === page, !page.stopped, page.handoff == nil, page.document == document,
                  page.capture == capture else { throw MCPToolError.unavailable("原页面不可用或任务已暂停，请重新观察") }
        }
        var files: [Object] = []
        var remaining = BrowserUseFiles.maximumBytes
        for path in paths {
            try check()
            let (name, mime, data) = try await Task.detached(priority: .userInitiated) { [remaining] in
                try BrowserUseFiles.read(path, remaining: remaining)
            }.value
            remaining -= data.count
            let id = reference()
            for offset in stride(from: 0, to: data.count, by: BrowserUseFiles.chunkBytes) {
                try check()
                let end = min(offset + BrowserUseFiles.chunkBytes, data.count)
                let response = try await send(page, "file_chunk", [
                    "capture_id": capture, "file_id": id, "name": name, "mime": mime,
                    "size": data.count, "offset": offset, "reset": files.isEmpty && offset == 0,
                    "data": data[offset..<end].base64EncodedString(),
                ])
                try check()
                if response["verification_required"] != nil { return pause(page, reason: "verification") }
                guard response["received"] as? Int == end else { throw MCPToolError.unavailable("文件传输未确认") }
            }
            files.append(["file_id": id, "name": name, "mime": mime, "size": data.count])
        }
        return ["files": files, "status": "prepared", "page_id": page.id]
    }

    func call(_ name: String, arguments: Object, client: Client = Client(persistent: false), request: AnyHashable? = nil, confirmFiles: FileConfirmation = { _, _ in false }) async throws -> Object {
        if let value = arguments["wait_for"] {
            guard let text = value as? String, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
                  text.utf16.count <= 160, arguments["observe_after"] as? Bool != false else {
                throw MCPToolError.invalidArguments("请提供 1 至 160 个字符的等待目标并启用观察")
            }
        }
        var input = arguments
        input.removeValue(forKey: "probe_toolbar")
        if name == "browser_probe_toolbar" {
            guard input["query"] != nil, Set(input.keys) == Set(["page_id", "query"]) else {
                throw MCPToolError.invalidArguments("请提供 page_id 和 query")
            }
            input["probe_toolbar"] = true
        }
        if name == "browser_observe" || name == "browser_probe_toolbar" {
            if let value = input["query"] {
                guard let query = value as? String, !query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
                      query.utf16.count <= 160, input["wait_for"] == nil else {
                    throw MCPToolError.invalidArguments("query 应为 1 至 160 个字符，不能同时指定 wait_for")
                }
            }
            let since = input.removeValue(forKey: "since_capture") as? String
            let fallback = client.newDraft && input["query"] == nil ? "editor" : "full"
            let detail = input.removeValue(forKey: "detail") as? String ?? (since == nil ? fallback : "changes")
            guard ["full", "summary", "interactive", "editor", "changes", "delta"].contains(detail) else {
                throw MCPToolError.invalidArguments("请使用有效的 detail")
            }
            input["document_scope"] = true
            if detail == "summary" || detail == "editor" { input["detail"] = detail }
            let scope = (input["query"] as? String).map { "query:" + $0 }
                ?? (input["wait_for"] as? String).map { "wait:" + $0 } ?? ""
            do {
                let view = try await perform("browser_observe", arguments: input, client: client, confirmFiles: confirmFiles, request: request)
                let generation = peers[input["page_id"] as? String ?? ""]?.handoffGeneration ?? 0
                return client.project(view, detail: detail, since: since, scope: "\(generation)/" + scope)
            } catch is WaitCancelled {
                return ["code": "cancelled", "message": "已取消等待"]
            }
        }
        let after = input.removeValue(forKey: "observe_after") as? Bool != false
        guard ["browser_open", "browser_type", "browser_fill", "browser_click", "browser_scroll", "browser_set_files"].contains(name),
              after || input["wait_for"] != nil else {
            return try await perform(name, arguments: input, client: client, confirmFiles: confirmFiles)
        }
        var read: Object = [:]
        read["wait_for"] = input.removeValue(forKey: "wait_for")
        let prior = peers[input["page_id"] as? String ?? ""]?.capture
        var result = try await perform(name, arguments: input, client: client, confirmFiles: confirmFiles)
        guard let action = result["action_id"] as? String, result["handoff_id"] == nil,
              result["status"] as? String != "unverified",
              let id = result["page_id"] as? String, let source = peers[id] else { return result }
        if result["switch_to"] != nil && result["new_tab"] as? String == "observed" { return result }
        if result["switch_to"] != nil || input["switch_action_id"] != nil ||
            (client.newDraft && (name == "browser_type" || name == "browser_set_files")) {
            read["detail"] = "editor"
        }
        var page = source
        if let target = result["opened_page_id"] as? String {
            guard let opened = peers[target], target != id, opened.instance == source.instance,
                  opened.openerActionID == action, !opened.touched, opened.groupID == source.groupID else {
                result["observation_error"] = "target_unavailable"
                return result
            }
            page = opened
        } else if name != "browser_open" && prior != page.capture {
            result["observation_error"] = "stale_document"
            return result
        }
        read["page_id"] = page.id
        if page.captureFrame > 0 { read["frame_id"] = page.captureFrame }
        do {
            var view = try await perform("browser_observe", arguments: read, client: client, confirmFiles: confirmFiles)
            if view["handoff_id"] != nil {
                view["action_id"] = result["action_id"]
                view["action_dispatched"] = true
                return view
            }
            if let nodes = view["nodes"] as? [Object], nodes.count > 24 {
                view["nodes"] = Array(nodes.prefix(24))
                view["truncated"] = true
            }
            if let text = view["text"] as? String, text.count > 1200 {
                view["text"] = String(text.prefix(1200))
                view["truncated"] = true
            }
            result["observation"] = client.project(view, detail: "full", since: nil)
        } catch {
            try Task.checkCancellation()
            result["observation_error"] = "readback_unavailable"
        }
        return result
    }

    private func perform(_ name: String, arguments: Object, client: Client, confirmFiles: FileConfirmation, request: AnyHashable? = nil) async throws -> Object {
        let method = String(name.dropFirst("browser_".count))
        let instance = arguments["instance_id"] as? String
        if let instance, UUID(uuidString: instance) == nil { throw MCPToolError.invalidArguments("请从 browser_list_instances 复制完整 UUID，首次 browser_list_pages 请传 {}") }
        let matching = peers.values.filter { instance == nil || $0.instance == UUID(uuidString: instance ?? "") }
        switch method {
        case "list_pages":
            let group = UUID(uuidString: arguments["group_id"] as? String ?? "")
            if arguments["group_id"] != nil && group == nil { throw MCPToolError.invalidArguments("无效的 group_id") }
            let pages = matching.filter { $0.id.hasPrefix("p") && (group == nil || $0.groupID == group) }
            let shared = pages.map { page -> Object in
                var info = page.summary
                info["url"] = page.url
                if group != nil {
                    info["requires_observation"] = true
                    if let last = receipts.last(where: { $0.page === page }) {
                        info["last_action"] = ["action_id": last.id, "method": last.method, "state": last.state,
                                               "automatic_replay_allowed": false] as Object
                    }
                }
                return info
            }
            var listing: Object = ["pages": shared]
            if group == nil && !shared.isEmpty {
                listing["hint"] = "Only shared tabs are listed. Restored background tabs may be absent. For a missing site, use browser_open with a confirmed URL in the same instance."
            }
            return listing
        case "open":
            if let group = arguments["group_id"] as? String {
                guard instance != nil, arguments["group_name"] == nil, UUID(uuidString: group) != nil else {
                    throw MCPToolError.invalidArguments("请使用同一实例的 group_id 和 instance_id，或指定新的 group_name")
                }
            }
            var params = arguments
            try client.protectDraft(method, &params, supported: true)
            params.removeValue(forKey: "automatic_groups")
            let task = params.removeValue(forKey: "task_id") as? String ?? ""
            if arguments["task_id"] != nil && (task.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || task.count > 96) {
                throw MCPToolError.invalidArguments("无效的 task_id")
            }
            let switching = arguments["switch_action_id"] != nil
            if switching {
                guard instance != nil, arguments["group_name"] == nil, arguments["task_id"] == nil,
                      let action = arguments["switch_action_id"] as? String,
                      action.range(of: "^[0-9a-f]{32}$", options: .regularExpression) != nil else {
                    throw MCPToolError.invalidArguments("请使用点击返回的 switch_target")
                }
                if params["group_id"] == nil {
                    guard let click = receipts.last(where: { $0.id == action }), click.method == "click",
                          peers[click.page.id] === click.page, click.page.instance == instance.flatMap(UUID.init(uuidString:)),
                          click.page.document == click.document, !click.page.stopped, click.page.handoff == nil else {
                        throw MCPToolError.unavailable("编辑器切换的来源页已不可用")
                    }
                    params["group_id"] = click.page.groupID?.uuidString.lowercased()
                }
            }
            let automatic = !switching && params["group_name"] == nil && params["group_id"] == nil
            let (site, title) = Self.automaticGroup(arguments["url"] as? String ?? "")
            if automatic {
                let preferred = instance.flatMap(UUID.init(uuidString:)) ?? client.groups.first(where: { $0.task == task })?.instance
                if let preferred { params["instance_id"] = preferred.uuidString.lowercased() }
                if let previous = client.groups.first(where: { $0.task == task && $0.site == site && $0.instance == preferred }) {
                    params["group_id"] = previous.group.uuidString.lowercased()
                } else {
                    params["group_name"] = title
                    params["automatic_groups"] = client.groups.filter { $0.task == task && $0.instance == preferred }
                        .map { $0.group.uuidString.lowercased() }
                }
            }
            let target = (params["instance_id"] as? String).flatMap(UUID.init(uuidString:))
            let browsers = matching.filter { $0.id == $0.instance.uuidString && (target == nil || $0.instance == target) }
            guard browsers.count == 1, let browser = browsers.first else {
                throw MCPToolError.unavailable("请从 YTray 启动带新版插件的浏览器，有多个实例时指定 instance_id")
            }
            if switching && !browser.supportsEditorSwitch {
                throw MCPToolError.unavailable("请更新浏览器插件后再接入编辑器标签页")
            }
            let action = reference()
            let started = DispatchTime.now().uptimeNanoseconds
            let opened = try await send(browser, "open", params, requestID: action)
            if opened["code"] as? String == "group_unavailable" {
                if automatic, let id = params["group_id"] as? String {
                    client.groups.removeAll { $0.task == task && $0.instance == browser.instance && $0.group.uuidString.lowercased() == id }
                }
                throw MCPToolError.unavailable("原标签组不可用，请先列出页面确认打开结果")
            }
            guard let id = opened["page_id"] as? String, let page = peers[id], page.instance == browser.instance,
                  (browser.channelTicket == nil || page.channel.flatMap({ browser.pages[$0] }) === page),
                  page.openID == action else {
                throw MCPToolError.unavailable("无法确认打开的标签页，请先列出页面")
            }
            if automatic, let group = page.groupID {
                client.groups.removeAll { $0.task == task && $0.site == site && $0.instance == browser.instance }
                client.groups.insert((task, site, browser.instance, group), at: 0)
                if client.groups.count > 64 { client.groups.removeLast() }
            }
            page.touched = true
            remember(Receipt(id: action, page: page, method: method, started: started))
            var result = page.summary
            if client.newDraft { result["new_draft"] = true }
            result["url"] = page.url
            result["action_id"] = action
            return result
        case "verify_action": return try await verify(arguments)
        case "wait_handoff":
            guard let id = arguments["handoff_id"] as? String else { throw MCPToolError.invalidArguments("缺少 handoff_id") }
            for _ in 0..<100 {
                if let outcome = finished.first(where: { $0["handoff_id"] as? String == id }) { return outcome }
                guard peers.values.contains(where: { $0.handoff == id }) else { throw MCPToolError.unavailable("接管已失效") }
                try await Task.sleep(nanoseconds: 200_000_000)
            }
            return ["handoff_id": id, "status": "waiting_for_user"]
        default: break
        }

        var params = arguments
        guard let pageID = arguments["page_id"] as? String, pageID.hasPrefix("p"), let page = peers[pageID], !page.stopped else {
            throw MCPToolError.unavailable("页面不可用或任务已停止，请勿重放操作")
        }
        page.touched = true
        if page.handoff != nil || method == "request_handoff" {
            return pause(page, reason: arguments["reason"] as? String ?? "manual")
        }
        guard page.pending == nil else { throw MCPToolError.unavailable("页面正在操作") }
        try client.protectDraft(method, &params, supported: page.supportsNewDraft)
        if method == "type", let format = arguments["format"] {
            guard format as? String == "markdown", arguments["input_method"] == nil, arguments["mode"] as? String != "insert" else {
                throw MCPToolError.invalidArguments("格式粘贴只支持空白正文和追加")
            }
            guard page.supportsMarkdownPaste else { throw MCPToolError.unavailable("请更新插件后再粘贴富文本") }
        }
        if ["request_files", "set_files"].contains(method) && !page.supportsFiles
            || (method == "type" && arguments["mode"] as? String == "append" && !page.supportsAppend) {
            throw MCPToolError.unavailable("请更新插件后再使用此操作")
        }
        if method == "fill" {
            guard page.supportsFill else { throw MCPToolError.unavailable("请更新插件或逐项使用 browser_type") }
            guard let fields = arguments["fields"] as? [Object], (2...4).contains(fields.count),
                  fields.allSatisfy({ field in
                      guard field.count == 2, let id = field["node_id"] as? String, let text = field["text"] as? String
                      else { return false }
                      return id.range(of: #"^n[0-9a-z]{1,12}$"#, options: .regularExpression) != nil && text.utf16.count <= 8000
                  }), Set(fields.compactMap { $0["node_id"] as? String }).count == fields.count else {
                throw MCPToolError.invalidArguments("请使用同一快照内 2 至 4 个不同的控件及文本")
            }
        }
        if method == "request_files" {
            if client.newDraft && page.draftFilesScope != client.editorScope {
                throw MCPToolError.invalidArguments("未申请文件。用 detail=editor 核对标题、正文及可编辑框架，确认 blank_body 或 body_present 后再申请。")
            }
            let result = try await shareFiles(page, arguments: arguments, confirmFiles: confirmFiles)
            page.fileOwner = client
            page.approvedFileIDs = Set((result["files"] as? [Object] ?? []).compactMap { $0["file_id"] as? String })
            return result
        }
        if method == "set_files" {
            guard let ids = arguments["file_ids"] as? [String], (1...12).contains(ids.count),
                  page.fileOwner === client, Set(ids).isSubset(of: page.approvedFileIDs),
                  Set(ids).count == ids.count, ids.allSatisfy({ $0.utf8.count == 32 && $0.allSatisfy({ $0.isHexDigit }) })
            else { throw MCPToolError.invalidArguments("请使用本页已授权的文件 ID") }
        }
        if (method == "observe" && params["detail"] as? String == "editor")
            || (method == "click" && params["draft_only"] as? Bool == true) {
            params["editor_scope"] = client.editorScope
        }
        let mutation = ["click", "type", "fill", "scroll", "set_files"].contains(method)
        var receipt: Receipt?
        let document = page.document
        if method == "observe" {
            if params["query"] != nil && !page.supportsTargetedObservation {
                throw MCPToolError.unavailable("请更新插件或去掉 query 后再观察")
            }
            page.capture = nil
            params["capture_id"] = reference()
        } else if mutation {
            guard let capture = page.capture, method == "scroll" || params["capture_id"] as? String == capture else {
                throw MCPToolError.invalidArguments("请重新观察原页面")
            }
            let id = reference()
            params["action_id"] = id
            receipt = Receipt(id: id, page: page, method: method)
        }
        var result: Object
        do {
            if method == "observe", params["wait_for"] != nil, let request {
                guard client.waits[request] == nil else { throw MCPToolError.invalidArguments("重复的请求 ID") }
                let id = reference()
                client.waits[request] = { [weak page] in
                    guard let page, page.pending?.id == id else { return }
                    try? page.write(["type": "cancel_observation", "id": id])
                }
                defer { client.waits.removeValue(forKey: request) }
                result = try await send(page, method, params, requestID: id)
            } else {
                result = try await send(page, method, params)
            }
        } catch {
            guard receipt != nil, peers[page.id] == nil else { throw error }
            result = ["status": "unverified", "reason": "page_disconnected"]
        }
        guard !page.stopped else { throw MCPToolError.unavailable("用户已停止任务，请勿继续") }
        if let receipt {
            if method == "click" && result["status"] as? String == "dispatched" {
                receipt.dispatchedAt = DispatchTime.now().uptimeNanoseconds
                receipt.linkedPageID = result["opened_page_id"] as? String
            }
            if let status = result["status"] as? String, ["unverified", "partial"].contains(status) { receipt.state = status }
            if result["verification_required"] != nil { receipt.state = "verification_required" }
            remember(receipt)
            if result["status"] as? String == "unverified" {
                page.capture = nil
                result["requires_observation"] = true
                result["automatic_replay_allowed"] = false
                receipt.readbackAfter = DispatchTime.now().uptimeNanoseconds
            }
        }
        if result["verification_required"] != nil {
            result = pause(page, reason: "verification")
        } else if method == "observe" {
            guard document == page.document, (result["capture_id"] as? String) == (params["capture_id"] as? String)
                else { throw MCPToolError.unavailable("页面已变化，请重新观察") }
            page.capture = result["capture_id"] as? String
            page.draftFilesScope = ["blank_body", "body_present"].contains(result["draft_state"] as? String ?? "")
                ? params["draft_scope"] as? String : nil
            page.captureFrame = result["frame_id"] as? Int ?? 0
        }
        result["page_id"] = pageID
        result["action_id"] = params["action_id"]
        return result
    }
}
