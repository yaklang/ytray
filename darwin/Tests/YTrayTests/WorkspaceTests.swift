import XCTest
import SwiftUI
@testable import YTray

final class WorkspaceTests: XCTestCase {
    @MainActor
    func testEnvironmentResolutionRejectsConflictsAndDoesNotExposeFlags() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        defer { store.flushState() }
        addTeardownBlock { try FileManager.default.removeItem(at: directory) }
        let runtime = BrowserRuntime(name: "Local", version: "1", architecture: "arm64", executablePath: "/app", source: .local)
        store.runtimes = [runtime]
        var template = IdentityTemplate()
        template.runtimeID = runtime.id
        template.network = .direct
        template.name = "Work"
        template.homeURL = "https://example.org"
        store.saveTemplate(template)
        let id = template.id.uuidString
        let config = try store.automationConfiguration(environmentID: id, runtimeID: nil, useProxy: false)
        XCTAssertEqual(config.environment?.templateID, template.id)
        XCTAssertEqual(config.defaultRuntimeID, runtime.id)
        XCTAssertEqual(config.homeURL, template.homeURL)
        XCTAssertTrue(config.proxyServer.isEmpty)
        XCTAssertEqual(store.environmentSummaries.first?["environment_id"] as? String, id)
        XCTAssertNil(store.environmentSummaries.first?["additionalFlags"])
        XCTAssertThrowsError(try store.automationConfiguration(environmentID: id, runtimeID: nil, useProxy: true))
        XCTAssertThrowsError(try store.automationConfiguration(environmentID: id, runtimeID: UUID().uuidString, useProxy: false))
        store.removeTemplate(template)
        XCTAssertThrowsError(try store.automationConfiguration(environmentID: id, runtimeID: nil, useProxy: false))
    }

    @MainActor
    func testUndoAndDeferredStateSurvivePageChanges() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        addTeardownBlock { try FileManager.default.removeItem(at: directory) }
        let plugin = BrowserPlugin(name: "Test", version: "1", path: directory.path, manifestVersion: 3)
        store.plugins = [plugin]
        store.setPluginOption(plugin, pin: true, enabled: true)
        XCTAssertEqual(store.pluginUndo[plugin.id], plugin)
        store.undoPluginOptions()
        XCTAssertEqual(store.plugins.first, plugin)
        for _ in 0..<12 { store.recordProxyCheck(false) }
        store.flushState()
        let restored = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        XCTAssertEqual(restored.activities.count, 12)
    }

    func testMissingAndMalformedPermissionsDifferFromEmptyDeclarations() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        addTeardownBlock { try FileManager.default.removeItem(at: root) }
        let manifest = root.appendingPathComponent("manifest.json")
        XCTAssertThrowsError(try PluginPermissions.read(root))
        try Data("{".utf8).write(to: manifest)
        XCTAssertThrowsError(try PluginPermissions.read(root))
        try Data("{}".utf8).write(to: manifest)
        XCTAssertEqual(try PluginPermissions.read(root), [])
        try Data(#"{"permissions":["cookies","tabs"],"optional_permissions":["tabs"]}"#.utf8).write(to: manifest)
        XCTAssertEqual(try PluginPermissions.read(root), ["cookies", "tabs"])
    }

    @MainActor
    func testSidebarKeysAreUnique() {
        let keys = ManagerSection.allCases.compactMap { $0.shortcut?.key.character }
        XCTAssertEqual(Set(keys).count, keys.count)
    }
}
