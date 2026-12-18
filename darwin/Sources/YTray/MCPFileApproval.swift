import Foundation

/// The question and its answer belong to the same authenticated MCP session.
/// BrowserUse admits only one file request at a time.
@MainActor
final class MCPFileApproval {
    private typealias Object = [String: Any]
    private var sessions: [String: (expiry: Date, forms: Bool, client: BrowserUse.Client)] = [:]

    func client(_ session: String?) -> BrowserUse.Client? {
        guard let session else { return nil }
        return sessions[session]?.client
    }
    private var pending: (id: String, session: String, answers: AsyncStream<Bool>.Continuation)?
    private let allow = "允许本次共享"
    private let deny = "拒绝"

    func open(version: String, capabilities: [String: Any]) -> String? {
        guard ["2025-06-18", "2025-11-25"].contains(version) else { return nil }
        let forms = (capabilities["elicitation"] as? Object).map { $0.isEmpty || $0["form"] is Object } ?? false
        sessions = sessions.filter { $0.value.expiry > Date() || $0.key == pending?.session }
        guard sessions.count < 32 else { return nil }
        let id = UUID().uuidString
        sessions[id] = (Date().addingTimeInterval(8 * 3600), forms, BrowserUse.Client())
        return id
    }

    func touch(_ session: String) -> Bool {
        guard let until = sessions[session]?.expiry, until > Date() || pending?.session == session else { return false }
        sessions[session]?.expiry = Date().addingTimeInterval(8 * 3600)
        return true
    }

    func close(_ session: String? = nil) {
        if let session { sessions[session] = nil } else { sessions.removeAll() }
        if session == nil || pending?.session == session {
            pending?.answers.finish()
            pending = nil
        }
    }

    func receive(session: String?, response: [String: Any]) -> Bool {
        guard let prompt = pending, prompt.session == session, response["id"] as? String == prompt.id else { return false }
        var accepted = false
        if let answer = response["result"] as? Object, response["error"] == nil {
            switch answer["action"] as? String {
            case "accept":
                guard let values = answer["content"] as? Object, values.count == 1,
                      let value = values["file_access"] as? String, value == allow || value == deny else { return false }
                accepted = value == allow
            case "decline", "cancel": break
            default: return false
            }
        } else if response["result"] != nil || !(response["error"] is Object) { return false }
        pending = nil
        prompt.answers.yield(accepted)
        prompt.answers.finish()
        return true
    }

    func ask(session: String?, accept: String?, events: MCPEventStream?, origin: String, paths: [String]) async -> Bool {
        guard let session, touch(session), sessions[session]?.forms == true, let events, pending == nil,
              accept?.split(separator: ",").contains(where: {
                  $0.split(separator: ";").first?.trimmingCharacters(in: .whitespaces).lowercased() == "text/event-stream"
              }) == true else { return false }
        let id = UUID().uuidString
        let schema: Object = [
            "type": "object", "required": ["file_access"],
            "description": "\(origin)\n\(paths.joined(separator: "\n"))\n仅限当前标签页，授权最长 10 分钟。网站可能立即上传文件。",
            "properties": ["file_access": ["type": "string", "title": "文件共享", "enum": [deny, allow]]],
        ]
        let rpc: Object = ["jsonrpc": "2.0", "id": id, "method": "elicitation/create",
                           "params": ["message": "允许这个网站使用 \(paths.count) 个本地文件吗？", "requestedSchema": schema]]
        guard let data = try? JSONSerialization.data(withJSONObject: rpc) else { return false }
        let (stream, answers) = AsyncStream<Bool>.makeStream()
        pending = (id, session, answers)
        defer {
            if pending?.id == id { pending = nil }
            answers.finish()
        }
        guard await events.send(data) else { return false }
        let heartbeat = Task {
            defer { answers.finish() }
            for _ in 1...20 {
                try await Task.sleep(nanoseconds: 15_000_000_000)
                guard await events.send(nil) else { break }
            }
        }
        var iterator = stream.makeAsyncIterator()
        let approved = await iterator.next()
        heartbeat.cancel()
        _ = await heartbeat.result
        return approved == true && !Task.isCancelled && touch(session)
    }
}
