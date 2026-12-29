import Foundation

struct BrowserDevToolsError: LocalizedError {
    let code: Int
    let message: String
    var errorDescription: String? { message }
    var isUnavailable: Bool {
        code == -32601 || message.lowercased().hasPrefix("method not available")
    }
}

/// Extension commands must go to the browser target, not a page WebSocket.
enum BrowserDevTools {
    static func socketURL(debugPort: Int) async throws -> URL {
        let session = CDPWebSocket.localSession()
        defer { session.invalidateAndCancel() }
        guard (1...65_535).contains(debugPort),
              let endpoint = URL(string: "http://127.0.0.1:\(debugPort)/json/version") else {
            throw URLError(.badURL)
        }
        let (data, response) = try await session.data(from: endpoint)
        guard (response as? HTTPURLResponse)?.statusCode == 200,
              let object = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let address = object["webSocketDebuggerUrl"] as? String else {
            throw URLError(.badServerResponse)
        }
        return try validatedSocketURL(address, debugPort: debugPort)
    }

    static func validatedSocketURL(_ address: String, debugPort: Int) throws -> URL {
        guard let url = URL(string: address), url.scheme == "ws", url.host == "127.0.0.1",
              url.port == debugPort, url.user == nil, url.password == nil,
              url.path.hasPrefix("/devtools/browser/"), url.path != "/devtools/browser/" else {
            throw ExtensionLoadingError(message: "浏览器返回了无效的本地调试地址")
        }
        return url
    }

    static func send(socketURL: URL, method: String, parameters: [String: Any] = [:]) async throws -> [String: Any] {
        try Task.checkCancellation()
        let request = try JSONSerialization.data(withJSONObject: ["id": 1, "method": method, "params": parameters])
        let messages = try await CDPWebSocket.exchange(url: socketURL, message: request)
        try Task.checkCancellation()
        for data in messages {
            guard let reply = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  reply["id"] as? Int == 1 else { continue }
            if let error = reply["error"] as? [String: Any] {
                throw BrowserDevToolsError(code: error["code"] as? Int ?? 0,
                                          message: error["message"] as? String ?? "扩展接口返回错误")
            }
            guard let result = reply["result"] as? [String: Any] else { break }
            return result
        }
        throw ExtensionLoadingError(message: "浏览器没有返回扩展操作结果")
    }
}

extension BrowserDevTools {
    struct Target: Codable, Equatable {
        let id: String?
        let type: String
        let title: String?
        let url: String?
        let webSocketDebuggerUrl: String?
    }

    struct PageState: Equatable {
        let title: String
        let url: String
    }

    static func currentPageTitle(debugPort: Int, attempts: Int = 1) async -> String? {
        await currentPageState(debugPort: debugPort, attempts: attempts)?.title
    }

