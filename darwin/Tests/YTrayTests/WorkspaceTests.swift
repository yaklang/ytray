import XCTest
import SwiftUI
@testable import YTray

final class WorkspaceTests: XCTestCase {
    func testIdentityOverviewKeepsPreviewBesideDetailsAtDefaultWindowSize() {
        // Both scrollbar styles, plus the full-width inspector opened from the compact list.
        let layout = IdentityOverviewLayout()
        for width: CGFloat in [682, 667, 609] {
            let frames = layout.frames(width: width) { index, _ in index == 0 ? 286 : 304 }
            let preview = frames[0], info = frames[1]
            XCTAssertEqual(preview.minY, info.minY)
            XCTAssertEqual(preview.maxY, info.maxY)
            XCTAssertEqual(preview.height, 304)
            XCTAssertEqual(preview.maxX + 12, info.minX)
            XCTAssertEqual(info.maxX, width)
            XCTAssertEqual(preview.width / (info.width + 12), 1.15, accuracy: 0.01)
        }
    }

    func testIdentityOverviewStacksOnlyWhenTheInspectorIsTooNarrow() {
        let frames = IdentityOverviewLayout().frames(width: 460) { index, width in
            XCTAssertEqual(width, 460)
            return index == 0 ? 310 : 304
        }
        XCTAssertEqual(frames[0], CGRect(x: 0, y: 0, width: 460, height: 310))
        XCTAssertEqual(frames[1], CGRect(x: 0, y: 322, width: 460, height: 304))
    }

    func testWorkspacePanesUseAvailableSpaceAfterNavigationAndHeader() {
        let preferred = CGSize(width: 1060, height: 752)
        let compact = CGSize(width: 660, height: 548)
        for layout in [WorkspaceLayout.network, .plugins, .mcp] {
            XCTAssertTrue(layout.usesColumns(in: preferred))
            XCTAssertFalse(layout.usesColumns(in: compact))
            XCTAssertFalse(layout.usesColumns(in: CGSize(width: compact.width, height: preferred.height)))
        }
        let short = CGSize(width: preferred.width, height: compact.height)
        XCTAssertTrue(WorkspaceLayout.plugins.usesColumns(in: short))
        XCTAssertTrue(WorkspaceLayout.network.usesColumns(in: short))
        XCTAssertFalse(WorkspaceLayout.mcp.usesColumns(in: short))
    }

    @MainActor
    func testManagerSegmentsKeepIntrinsicWidthAndFitNarrowToolbars() {
        let segments = ManagerSegments(title: "Mode", selection: .constant(0), options: [0, 1, 2]) {
            ["Direct", "Use proxy", "Ask each time"][$0]
        }
        let host = NSHostingController(rootView: segments)
        let normal = host.sizeThatFits(in: CGSize(width: 500, height: 60))
        let wide = host.sizeThatFits(in: CGSize(width: 900, height: 60))
        let narrow = host.sizeThatFits(in: CGSize(width: 140, height: 60))
        XCTAssertEqual(normal.width, wide.width, accuracy: 1)
        XCTAssertGreaterThan(normal.width, 140)
        XCTAssertLessThanOrEqual(narrow.width, 140)
        for size in [wide, normal, narrow] {
            XCTAssertEqual(size.height, ManagerMetrics.controlHeight, accuracy: 1)
        }
    }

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

    @MainActor
    func testIdentityNetworkIsIndependentOfTrayAndRespectsTemplate() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        addTeardownBlock { try FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        let first = ProxyPreset(server: "http://one.test:8001", remark: "One")
        let other = ProxyPreset(server: "https://two.test:8002", remark: "Two")
        store.saveProxyPreset(first, target: "")
        store.saveProxyPreset(other, target: "")
        store.setNewIdentityNetwork(.proxy, proxyID: first.id)
        store.selectProxyPreset(other)
        store.flushState()
        let reopened = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        defer { reopened.flushState() }
        XCTAssertEqual(reopened.currentProxyPreset?.id, other.id)
        let choice = LaunchNetwork(settings: reopened.settings, template: nil)
        XCTAssertEqual(choice, .proxy(first.id))
        XCTAssertEqual(choice.proxy(in: reopened.settings)?.server, first.server)
        var template = IdentityTemplate()
        template.network = .direct
        XCTAssertEqual(LaunchNetwork(settings: reopened.settings, template: template), .direct)
        template.network = .saved
        template.proxyID = other.id
        XCTAssertEqual(LaunchNetwork(settings: reopened.settings, template: template), .proxy(other.id))
        reopened.removeProxyPreset(first.id)
        XCTAssertEqual(reopened.settings.newIdentityNetwork, .ask)
        XCTAssertNil(reopened.settings.newIdentityProxyID)
        XCTAssertNotNil(choice.issue(in: reopened.settings))
        XCTAssertNotNil(LaunchNetwork(settings: reopened.settings, template: nil).issue(in: reopened.settings))
        reopened.setNewIdentityNetwork(.direct)
        XCTAssertEqual(LaunchNetwork(settings: reopened.settings, template: nil), .direct)
    }

    @MainActor
    func testExistingProxyChoiceKeepsItsIDWhenRecentProxiesRotate() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        addTeardownBlock { try FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        let original = ProxyPreset(server: "http://one.test:8001", remark: "")
        store.settings.recentProxyPresets = [original]
        store.settings.newIdentityNetwork = .proxy
        store.selectProxyPreset(original)
        store.flushState()
        let restored = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        defer { restored.flushState() }
        XCTAssertEqual(restored.settings.newIdentityProxyID, original.id)
        for port in 8100...8106 {
            restored.settings.rememberProxy(ProxyPreset(server: "http://other.test:\(port)", remark: ""), templates: [])
        }
        XCTAssertEqual(restored.settings.newIdentityProxy?.id, original.id)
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
