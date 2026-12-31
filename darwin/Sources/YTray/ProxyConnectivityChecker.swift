import Foundation
import Network
import Security

struct ProxyCheckResult: Equatable, Sendable {
    var isSuccess: Bool
    var message: String
    var connectionMS: Int?
    var connectMS: Int?
    var connectStatus: Int?
    var sentCredentials = false
}

struct ProxyCheckDetail: Identifiable, Equatable, Sendable {
    var target: String
    var isSuccess: Bool
    var message: String
    var elapsedMilliseconds: Int
    var tunnel: ProxyCheckResult?
    var targetStatus: Int?
    var targetMS: Int?
    var targetTLSMS: Int?

    var id: String { target }
}

struct ProxyCheckReport: Equatable, Sendable {
    var details: [ProxyCheckDetail]

    var successCount: Int { details.filter(\.isSuccess).count }
    var isSuccess: Bool { successCount > 0 }
    var message: String {
        let prefix = isSuccess ? "检测成功" : "检测失败"
        return "\(prefix) · \(successCount)/\(details.count) 个目标可访问"
    }
}

enum ProxyConnectivityChecker {
    static let defaultTimeout: TimeInterval = 10
    static let defaultTargetStrings = [
        "https://example.com/",
        "https://baidu.com/",
        "https://google.com/",
    ]
    private static let queue = DispatchQueue(label: "com.yaklang.ytray.proxy-check")

