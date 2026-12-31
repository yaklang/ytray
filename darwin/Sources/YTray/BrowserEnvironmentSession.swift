import Foundation

/// Chromium owns emulation state for the lifetime of this browser-level CDP connection.
/// Only page targets are attached. Workers and extension service workers keep running normally.
final class BrowserEnvironmentSession {
    private let lock = NSLock()
    private var socket: CDPWebSocket?
    private var stopped = false

    func stop() {
        lock.withLock {
            stopped = true
            socket?.close()
        }
    }

    func start(port: Int, environment: BrowserEnvironment, disconnected: @escaping () -> Void) async throws {
        let url = try await BrowserDevTools.socketURL(debugPort: port)
        let connection = try CDPWebSocket(url: url)
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                Task { [self] in
                    var ready = false
                    defer {
                        connection.close()
                        lock.withLock { socket = nil }
                    }
                    do {
                        try lock.withLock {
                            guard !stopped else { throw CancellationError() }
                            socket = connection
                        }
                        try await run(connection, environment: environment) {
                            ready = true
                            continuation.resume()
                        }
                    } catch {
                        if !ready { continuation.resume(throwing: error) }
                        else if !lock.withLock({ stopped }) {
                            DiagnosticLog.error("browser.environment", error)
                            disconnected()
                        }
                    }
                }
            }
        } onCancel: { self.stop() }
    }

    private func run(_ connection: CDPWebSocket, environment: BrowserEnvironment,
                     ready: () -> Void) async throws {
        var sequence = 0
        var pending: [Int: String] = [:]
        var pages = Set<String>()
        var initializing = true
        var timeout: DispatchWorkItem? = connection.startTimeout()
        defer { timeout?.cancel() }
        func send(_ method: String, _ params: [String: Any], session: String = "") async throws {
            sequence += 1
            var message: [String: Any] = ["id": sequence, "method": method, "params": params]
            if !session.isEmpty { message["sessionId"] = session }
            if timeout == nil { timeout = connection.startTimeout() }
            pending[sequence] = session
            try await connection.send(JSONSerialization.data(withJSONObject: message))
        }

        try await send("Target.setAutoAttach", [
            "autoAttach": true, "waitForDebuggerOnStart": true, "flatten": true,
            "filter": [["type": "page"], ["exclude": true]] as [[String: Any]]
        ])
        while true {
            if !initializing && pending.isEmpty {
                timeout?.cancel()
                timeout = nil
            }
            let data = try await connection.receive()
            guard let response = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                throw URLError(.networkConnectionLost)
            }
            if let id = response["id"] as? Int, pending.removeValue(forKey: id) != nil {
                if let error = response["error"] as? [String: Any], error["code"] as? Int != -32001 {
                    throw YTrayError.launchFailed(error["message"] as? String ?? "浏览器不支持所选环境配置")
                }
            } else if let params = response["params"] as? [String: Any], let session = params["sessionId"] as? String {
                switch response["method"] as? String {
                case "Target.attachedToTarget":
                    let target = params["targetInfo"] as? [String: Any]
                    if target?["type"] as? String == "page" {
                        pages.insert(session)
                        for command in environment.pageCommands {
                            try await send(command.method, command.params, session: session)
                        }
                    }
                    // A newly opened renderer can delay all replies until it is resumed.
                    if params["waitingForDebugger"] as? Bool == true {
                        try await send("Runtime.runIfWaitingForDebugger", [:], session: session)
                    }
                case "Target.detachedFromTarget":
                    pages.remove(session)
                    pending = pending.filter { $0.value != session }
                default: break
                }
            }
            if initializing && pending.isEmpty && !pages.isEmpty {
                initializing = false
                ready()
            }
        }
    }
}

extension BrowserEnvironment {
    var pageCommands: [(method: String, params: [String: Any])] {
        var commands: [(String, [String: Any])] = []
        if !timeZone.isEmpty {
            commands.append(("Emulation.setTimezoneOverride", ["timezoneId": timeZone]))
        }
        let size = Self.size(viewport)
        if size != nil || pixelRatio != nil {
            commands.append(("Emulation.setDeviceMetricsOverride", [
                "width": size?.width ?? 0, "height": size?.height ?? 0,
                "deviceScaleFactor": pixelRatio ?? 0, "mobile": false
            ]))
        }
        var features: [[String: String]] = []
        if let scheme { features.append(["name": "prefers-color-scheme", "value": scheme.rawValue]) }
        if let motion { features.append(["name": "prefers-reduced-motion", "value": motion == .reduced ? "reduce" : "no-preference"]) }
        if !features.isEmpty { commands.append(("Emulation.setEmulatedMedia", ["features": features])) }
        return commands
    }
}
