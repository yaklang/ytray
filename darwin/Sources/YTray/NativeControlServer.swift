import Foundation
import Darwin
import AppKit

/// Current-user IPC used by first-party desktop clients. Independent from MCP.
final class NativeControlServer {
    private weak var store: InstanceStore?
    private weak var pageMCP: YTrayMCPController?
    private var confirmingComputerControl = false
    private let socketURL: URL
    private let queue = DispatchQueue(label: "io.yaklang.ytray.native-control")
    private var descriptor: Int32 = -1

    @MainActor
    init(store: InstanceStore, pageMCP: YTrayMCPController) {
        self.store = store
        self.pageMCP = pageMCP
        socketURL = store.applicationDirectory.appendingPathComponent("control.sock")
    }

    func start() {
        guard descriptor < 0 else { return }
        let path = socketURL.path
        let pathBytes = Array(path.utf8) + [UInt8(0)]
        var address = sockaddr_un()
        guard pathBytes.count <= MemoryLayout.size(ofValue: address.sun_path) else {
            DiagnosticLog.error("native-control", NSError(domain: "YTray", code: 1,
                userInfo: [NSLocalizedDescriptionKey: "原生控制 Socket 路径过长"]))
            return
        }

        let server = socket(AF_UNIX, SOCK_STREAM, 0)
        guard server >= 0 else { return }
        unlink(path)
        address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        address.sun_family = sa_family_t(AF_UNIX)
        withUnsafeMutableBytes(of: &address.sun_path) { (buffer: UnsafeMutableRawBufferPointer) in
            buffer.copyBytes(from: pathBytes)
        }
        let bound = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(server, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard bound == 0, listen(server, 4) == 0 else {
            close(server)
            return
        }
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: path)
        descriptor = server
        queue.async { [weak self] in self?.acceptLoop(server) }
    }

    func stop() {
        let server = descriptor
        descriptor = -1
        if server >= 0 {
            shutdown(server, SHUT_RDWR)
            close(server)
        }
        unlink(socketURL.path)
    }