    static func normalizeTarget(_ rawValue: String) throws -> URL {
        let trimmed = rawValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw YTrayError.invalidURL(rawValue) }
        let candidate = trimmed.contains("://") ? trimmed : "https://\(trimmed)"
        guard var components = URLComponents(string: candidate),
              let scheme = components.scheme?.lowercased(),
              scheme == "http" || scheme == "https",
              let host = components.host,
              !host.isEmpty,
              components.user == nil,
              components.password == nil,
              components.port.map({ (1...65_535).contains($0) }) ?? true else {
            throw YTrayError.invalidURL(rawValue)
        }
        components.scheme = scheme
        if components.path.isEmpty { components.path = "/" }
        guard let url = components.url else { throw YTrayError.invalidURL(rawValue) }
        return url
    }

    static func checkDefaultTargets(
        endpoint: ProxyEndpoint,
        username: String,
        password: String,
        customTarget: String,
        timeout: TimeInterval = defaultTimeout
    ) async -> ProxyCheckReport {
        var targets: [URL] = []
        var validationFailures: [ProxyCheckDetail] = []
        let trimmedCustomTarget = customTarget.trimmingCharacters(in: .whitespacesAndNewlines)
        for raw in defaultTargetStrings + (trimmedCustomTarget.isEmpty ? [] : [trimmedCustomTarget]) {
            do {
                let customURL = try normalizeTarget(raw)
                if !targets.contains(where: {
                    $0.absoluteString.caseInsensitiveCompare(customURL.absoluteString) == .orderedSame
                }) {
                    targets.append(customURL)
                }
            } catch {
                validationFailures.append(ProxyCheckDetail(
                    target: raw,
                    isSuccess: false,
                    message: (error as? LocalizedError)?.errorDescription ?? error.localizedDescription,
                    elapsedMilliseconds: 0
                ))
            }
        }

        let checked = await withTaskGroup(of: IndexedProxyCheckDetail.self) { group in
            for (index, target) in targets.enumerated() {
                group.addTask {
                    let detail = await probe(endpoint: endpoint, username: username, password: password,
                                             target: target, timeout: timeout, requestTarget: true)
                    return IndexedProxyCheckDetail(index: index, detail: detail)
                }
            }
            var values: [IndexedProxyCheckDetail] = []
            for await value in group { values.append(value) }
            return values.sorted { $0.index < $1.index }.map(\.detail)
        }
        return ProxyCheckReport(details: checked + validationFailures)
    }

    fileprivate static func milliseconds(since start: ContinuousClock.Instant, until end: ContinuousClock.Instant = .now) -> Int {
        let duration = start.duration(to: end).components
        return Int(duration.seconds * 1000) + Int(duration.attoseconds / 1_000_000_000_000_000)
    }

    private static func request(_ url: URL, endpoint: ProxyEndpoint?, username: String, password: String,
                                timeout: TimeInterval, lookup: Bool) async throws -> (Int, Data) {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForResource = timeout
        config.httpShouldSetCookies = false
        config.urlCache = nil
        config.urlCredentialStorage = nil
        if let endpoint {
            guard let number = UInt16(exactly: endpoint.port), number > 0, let port = NWEndpoint.Port(rawValue: number) else {
                throw URLError(.badURL)
            }
            var proxy = ProxyConfiguration(httpCONNECTProxy: .hostPort(host: NWEndpoint.Host(endpoint.host), port: port),
                                           tlsOptions: endpoint.scheme == .https ? NWProtocolTLS.Options() : nil)
            proxy.allowFailover = false
            if !username.isEmpty || !password.isEmpty { proxy.applyCredential(username: username, password: password) }
            config.proxyConfigurations = [proxy]
        } else {
            config.connectionProxyDictionary = [:]
        }
        let session = URLSession(configuration: config, delegate: ProbeRedirectPolicy(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        var request = URLRequest(url: url, timeoutInterval: timeout)
        request.httpMethod = lookup ? "GET" : "HEAD"
        request.setValue("YTray/1.0", forHTTPHeaderField: "User-Agent")
        let (bytes, response) = try await session.bytes(for: request)
        guard let response = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        var body = Data()
        if lookup && response.statusCode == 200 {
            for try await byte in bytes {
                guard body.count < 65_536 else { throw URLError(.dataLengthExceedsMaximum) }
                body.append(byte)
            }
        }
        return (response.statusCode, body)
    }

    static func exitInfo(server: String, username: String, password: String) async throws -> String {
        let endpoint = server.isEmpty ? nil : try HTTPProxyAddress.split(server)
        let (status, data) = try await request(normalizeTarget("https://api.ip.sb/geoip"), endpoint: endpoint,
                                               username: username, password: password, timeout: defaultTimeout, lookup: true)
        guard status == 200 else { throw URLError(.badServerResponse) }
        return try parseExit(data)
    }

    static func parseExit(_ data: Data) throws -> String {
        guard let object = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let ip = object["ip"] as? String, IPv4Address(ip) != nil || IPv6Address(ip) != nil else {
            throw URLError(.cannotParseResponse)
        }
        var parts = [ip]
        for key in ["country", "region", "city", "isp"] {
            if let value = object[key] as? String, !value.isEmpty, !parts.contains(value) { parts.append(value) }
        }
        return parts.joined(separator: " · ")
    }

    static func check(endpoint: ProxyEndpoint, username: String, password: String,
                      target: URL? = nil, timeout: TimeInterval = defaultTimeout) async -> ProxyCheckResult {
        do {
            guard let defaultTarget = defaultTargetStrings.first else { throw URLError(.badURL) }
            let destination = try target ?? normalizeTarget(defaultTarget)
            let detail = await probe(endpoint: endpoint, username: username, password: password,
                                     target: destination, timeout: timeout, requestTarget: false)
            return detail.tunnel ?? ProxyCheckResult(isSuccess: false, message: detail.message)
        } catch { return ProxyCheckResult(isSuccess: false, message: error.localizedDescription) }
    }

    static func probe(endpoint: ProxyEndpoint, username: String, password: String, target: URL,
                      timeout: TimeInterval, requestTarget: Bool) async -> ProxyCheckDetail {
        let started = ContinuousClock.now
        guard let number = UInt16(exactly: endpoint.port), number > 0, let port = NWEndpoint.Port(rawValue: number) else {
            return ProxyCheckDetail(target: target.absoluteString, isSuccess: false,
                                    message: "端口必须在 1–65535 之间", elapsedMilliseconds: 0)
        }
        let context = TunnelHandshake(target: target, username: username, password: password,
                                      secureTarget: requestTarget && target.scheme == "https", started: started)
        let parameters: NWParameters = endpoint.scheme == .https ? .tls : .tcp
        let options = NWProtocolFramer.Options(definition: ConnectFramer.definition)
        options["handshake"] = context
        parameters.defaultProtocolStack.applicationProtocols.insert(options, at: 0)
        let connection = NWConnection(host: NWEndpoint.Host(endpoint.host), port: port, using: parameters)
        return await withCheckedContinuation { continuation in
            let completion = ProxyCheckCompletion { status, message, requestStart in
                connection.stateUpdateHandler = nil
                connection.cancel()
                let tunnel = context.result
                let success = requestTarget ? status.map { (200..<400).contains($0) } ?? false : tunnel?.isSuccess == true
                var tls: Int?
                if context.secureTarget, let handshake = context.establishedAt, let requestStart {
                    tls = milliseconds(since: handshake, until: requestStart)
                }
                continuation.resume(returning: ProxyCheckDetail(
                    target: target.absoluteString, isSuccess: success,
                    message: tunnel?.isSuccess == false ? (tunnel?.message ?? message) : message,
                    elapsedMilliseconds: milliseconds(since: started), tunnel: tunnel, targetStatus: status,
                    targetMS: requestStart.map { milliseconds(since: $0) }, targetTLSMS: tls))
            }
            connection.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    if requestTarget {
                        sendHead(connection, target: target, completion: completion)
                    } else {
                        completion.finish(nil, context.result?.message ?? "未收到代理响应")
                    }
                case .waiting(let error), .failed(let error):
                    completion.finish(nil, "连接失败 · \(friendly(error))")
                default: break
                }
            }
            connection.start(queue: queue)
            queue.asyncAfter(deadline: .now() + timeout) {
                completion.finish(nil, "检测超时 · 请检查 Host、端口或代理服务")
            }
        }
    }

    private static func sendHead(_ connection: NWConnection, target: URL, completion: ProxyCheckCompletion) {
        let components = URLComponents(url: target, resolvingAgainstBaseURL: false)
        var path = components?.percentEncodedPath ?? ""
        if path.isEmpty { path = "/" }
        if let query = components?.percentEncodedQuery { path += "?" + query }
        let host = authorityHost(target) + (target.port.map { ":\($0)" } ?? "")
        let request = "HEAD \(path) HTTP/1.1\r\nHost: \(host)\r\nUser-Agent: YTray/1.0\r\nConnection: close\r\n\r\n"
        let start = ContinuousClock.now
        connection.send(content: Data(request.utf8), completion: .contentProcessed { error in
            if let error { completion.finish(nil, friendly(error), start); return }
            readStatus(connection, data: Data(), start: start, completion: completion)
        })
    }

    private static func readStatus(_ connection: NWConnection, data: Data, start: ContinuousClock.Instant,
                                   completion: ProxyCheckCompletion) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 8192 - data.count) { part, _, complete, error in
            var bytes = data
            if let part { bytes.append(part) }
            if bytes.contains(10) {
                guard let status = statusCode(bytes) else {
                    completion.finish(nil, "目标响应无效", start)
                    return
                }
                completion.finish(status, "目标 HTTP \(status)", start)
            } else if complete || error != nil || bytes.count >= 8192 {
                completion.finish(nil, "未收到完整的目标响应", start)
            } else {
                readStatus(connection, data: bytes, start: start, completion: completion)
            }
        }
    }

    private static func statusCode(_ data: Data) -> Int? {
        // Strip CR and LF before splitting. The reason phrase may be absent.
        let line = data.prefix { $0 != 13 && $0 != 10 }
        let fields = String(decoding: line, as: UTF8.self).split(separator: " ", maxSplits: 2)
        guard fields.count >= 2, fields[0].hasPrefix("HTTP/"), fields[1].utf8.count == 3,
              let code = Int(fields[1]), (100...599).contains(code) else { return nil }
        return code
    }

    static func interpretResponse(_ data: Data, usedCredentials: Bool) -> ProxyCheckResult {
        guard let status = statusCode(data) else {
            return ProxyCheckResult(isSuccess: false, message: "代理返回了无法识别的状态", sentCredentials: usedCredentials)
        }
        let success = (200..<300).contains(status)
        let message: String
        if success {
            message = usedCredentials ? "检测成功 · 代理和认证可用" : "检测成功 · 代理可用"
        } else if status == 407 {
            message = usedCredentials ? "认证失败 · 请检查用户名和密码" : "代理需要认证 · 请开启认证并填写用户名和密码"
        } else {
            message = "代理响应异常 · HTTP \(status)"
        }
        return ProxyCheckResult(isSuccess: success, message: message, connectStatus: status, sentCredentials: usedCredentials)
    }

    private static func authorityHost(_ target: URL) -> String {
        let host = (target.host ?? "").trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        return host.contains(":") ? "[\(host)]" : host
    }

    static func probeRequest(target: URL, username: String, password: String) -> Data {
        let port = target.port ?? (target.scheme?.lowercased() == "http" ? 80 : 443)
        let authority = "\(authorityHost(target)):\(port)"
        var lines = [
            "CONNECT \(authority) HTTP/1.1",
            "Host: \(authority)",
            "Proxy-Connection: keep-alive",
        ]
        if !username.isEmpty || !password.isEmpty {
            let token = Data("\(username):\(password)".utf8).base64EncodedString()
            lines.append("Proxy-Authorization: Basic \(token)")
        }
        return Data((lines.joined(separator: "\r\n") + "\r\n\r\n").utf8)
    }

    private static func friendly(_ error: NWError) -> String {
        switch error {
        case .posix(let code): return POSIXError(code).localizedDescription
        case .dns(let code): return "DNS 错误 \(code)"
        case .tls(let code): return "TLS 错误 \(code)"
        @unknown default: return error.localizedDescription
        }
    }
}

