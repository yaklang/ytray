import Foundation

enum MCPClientConfig {
    enum Client: String, CaseIterable {
        case cursor = "Cursor", vsCode = "VS Code", codexCLI = "Codex CLI", claudeDesktop = "Claude Desktop", json = "通用 JSON"
    }

    enum Kind: String, CaseIterable {
        var title: String {
            switch self {
            case .identity: return "身份管理"
            case .browser: return "浏览器控制"
            case .computer: return "电脑控制"
            }
        }

        case identity = "ytray"
        case browser = "ytray-browser"
        case computer = "ytray-system"
    }

    struct Service {
        let kind: Kind
        let url: String
        let authorization: String?
        var name: String { kind.rawValue }

        init(_ kind: Kind, url: String, token: String? = nil) {
            self.kind = kind
            self.url = url
            authorization = token.map { "Bearer " + $0 }
        }
    }

    static func render(_ services: [Service], client: Client, preview: Bool) throws -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        func quoted(_ value: String) throws -> String {
            String(decoding: try encoder.encode(value), as: UTF8.self)
                .replacingOccurrences(of: "\u{7f}", with: "\\u007f")
        }
        var entries = [String: [String: Any]]()
        var sections: [String] = []
        for service in services {
            let header = service.authorization.map { preview ? "Bearer ••••••••" : $0 }
            if client == .codexCLI {
                var section = "[mcp_servers.\(service.name)]\nurl = \(try quoted(service.url))"
                if let header { section += "\nhttp_headers = { Authorization = \(try quoted(header)) }" }
                sections.append(section)
            } else {
                var config: [String: Any] = ["type": "http", "url": service.url]
                if let header { config["headers"] = ["Authorization": header] }
                entries[service.name] = config
            }
        }
        if client == .codexCLI { return sections.joined(separator: "\n\n") }
        let root = [client == .vsCode ? "servers" : "mcpServers": entries]
        let options: JSONSerialization.WritingOptions = [.sortedKeys, .prettyPrinted, .withoutEscapingSlashes]
        return String(decoding: try JSONSerialization.data(withJSONObject: root, options: options), as: UTF8.self)
    }
}