    private func acceptLoop(_ server: Int32) {
        while descriptor == server {
            let client = accept(server, nil, nil)
            guard client >= 0 else { continue }
            var noPipe: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &noPipe, socklen_t(MemoryLayout.size(ofValue: noPipe)))
            var timeout = timeval(tv_sec: 3, tv_usec: 0)
            setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout.size(ofValue: timeout)))
            guard let request = Self.readRequest(client) else {
                close(client)
                continue
            }
            if request["action"] as? String == "browser_use", let hello = request["hello"] as? [String: Any] {
                var unlimited = timeval()
                setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &unlimited, socklen_t(MemoryLayout.size(ofValue: unlimited)))
                var sendLimit = timeval(tv_sec: 1, tv_usec: 0)
                setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, &sendLimit, socklen_t(MemoryLayout.size(ofValue: sendLimit)))
                Task { @MainActor [weak self] in
                    let socket = FileHandle(fileDescriptor: client, closeOnDealloc: true)
                    guard let mcp = self?.pageMCP, mcp.isEnabled, mcp.phase == .running,
                          let raw = hello["instance_id"] as? String, let id = UUID(uuidString: raw),
                          hello["managed_ticket"] as? String == BrowserLauncher.browserUseTicket(id) else {
                        try? socket.close()
                        return
                    }
                    mcp.browserUse.accept(hello, instance: id, socket: socket)
                }
                continue
            }
            Task { @MainActor [weak self] in
                let response = await self?.handle(request) ?? Self.failure("YTray 正在退出")
                Self.write(response, to: client)
                close(client)
            }
        }
    }

    private static func readRequest(_ client: Int32) -> [String: Any]? {
        var data = Data()
        var buffer = [UInt8](repeating: 0, count: 4096)
        while data.count <= 64 * 1024 {
            let count = recv(client, &buffer, buffer.count, 0)
            guard count > 0 else { return nil }
            data.append(contentsOf: buffer.prefix(count))
            if let newline = data.firstIndex(of: 10) {
                do { return try JSONSerialization.jsonObject(with: Data(data[..<newline])) as? [String: Any] }
                catch { DiagnosticLog.error("control.request", error); return nil }
            }
        }
        return nil
    }

    @MainActor
    private func handle(_ request: [String: Any]) async -> Data {
        guard let store else { return Self.failure("YTray 正在退出") }
        switch request["action"] as? String {
        case "get_status":
            return Self.encode([
                "ok": true,
                "version": Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "development",
                "protocolVersion": 1,
                "defaultRuntimeId": store.defaultRuntime.map { $0.id.uuidString as Any } ?? NSNull(),
                "runtimes": store.runtimes.map { ["id": $0.id.uuidString, "name": $0.displayTitle] },
                "environments": store.templates.map { template -> [String: Any] in
                    var item: [String: Any] = ["id": template.id.uuidString, "name": template.name,
                                               "networkFromTemplate": template.network != .choose]
                    item["runtimeId"] = template.runtimeID?.uuidString
                    return item
                },
                "services": mcpServices(store),
                "browserWorkflow": ["tasks": pageMCP?.browserUse.tasks ?? []],
            ])
        case "pause_browser_task", "stop_browser_task", "open_browser_handoff", "resume_browser_handoff":
            guard let pageMCP, pageMCP.isEnabled, let action = request["action"] as? String else {
                return Self.failure("浏览器控制尚未开启")
            }
            do {
                try await pageMCP.browserUse.control(action, request: request)
                return Self.encode(["ok": true])
            } catch { return Self.failure(error.localizedDescription) }
        case "set_mcp_enabled":
            guard let service = request["service"] as? String, let enabled = request["enabled"] as? Bool else {
                return Self.failure("MCP 开关状态无效")
            }
            return await setMcpEnabled(store, service: service, enabled: enabled)
        case "get_mcp_configuration":
            do {
                guard let service = request["service"] as? String, let config = try mcpConfiguration(store, service: service) else {
                    return Self.failure("YTray MCP 服务尚未就绪")
                }
                return Self.encode(["ok": true, "configuration": config])
            } catch { return Self.failure(error.localizedDescription) }
        case "launch_browser":
            guard !store.isLaunching else { return Self.failure("YTray 正在启动另一个浏览器实例") }
            guard request["runtimeId"] == nil || request["runtimeId"] is String,
                  request["environmentId"] == nil || request["environmentId"] is String,
                  request["useProxy"] == nil || request["useProxy"] is Bool else {
                return Self.failure("启动参数类型错误")
            }
            do {
                let configuration = try store.automationConfiguration(environmentID: request["environmentId"] as? String,
                    runtimeID: request["runtimeId"] as? String, useProxy: request["useProxy"] as? Bool ?? false)
                store.launch(mode: .quick, customSettings: configuration, launchUsesProxy: !configuration.proxyServer.isEmpty)
            } catch { return Self.failure(error.localizedDescription) }
            guard let instanceId = store.launchingInstanceID else {
                return Self.failure(store.errorMessage ?? "YTray 无法启动浏览器")
            }
            return Self.encode(["ok": true, "instanceId": instanceId.uuidString])
        case "list_history":
            let instances: [[String: Any]] = store.historyInstances
                .sorted { $0.startedAt > $1.startedAt }
                .map { instance in
                    [
                        "id": instance.id.uuidString,
                        "name": instance.name,
                        "runtime": [instance.runtimeName, instance.runtimeVersion]
                            .compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: " "),
                        "status": instance.status.rawValue,
                        "startUrl": instance.startURL,
                        "pageTitle": instance.lastPageTitle ?? "",
                        "pageUrl": instance.lastPageURL ?? "",
                        "badge": instance.dockBadge ?? "",
                        "startedAt": Int(instance.startedAt.timeIntervalSince1970 * 1000),
                    ]
                }
            return Self.encode(["ok": true, "instances": instances])
        case "claim_launch_approval":
            guard let rawID = request["id"] as? String, let id = UUID(uuidString: rawID) else {
                return Self.failure("浏览器实例 ID 无效")
            }
            guard let requestID = (request["requestId"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
                  !requestID.isEmpty, requestID.utf8.count <= 160,
                  requestID.rangeOfCharacter(from: .controlCharacters) == nil else {
                return Self.failure("配对请求 ID 无效")
            }
            let result = store.claimYakitLaunch(id, requestID: requestID)
            return Self.encode(["ok": true, "approved": result.approved, "reason": result.reason])
        case "restore_history":
            guard !store.isLaunching else { return Self.failure("YTray 正在启动另一个浏览器实例") }
            guard let value = request["id"] as? String, let id = UUID(uuidString: value),
                  let history = store.historyInstances.first(where: { $0.id == id }) else {
                return Self.failure("没有找到可恢复的浏览器实例")
            }
            store.restoreHistory(history)
            return Self.encode(["ok": true])
        default:
            return Self.failure("不支持的原生控制命令")
        }
    }

    @MainActor
    private func mcpServices(_ store: InstanceStore) -> [[String: Any]] {
        let browserEnabled = pageMCP?.isEnabled == true
        let gatewayRunning = pageMCP?.phase == .running
        return [
            ["id": "instances", "enabled": store.isMCPAvailable, "ready": store.isMCPAvailable],
            ["id": "browser", "enabled": browserEnabled, "ready": browserEnabled && gatewayRunning],
            ["id": "computer", "enabled": store.systemControl.isActive,
             "ready": store.systemControl.phase == .running && gatewayRunning],
        ]
    }

    @MainActor
    private func mcpConfiguration(_ store: InstanceStore, service: String) throws -> String? {
        switch service {
        case "instances" where store.isMCPAvailable:
            return try MCPClientConfig.render([.init(.identity, url: MCPServer.endpoint)], client: .cursor, preview: false)
        case "browser":
            guard let pageMCP, pageMCP.isEnabled, pageMCP.phase == .running else { return nil }
            return try pageMCP.configurationJSON
        case "computer":
            guard let pageMCP, pageMCP.phase == .running else { return nil }
            return try store.systemControl.configurationJSON(port: pageMCP.configuredPort)
        default:
            return nil
        }
    }

    @MainActor
    private func setMcpEnabled(_ store: InstanceStore, service: String, enabled: Bool) async -> Data {
        switch service {
        case "instances":
            if enabled {
                guard store.startMCPService() else { return Self.failure(store.mcpStatusMessage) }
            } else {
                store.stopMCPService()
            }
        case "browser":
            guard let pageMCP else { return Self.failure("浏览器页面控制不可用") }
            pageMCP.setEnabled(enabled)
            if enabled && pageMCP.phase != .running { return Self.failure(pageMCP.statusText) }
        case "computer":
            guard let pageMCP else { return Self.failure("电脑控制不可用") }
            if enabled && !store.systemControl.isActive {
                guard !confirmingComputerControl else { return Self.failure("YTray 正在等待电脑控制授权") }
                confirmingComputerControl = true
                defer { confirmingComputerControl = false }
                let alert = NSAlert()
                alert.messageText = "允许 Memfit 启用 YTray 电脑控制？"
                alert.addButton(withTitle: "允许")
                alert.addButton(withTitle: "取消")
                NSApp.activate(ignoringOtherApps: true)
                guard alert.runModal() == .alertFirstButtonReturn else { return Self.failure("YTray 电脑控制未获授权") }
                await store.systemControl.start()
                guard store.systemControl.phase == .running else {
                    return Self.failure(store.systemControl.lastError)
                }
            } else if !enabled {
                store.systemControl.stop()
            }
            pageMCP.reconcileServices()
            if enabled && pageMCP.phase != .running { return Self.failure(pageMCP.statusText) }
        default:
            return Self.failure("不支持的 YTray MCP 服务")
        }
        return Self.encode(["ok": true, "services": mcpServices(store)])
    }

    private static func failure(_ message: String) -> Data {
        encode(["ok": false, "error": message])
    }

    private static func encode(_ value: [String: Any]) -> Data {
        (try? JSONSerialization.data(withJSONObject: value)) ?? Data(#"{"ok":false,"error":"编码失败"}"#.utf8)
    }

    private static func write(_ response: Data, to client: Int32) {
        var payload = response
        payload.append(10)
        payload.withUnsafeBytes { bytes in
            var sent = 0
            while sent < bytes.count {
                let count = Darwin.send(client, bytes.baseAddress!.advanced(by: sent), bytes.count - sent, 0)
                if count <= 0 { return }
                sent += count
            }
        }
    }
}