private final class ProbeRedirectPolicy: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

private struct IndexedProxyCheckDetail: Sendable {
    var index: Int
    var detail: ProxyCheckDetail
}

private final class TunnelHandshake: @unchecked Sendable {
    let target: URL
    let request: Data
    let sentCredentials: Bool
    let secureTarget: Bool
    let started: ContinuousClock.Instant
    private let lock = NSLock()
    private var response: ProxyCheckResult?
    private var established: ContinuousClock.Instant?
    var establishedAt: ContinuousClock.Instant? { lock.withLock { established } }
    var result: ProxyCheckResult? { lock.withLock { response } }

    init(target: URL, username: String, password: String, secureTarget: Bool, started: ContinuousClock.Instant) {
        self.target = target
        self.secureTarget = secureTarget
        self.started = started
        sentCredentials = !username.isEmpty || !password.isEmpty
        request = ProxyConnectivityChecker.probeRequest(target: target, username: username, password: password)
    }

    func received(_ data: Data, connectStarted: ContinuousClock.Instant) -> Bool {
        var value = ProxyConnectivityChecker.interpretResponse(data, usedCredentials: sentCredentials)
        let now = ContinuousClock.now
        value.connectMS = ProxyConnectivityChecker.milliseconds(since: connectStarted, until: now)
        value.connectionMS = ProxyConnectivityChecker.milliseconds(since: started, until: connectStarted)
        lock.withLock {
            response = value
            if value.isSuccess { established = now }
        }
        return value.isSuccess
    }
}

