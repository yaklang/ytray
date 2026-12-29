import Foundation

private final class LocalDebugSessionDelegate: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

final class CDPWebSocket {
    private let session: URLSession
    private let task: URLSessionWebSocketTask

    static func localSession() -> URLSession {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.connectionProxyDictionary = [:]
        configuration.timeoutIntervalForRequest = 3
        return URLSession(configuration: configuration, delegate: LocalDebugSessionDelegate(), delegateQueue: nil)
    }

    static func fetch(_ request: URLRequest) async throws -> (Data, URLResponse) {
        let session = localSession()
        defer { session.invalidateAndCancel() }
        return try await session.data(for: request)
    }

    static func isLocalEndpoint(_ url: URL) -> Bool {
        guard url.scheme == "ws", url.host == "127.0.0.1", url.user == nil, url.password == nil,
              let port = url.port, (1...65535).contains(port) else { return false }
        let parts = url.pathComponents
        return parts.count == 4 && parts[1] == "devtools" && ["browser", "page"].contains(parts[2])
            && !["", ".", "..", "/"].contains(parts[3])
    }

    init(url: URL) throws {
        guard Self.isLocalEndpoint(url) else { throw URLError(.badURL) }
        session = Self.localSession()
        task = session.webSocketTask(with: url)
        task.maximumMessageSize = 32 * 1024 * 1024
        task.resume()
    }

    func close() {
        task.cancel(with: .goingAway, reason: nil)
        session.invalidateAndCancel()
    }

    func startTimeout() -> DispatchWorkItem {
        let timeout = DispatchWorkItem { [weak self] in self?.close() }
        DispatchQueue.global().asyncAfter(deadline: .now() + 10, execute: timeout)
        return timeout
    }

    func send(_ data: Data) async throws {
        try await task.send(.string(String(decoding: data, as: UTF8.self)))
    }

    func receive() async throws -> Data {
        switch try await task.receive() {
        case .string(let text): return Data(text.utf8)
        case .data(let data): return data
        @unknown default: throw URLError(.cannotDecodeRawData)
        }
    }

    static func exchange(url: URL, message: Data) async throws -> [Data] {
        let socket = try CDPWebSocket(url: url)
        let timeout = socket.startTimeout()
        defer { timeout.cancel(); socket.close() }
        return try await withTaskCancellationHandler {
            try await socket.send(message)
            for _ in 0..<20 {
                let data = try await socket.receive()
                if let object = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                   object["id"] as? Int == 1 { return [data] }
            }
            throw URLError(.badServerResponse)
        } onCancel: { socket.close() }
    }
}
