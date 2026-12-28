import Foundation

/// The question and its answer belong to the same authenticated MCP session.
/// BrowserUse admits only one file request at a time.
@MainActor
final class MCPFileApproval {
    enum Failure: String, LocalizedError {
        case limit = "file_approval_limit"
        case invalid = "file_approval_invalid"
        case unavailable = "file_approval_unavailable"
        case expired = "file_approval_expired"
        case denied = "file_access_denied"

        var errorDescription: String? {
            let reason: String
            switch self {
            case .limit: reason = "客户端已达到工具提问上限"
            case .invalid: reason = "客户端不支持此授权表单"
            case .unavailable: reason = "客户端无法处理文件授权"
            case .expired: reason = "文件授权已过期"
            case .denied: reason = "未授权文件共享"
            }
            return "\(rawValue): \(reason)，未读取文件，请勿自动重试"
        }
    }

    private typealias Answer = Result<Bool, Failure>
    private typealias Object = [String: Any]
    private var sessions: [String: (expiry: Date, forms: Bool, client: BrowserUse.Client)] = [:]

    func client(_ session: String?) -> BrowserUse.Client? {
        guard let session else { return nil }
        return sessions[session]?.client
    }
    private var pending: (id: String, session: String, answers: AsyncStream<Answer>.Continuation)?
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
        let result: Answer
        if let answer = response["result"] as? Object, response["error"] == nil {
            switch answer["action"] as? String {
            case "accept":
                guard let values = answer["content"] as? Object, values.count == 1,
                      let value = values["file_access"] as? String, value == allow || value == deny else { return false }
                result = .success(value == allow)
            case "decline", "cancel": result = .success(false)
            default: return false
            }
        } else if response["result"] == nil, let error = response["error"] as? Object {
            // Only propagate known error categories, never the client's message or paths.
            if (error["data"] as? Object)?["reason"] as? String == "elicitation_limit" {
                result = .failure(.limit)
            } else if error["code"] as? Int == -32602 {
                result = .failure(.invalid)
            } else {
                result = .failure(.unavailable)
            }
        } else { return false }
        pending = nil
        prompt.answers.yield(result)
        prompt.answers.finish()
        return true
    }

    func ask(session: String?, accept: String?, events: MCPEventStream?, origin: String, paths: [String]) async throws -> Bool {
        guard let session, touch(session), sessions[session]?.forms == true, let events, pending == nil,
              accept?.split(separator: ",").contains(where: {
                  $0.split(separator: ";").first?.trimmingCharacters(in: .whitespaces).lowercased() == "text/event-stream"
              }) == true else { throw Failure.unavailable }
        let id = UUID().uuidString
        let schema: Object = [
            "type": "object", "required": ["file_access"],
            "description": "\(origin)\n\(paths.joined(separator: "\n"))\n仅限当前标签页，授权最长 10 分钟。网站可能立即上传文件。",
            "properties": ["file_access": ["type": "string", "title": "文件共享", "enum": [deny, allow]]],
        ]
        let rpc: Object = ["jsonrpc": "2.0", "id": id, "method": "elicitation/create",
                           "params": ["message": "允许 \(origin) 使用 \(paths.count) 个本地文件吗？", "requestedSchema": schema]]
        guard let data = try? JSONSerialization.data(withJSONObject: rpc) else { throw Failure.unavailable }
        let (stream, answers) = AsyncStream<Answer>.makeStream()
        pending = (id, session, answers)
        defer {
            if pending?.id == id { pending = nil }
            answers.finish()
        }
        guard await events.send(data) else { throw Failure.unavailable }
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
        try Task.checkCancellation()
        guard let approved, touch(session) else { throw Failure.expired }
        return try approved.get()
    }
}