// The lower layer connects to the proxy (including its TLS if required). After CONNECT,
// pass the same stream to the destination's TLS layer and finally to the HTTP probe.
private final class ConnectFramer: NWProtocolFramerImplementation {
    static let label = "YTray HTTP CONNECT"
    static let definition = NWProtocolFramer.Definition(implementation: ConnectFramer.self)
    private var context: TunnelHandshake?
    private var started = ContinuousClock.now
    private var buffer = Data()
    private let delimiter = Data("\r\n\r\n".utf8)

    init(framer: NWProtocolFramer.Instance) {
        context = framer.options["handshake"] as? TunnelHandshake
    }

    func start(framer: NWProtocolFramer.Instance) -> NWProtocolFramer.StartResult {
        guard let context else {
            framer.markFailed(error: .posix(.EINVAL))
            return .willMarkReady
        }
        started = .now
        framer.writeOutput(data: context.request)
        return .willMarkReady
    }

    func handleInput(framer: NWProtocolFramer.Instance) -> Int {
        guard let context else { return 0 }
        var complete = false
        var closed = false
        _ = framer.parseInput(minimumIncompleteLength: 1, maximumLength: 16384 - buffer.count) { bytes, eof in
            closed = eof
            guard let bytes else { return 0 }
            let before = self.buffer.count
            self.buffer.append(contentsOf: bytes)
            if let end = self.buffer.range(of: self.delimiter)?.upperBound {
                self.buffer.count = end
                complete = true
                return end - before
            }
            return bytes.count
        }
        guard complete else {
            if !closed && buffer.count < 16384 { return 1 }
            framer.markFailed(error: .posix(.EPROTO))
            return 0
        }
        guard context.received(buffer, connectStarted: started) else {
            framer.markFailed(error: .posix(.ECONNREFUSED))
            return 0
        }
        if context.secureTarget {
            guard let host = context.target.host else {
                framer.markFailed(error: .posix(.EINVAL))
                return 0
            }
            let tls = NWProtocolTLS.Options()
            let name = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
            name.withCString { sec_protocol_options_set_tls_server_name(tls.securityProtocolOptions, $0) }
            do { try framer.prependApplicationProtocol(options: tls) }
            catch {
                framer.markFailed(error: .posix(.EPROTO))
                return 0
            }
        }
        framer.passThroughInput()
        framer.passThroughOutput()
        framer.markReady()
        return 0
    }

    func handleOutput(framer: NWProtocolFramer.Instance, message: NWProtocolFramer.Message,
                      messageLength: Int, isComplete: Bool) {
        do { try framer.writeOutputNoCopy(length: messageLength) }
        catch { framer.markFailed(error: .posix(.EIO)) }
    }

    func wakeup(framer: NWProtocolFramer.Instance) {}
    func stop(framer: NWProtocolFramer.Instance) -> Bool { true }
    func cleanup(framer: NWProtocolFramer.Instance) { context = nil }
}

private final class ProxyCheckCompletion: @unchecked Sendable {
    typealias Handler = (Int?, String, ContinuousClock.Instant?) -> Void
    private let lock = NSLock()
    private var handler: Handler?

    init(handler: @escaping Handler) { self.handler = handler }

    func finish(_ status: Int?, _ message: String, _ started: ContinuousClock.Instant? = nil) {
        let callback = lock.withLock {
            defer { handler = nil }
            return handler
        }
        callback?(status, message, started)
    }
}
