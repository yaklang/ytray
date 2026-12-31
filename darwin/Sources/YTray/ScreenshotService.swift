import Foundation

enum ScreenshotService {
    static func capture(debugPort: Int, instanceID: UUID, outputDirectory: URL, targetID: String? = nil) async throws -> URL {
        try await capture(
            debugPort: debugPort,
            attempts: targetID == nil ? 20 : 2,
            targetID: targetID,
            outputURL: nil,
            outputDirectory: outputDirectory,
            instanceID: instanceID,
            format: "png",
            quality: nil
        )
    }

    static func captureThumbnail(debugPort: Int, instanceID: UUID, outputURL: URL) async throws -> URL {
        try await capture(
            debugPort: debugPort,
            attempts: 12,
            outputURL: outputURL,
            outputDirectory: outputURL.deletingLastPathComponent(),
            instanceID: instanceID,
            format: "jpeg",
            quality: 68
        )
    }

    private static func capture(
        debugPort: Int,
        attempts: Int,
        targetID: String? = nil,
        outputURL: URL?,
        outputDirectory: URL,
        instanceID: UUID,
        format: String,
        quality: Int?
    ) async throws -> URL {
        var lastError = "调试端口尚未就绪"
        for _ in 0..<attempts {
            do {
                let targets = try await BrowserDevTools.pageTargets(debugPort: debugPort)
                let target: BrowserDevTools.Target?
                if let targetID { target = targets.first { $0.type == "page" && $0.id == targetID } }
                else {
                    target = await BrowserDevTools.visiblePage(in: targets)?.target
                        ?? targets.first(where: { $0.type == "page" && $0.webSocketDebuggerUrl != nil })
                }
                guard let value = target?.webSocketDebuggerUrl,
                      let socketURL = URL(string: value) else {
                    throw YTrayError.screenshotFailed("没有可截图的页面")
                }
                return try await capture(
                    socketURL: socketURL,
                    instanceID: instanceID,
                    outputURL: outputURL,
                    outputDirectory: outputDirectory,
                    format: format,
                    quality: quality
                )
            } catch {
                lastError = error.localizedDescription
                try await Task.sleep(nanoseconds: 250_000_000)
            }
        }
        throw YTrayError.screenshotFailed(lastError)
    }

    private static func capture(
        socketURL: URL,
        instanceID: UUID,
        outputURL: URL?,
        outputDirectory: URL,
        format: String,
        quality: Int?
    ) async throws -> URL {
        var parameters: [String: Any] = [
            "format": format,
            "captureBeyondViewport": false,
            "fromSurface": true,
        ]
        if let quality { parameters["quality"] = quality }
        let command: [String: Any] = [
            "id": 1, "method": "Page.captureScreenshot",
            "params": parameters,
        ]
        let requestData = try JSONSerialization.data(withJSONObject: command)
        let messages = try await CDPWebSocket.exchange(url: socketURL, message: requestData)
        for data in messages {
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (json["id"] as? Int) == 1 else { continue }
            if let error = json["error"] as? [String: Any] {
                throw YTrayError.screenshotFailed(error["message"] as? String ?? "CDP 返回错误")
            }
            guard let result = json["result"] as? [String: Any],
                  let encoded = result["data"] as? String,
                  let image = Data(base64Encoded: encoded) else {
                throw YTrayError.screenshotFailed("CDP 没有返回图片")
            }
            let privateArtifact = outputURL != nil
            try FileManager.default.createDirectory(
                at: outputDirectory,
                withIntermediateDirectories: true,
                attributes: privateArtifact ? [.posixPermissions: 0o700] : nil
            )
            let url: URL
            if let outputURL {
                url = outputURL
            } else {
                let formatter = DateFormatter()
                formatter.dateFormat = "yyyyMMdd-HHmmss"
                url = outputDirectory.appendingPathComponent(
                    "\(formatter.string(from: Date()))-\(instanceID.uuidString.prefix(8)).\(format == "jpeg" ? "jpg" : format)"
                )
            }
            try image.write(to: url, options: .atomic)
            if privateArtifact {
                try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
            }
            return url
        }
        throw YTrayError.screenshotFailed("等待 CDP 截图响应超时")
    }
}
