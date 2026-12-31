import Foundation

struct ExtensionLoadingError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
}

enum BrowserExtensionService {
    static func legacyLoadingExpected(runtimeKind: BrowserKind?, version: String?) -> Bool {
        let major = version?.split(separator: ".").first.flatMap { Int($0) }
        // CfT 152 is our verified Extensions CDP baseline. Loading its unpacked
        // plugins after DevTools starts avoids Chromium's synchronous CLI error
        // dialog, which otherwise races startup and can block it indefinitely.
        // Preserve CLI compatibility for older/unknown CfT, Chromium and Edge.
        if runtimeKind == .chromeForTesting, let major, major >= 152 { return false }
        if let runtimeKind, BrowserLauncher.supportsCommandLineExtensions(runtimeKind: runtimeKind) { return true }
        guard let major else { return false }
        return major > 0 && major < 137
    }

    static func ensureLoaded(debugPort: Int, paths: [String], legacyLoadingExpected: Bool) async throws {
        guard !paths.isEmpty else { return }
        do {
            let socketURL = try await BrowserDevTools.socketURL(debugPort: debugPort)
            let deadline = Date().addingTimeInterval(25)
            try await ensureLoaded(paths: paths, legacyLoadingExpected: legacyLoadingExpected) { method, parameters in
                guard Date() < deadline else { throw URLError(.timedOut) }
                return try await BrowserDevTools.send(socketURL: socketURL, method: method, parameters: parameters)
            }
        } catch is CancellationError { throw CancellationError() }
        catch let error as ExtensionLoadingError { throw error }
        catch { throw ExtensionLoadingError(message: "无法完成插件加载验证：\(error.localizedDescription)") }
    }

    /// A command seam lets regression tests exercise old and new protocol versions.
    static func ensureLoaded(
        paths: [String], legacyLoadingExpected: Bool,
        send: (String, [String: Any]) async throws -> [String: Any]
    ) async throws {
        var seen = Set<String>()
        // Deduplicate aliases without conflating distinct paths on a
        // case-sensitive macOS volume.
        let selected = paths.map { URL(fileURLWithPath: $0).standardizedFileURL.path }
            .filter { seen.insert(normalizedPath($0)).inserted }
        guard !selected.isEmpty else { return }
        var installed: [[String: Any]]?
        do { installed = try extensionList(await send("Extensions.getExtensions", [:])) }
        catch let error as BrowserDevToolsError where error.isUnavailable { }

        for path in selected {
            try Task.checkCancellation()
            if installed?.contains(where: { matches($0, path: path) && $0["enabled"] as? Bool == true
                && validID($0["id"] as? String) }) == true { continue }
            do {
                let result = try await send("Extensions.loadUnpacked", ["path": path])
                guard let id = result["id"] as? String, validID(id) else {
                    throw ExtensionLoadingError(message: "加载接口没有返回有效插件 ID")
                }
                if installed != nil {
                    var enabled = false
                    for attempt in 0..<5 {
                        installed = try extensionList(await send("Extensions.getExtensions", [:]))
                        enabled = installed?.contains(where: { $0["id"] as? String == id
                            && matches($0, path: path) && $0["enabled"] as? Bool == true }) == true
                        if enabled { break }
                        if attempt < 4 { try await Task.sleep(nanoseconds: 100_000_000) }
                    }
                    guard enabled else { throw ExtensionLoadingError(message: "浏览器未确认插件已启用") }
                }
                DiagnosticLog.info("extension.load", "CDP loaded extension=\(id)")
            } catch let error as BrowserDevToolsError where error.isUnavailable && installed == nil {
                if legacyLoadingExpected {
                    DiagnosticLog.info("extension.load", "CDP unavailable; retaining supported legacy command-line loading")
                    return
                }
                throw ExtensionLoadingError(message: "当前浏览器不支持插件加载验证，请升级浏览器或更换运行时；插件未确认加载，已停止启动。")
            } catch is CancellationError { throw CancellationError() }
            catch {
                throw ExtensionLoadingError(message: "插件加载失败（\(URL(fileURLWithPath: path).lastPathComponent)）：\(error.localizedDescription)")
            }
        }
    }

    private static func extensionList(_ result: [String: Any]) throws -> [[String: Any]] {
        guard let list = result["extensions"] as? [[String: Any]] else {
            throw ExtensionLoadingError(message: "浏览器返回了无效的插件列表")
        }
        return list
    }

    static func normalizedPath(_ path: String) -> String {
        ExtensionInstaller.canonicalExtensionPath(path)
    }

    private static func matches(_ item: [String: Any], path: String) -> Bool {
        guard let actual = item["path"] as? String, !actual.isEmpty else { return false }
        // macOS also supports case-sensitive volumes; never lowercase paths.
        return normalizedPath(actual) == normalizedPath(path)
    }

    private static func validID(_ id: String?) -> Bool {
        guard let id, id.utf8.count == 32 else { return false }
        return id.utf8.allSatisfy { (97...112).contains($0) }
    }
}