    static func currentPageState(debugPort: Int, attempts: Int = 1) async -> PageState? {
        for attempt in 0..<max(attempts, 1) {
            do {
                let targets = try await pageTargets(debugPort: debugPort)
                if let visible = await visiblePage(in: targets)?.state { return visible }
                if let target = targets.first(where: { $0.type == "page" }) {
                    let title = (target.title ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    let url = (target.url ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    if !title.isEmpty || !url.isEmpty { return PageState(title: title, url: url) }
                }
            } catch {
                if Task.isCancelled { return nil }
                if attempt + 1 >= attempts { DiagnosticLog.error("cdp.page", error) }
            }
            if attempt + 1 < attempts {
                do { try await Task.sleep(nanoseconds: 150_000_000) } catch { return nil }
            }
        }
        return nil
    }

    static func waitUntilReady(debugPort: Int, attempts: Int = 60) async -> Bool {
        for attempt in 0..<max(attempts, 1) {
            do {
                _ = try await pageTargets(debugPort: debugPort, timeout: 1)
                return true
            } catch {
                if Task.isCancelled { return false }
                if attempt + 1 >= attempts { DiagnosticLog.error("cdp.ready", error); return false }
                do { try await Task.sleep(nanoseconds: 250_000_000) } catch { return false }
            }
        }
        return false
    }

    static func navigate(debugPort: Int, to url: String) async throws {
        guard let parsedURL = URL(string: url), parsedURL.scheme != nil else {
            throw YTrayError.invalidURL(url)
        }
        let targets = try await pageTargets(debugPort: debugPort, timeout: 3)
        let target = await visiblePage(in: targets)?.target
            ?? targets.first(where: { $0.type == "page" && $0.webSocketDebuggerUrl != nil })
        guard let value = target?.webSocketDebuggerUrl, let socketURL = URL(string: value) else {
            throw YTrayError.launchFailed("找不到可恢复的浏览器标签页")
        }
        let command: [String: Any] = [
            "id": 1,
            "method": "Page.navigate",
            "params": ["url": parsedURL.absoluteString],
        ]
        let requestData = try JSONSerialization.data(withJSONObject: command)
        let messages = try await CDPWebSocket.exchange(url: socketURL, message: requestData)
        for data in messages {
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (json["id"] as? Int) == 1 else { continue }
            if let error = json["error"] as? [String: Any] {
                throw YTrayError.launchFailed(error["message"] as? String ?? "恢复页面失败")
            }
            return
        }
        throw YTrayError.launchFailed("浏览器没有确认恢复页面")
    }

    static func targets(debugPort: Int) async throws -> [Target] {
        try await pageTargets(debugPort: debugPort)
    }

    static func versionInfo(debugPort: Int) async throws -> [String: Any] {
        try await fetchJSONObject(debugPort: debugPort, path: "/json/version")
    }

    static func evaluateJavaScript(debugPort: Int, expression: String) async throws -> [String: Any] {
        let targets = try await pageTargets(debugPort: debugPort)
        let target = await visiblePage(in: targets)?.target
            ?? targets.first(where: { $0.type == "page" && $0.webSocketDebuggerUrl != nil })
        guard let value = target?.webSocketDebuggerUrl, let socketURL = URL(string: value) else {
            throw YTrayError.launchFailed("找不到可执行 JavaScript 的浏览器标签页")
        }
        return try await evaluate(socketURL: socketURL, expression: expression, userGesture: true)
    }

    static func readEnvironment(debugPort: Int) async throws -> ObservedEnvironment {
        let pages = try await pageTargets(debugPort: debugPort, timeout: 3).filter { $0.type == "page" }
        guard let page = await visiblePage(in: pages)?.target ?? (pages.count == 1 ? pages.first : nil),
              let address = page.webSocketDebuggerUrl, let socketURL = URL(string: address),
              socketURL.port == debugPort, socketURL.path.hasPrefix("/devtools/page/") else {
            throw YTrayError.launchFailed("请在浏览器前台打开要校验的标签页。")
        }
        let response = try await evaluate(socketURL: socketURL, expression: ObservedEnvironment.expression, userGesture: false)
        guard let result = response["result"] as? [String: Any], let values = result["value"] as? [String: Any] else {
            throw YTrayError.launchFailed("当前标签页没有返回环境值，请切换到普通网页后重试。")
        }
        var observed = try JSONDecoder().decode(ObservedEnvironment.self, from: JSONSerialization.data(withJSONObject: values))
        guard let id = page.id else { throw URLError(.badServerResponse) }
        let url = try await BrowserDevTools.socketURL(debugPort: debugPort)
        let window = try await send(socketURL: url, method: "Browser.getWindowForTarget", parameters: ["targetId": id])
        guard let bounds = window["bounds"] as? [String: Any], let w = bounds["width"] as? Int,
              let h = bounds["height"] as? Int else { throw URLError(.badServerResponse) }
        observed.window = "\(w)×\(h)"
        return observed
    }

    private static func evaluate(socketURL: URL, expression: String, userGesture: Bool) async throws -> [String: Any] {
        let command: [String: Any] = [
            "id": 1,
            "method": "Runtime.evaluate",
            "params": [
                "expression": expression,
                "awaitPromise": true,
                "returnByValue": true,
                "userGesture": userGesture,
            ],
        ]
        let requestData = try JSONSerialization.data(withJSONObject: command)
        let messages = try await CDPWebSocket.exchange(url: socketURL, message: requestData)
        for data in messages {
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (json["id"] as? Int) == 1 else { continue }
            if let error = json["error"] as? [String: Any] {
                throw YTrayError.launchFailed(error["message"] as? String ?? "CDP 返回错误")
            }
            guard let result = json["result"] as? [String: Any] else {
                throw YTrayError.launchFailed("CDP 没有返回 JavaScript 执行结果")
            }
            return result
        }
        throw YTrayError.launchFailed("等待 CDP JavaScript 响应超时")
    }

    static func pageContent(
        debugPort: Int,
        maximumCharacters: Int,
        includeHTML: Bool
    ) async throws -> [String: Any] {
        let limit = min(max(maximumCharacters, 1_000), 200_000)
        let expression = """
        (() => {
          const limit = \(limit);
          const text = document.body?.innerText ?? '';
          const html = \(includeHTML ? "document.documentElement?.outerHTML ?? ''" : "''");
          return {
            title: document.title,
            url: location.href,
            text: text.slice(0, limit),
            text_truncated: text.length > limit,
            html: \(includeHTML ? "html.slice(0, limit)" : "null"),
            html_truncated: \(includeHTML ? "html.length > limit" : "false")
          };
        })()
        """
        let response = try await evaluateJavaScript(debugPort: debugPort, expression: expression)
        if let exception = response["exceptionDetails"] as? [String: Any] {
            let text = exception["text"] as? String ?? "页面内容读取失败"
            throw YTrayError.launchFailed(text)
        }
        guard let remoteObject = response["result"] as? [String: Any],
              let value = remoteObject["value"] as? [String: Any] else {
            throw YTrayError.launchFailed("页面没有返回可读取的内容")
        }
        return value
    }

    static func visiblePage(in targets: [Target]) async -> (target: Target, state: PageState)? {
        for target in targets where target.type == "page" {
            guard let value = target.webSocketDebuggerUrl,
                  let socketURL = URL(string: value) else { continue }
            do {
                if let state = try await evaluateVisiblePageState(socketURL: socketURL) { return (target, state) }
            } catch {
                if Task.isCancelled { return nil }
                DiagnosticLog.error("cdp.visibility", error)
            }
        }
        return nil
    }

    private static func evaluateVisiblePageState(socketURL: URL) async throws -> PageState? {
        let command: [String: Any] = [
            "id": 1,
            "method": "Runtime.evaluate",
            "params": [
                "expression": "document.visibilityState === 'visible' ? JSON.stringify({title: document.title, url: location.href}) : ''",
                "returnByValue": true,
            ],
        ]
        let requestData = try JSONSerialization.data(withJSONObject: command)
        let messages = try await CDPWebSocket.exchange(url: socketURL, message: requestData)
        for data in messages {
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (json["id"] as? Int) == 1,
                  let result = json["result"] as? [String: Any],
                  let remoteObject = result["result"] as? [String: Any],
                  let value = remoteObject["value"] as? String else { continue }
            guard !value.isEmpty,
                  let data = value.data(using: .utf8),
                  let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                return nil
            }
            return PageState(
                title: (object["title"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines),
                url: (object["url"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            )
        }
        return nil
    }

    static func activate(debugPort: Int, targetID: String) async throws {
        guard (1...65535).contains(debugPort), !targetID.isEmpty,
              targetID.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }),
              let url = URL(string: "http://127.0.0.1:\(debugPort)/json/activate/\(targetID)") else { throw URLError(.badURL) }
        let (_, response) = try await CDPWebSocket.fetch(URLRequest(url: url, timeoutInterval: 2))
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw URLError(.resourceUnavailable) }
    }

    static func pageTargets(debugPort: Int, timeout: TimeInterval = 0.8) async throws -> [Target] {
        guard (1...65_535).contains(debugPort),
              let endpoint = URL(string: "http://127.0.0.1:\(debugPort)/json/list") else {
            throw URLError(.badURL)
        }
        var request = URLRequest(url: endpoint)
        request.timeoutInterval = timeout
        let (data, response) = try await CDPWebSocket.fetch(request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else {
            throw URLError(.badServerResponse)
        }
        let targets = try JSONDecoder().decode([Target].self, from: data)
        for target in targets where target.type == "page" {
            if let address = target.webSocketDebuggerUrl {
                guard let url = URL(string: address), url.port == debugPort, url.path.hasPrefix("/devtools/page/"),
                      CDPWebSocket.isLocalEndpoint(url) else { throw URLError(.badURL) }
            }
        }
        return targets
    }

    private static func fetchJSONObject(debugPort: Int, path: String) async throws -> [String: Any] {
        guard (1...65_535).contains(debugPort), path.hasPrefix("/"),
              let endpoint = URL(string: "http://127.0.0.1:\(debugPort)\(path)") else {
            throw URLError(.badURL)
        }
        var request = URLRequest(url: endpoint)
        request.timeoutInterval = 0.8
        let (data, response) = try await CDPWebSocket.fetch(request)
        guard (response as? HTTPURLResponse)?.statusCode == 200,
              let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw URLError(.badServerResponse)
        }
        return object
    }
}
