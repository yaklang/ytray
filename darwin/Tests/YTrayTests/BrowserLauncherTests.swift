import XCTest
import Network
@testable import YTray

final class BrowserLauncherTests: XCTestCase {
    func testBundledPluginOnlyInstallsWhenMissingOrStrictlyNewer() {
        XCTAssertTrue(ExtensionInstaller.shouldInstallBundledVersion("0.2.2", installedVersion: nil))
        XCTAssertTrue(ExtensionInstaller.shouldInstallBundledVersion("0.2.2", installedVersion: ""))
        XCTAssertTrue(ExtensionInstaller.shouldInstallBundledVersion("0.2.10", installedVersion: "0.2.2"))
        XCTAssertFalse(ExtensionInstaller.shouldInstallBundledVersion("0.2.2", installedVersion: "0.2.2"))
        XCTAssertFalse(ExtensionInstaller.shouldInstallBundledVersion("0.2.2", installedVersion: "0.2.10"))
        XCTAssertFalse(ExtensionInstaller.shouldInstallBundledVersion(nil, installedVersion: "0.2.2"))
        XCTAssertTrue(ExtensionInstaller.shouldInstallBundledVersion(
            "0.2.2", installedVersion: "0.2.2", allowSameVersion: true
        ))
        XCTAssertFalse(ExtensionInstaller.shouldInstallBundledVersion(
            "0.2.2", installedVersion: "0.2.10", allowSameVersion: true
        ))
    }

    @MainActor
    func testLaunchAtLoginDefaultsOnOnceAndCanBeDisabled() throws {
        let suite = "io.yaklang.ytray.tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let backend = TestLaunchAtLoginBackend()
        let manager = LaunchAtLoginManager(
            backend: backend,
            defaults: defaults,
            packagedApplication: true
        )

        XCTAssertEqual(manager.enableOnFirstLaunchIfNeeded(), .enabled)
        XCTAssertTrue(manager.isEnabled)
        XCTAssertEqual(backend.registerCount, 1)
        XCTAssertNil(manager.enableOnFirstLaunchIfNeeded())
        XCTAssertEqual(backend.registerCount, 1)

        XCTAssertTrue(manager.setEnabled(false))
        XCTAssertFalse(manager.isEnabled)
        XCTAssertEqual(backend.unregisterCount, 1)
    }

    @MainActor
    func testDevelopmentBuildNeverWritesLoginItems() throws {
        let suite = "io.yaklang.ytray.tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let backend = TestLaunchAtLoginBackend()
        let manager = LaunchAtLoginManager(
            backend: backend,
            defaults: defaults,
            packagedApplication: false
        )

        XCTAssertNil(manager.enableOnFirstLaunchIfNeeded())
        XCTAssertFalse(manager.setEnabled(true))
        XCTAssertEqual(backend.registerCount, 0)
        XCTAssertEqual(manager.status, .unavailable)
    }

    @MainActor
    func testFirstLaunchPreservesAnExistingLoginItemWithoutRegisteringAgain() throws {
        let suite = "io.yaklang.ytray.tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let backend = TestLaunchAtLoginBackend()
        backend.status = .enabled
        let manager = LaunchAtLoginManager(
            backend: backend,
            defaults: defaults,
            packagedApplication: true
        )

        XCTAssertEqual(manager.enableOnFirstLaunchIfNeeded(), .enabled)
        XCTAssertTrue(manager.isEnabled)
        XCTAssertEqual(backend.registerCount, 0)
        XCTAssertTrue(defaults.bool(forKey: LaunchAtLoginManager.firstLaunchKey))
    }

    @MainActor
    func testEnabledPluginsBecomeDefaultsForNewInstances() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-plugin-default-test-\(UUID().uuidString)", isDirectory: true)
        let pluginDirectory = directory.appendingPathComponent("extension", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try FileManager.default.createDirectory(at: pluginDirectory, withIntermediateDirectories: true)
        try Data(#"{"name":"Local","version":"1.0","manifest_version":3}"#.utf8)
            .write(to: pluginDirectory.appendingPathComponent("manifest.json"))

        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        store.addPlugin(directory: pluginDirectory)
        var plugin = try XCTUnwrap(store.plugins.first)
        XCTAssertEqual(plugin.pinToToolbar, false)
        XCTAssertEqual(store.settings.defaultPluginIDs, [plugin.id])

        plugin.enabled = false
        store.updatePlugin(plugin)
        XCTAssertTrue(store.settings.defaultPluginIDs.isEmpty)

        plugin.enabled = true
        store.updatePlugin(plugin)
        XCTAssertEqual(store.settings.defaultPluginIDs, [plugin.id])

        let managedDirectory = ExtensionInstaller.pluginDirectory(
            applicationDirectory: directory,
            version: "1.0"
        )
        try FileManager.default.createDirectory(at: managedDirectory, withIntermediateDirectories: true)
        try Data(#"{"name":"Yakit Browser Agent","version":"1.0","manifest_version":3}"#.utf8)
            .write(to: managedDirectory.appendingPathComponent("manifest.json"))
        store.addPlugin(directory: managedDirectory)
        var managed = try XCTUnwrap(store.managedExtension)
        XCTAssertEqual(managed.pinToToolbar, true)
        store.removePlugin(managed)
        XCTAssertTrue(store.plugins.contains(where: { $0.id == managed.id }))

        managed.enabled = false
        store.updatePlugin(managed)
        XCTAssertFalse(store.settings.defaultPluginIDs.contains(managed.id))
    }

    @MainActor
    func testCustomProfileRootPersistsAndKeepsInstanceDirectoriesIsolated() throws {
        let applicationDirectory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-profile-root-test-\(UUID().uuidString)", isDirectory: true)
        let profileRoot = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-custom-profiles-\(UUID().uuidString)", isDirectory: true)
        defer {
            try? FileManager.default.removeItem(at: applicationDirectory)
            try? FileManager.default.removeItem(at: profileRoot)
        }

        let store = InstanceStore(applicationDirectory: applicationDirectory,
                                  discoverSystemBrowsers: false, monitorProcesses: false)
        store.setProfileRoot(profileRoot)
        XCTAssertEqual(store.resolveProfileRoot(), profileRoot.standardizedFileURL)

        let first = UUID()
        let second = UUID()
        XCTAssertEqual(
            BrowserLauncher.newProfileURL(applicationDirectory: applicationDirectory,
                                          profileRoot: store.resolveProfileRoot(), instanceID: first),
            profileRoot.appendingPathComponent(first.uuidString, isDirectory: true)
        )
        XCTAssertNotEqual(
            BrowserLauncher.newProfileURL(applicationDirectory: applicationDirectory,
                                          profileRoot: store.resolveProfileRoot(), instanceID: first),
            BrowserLauncher.newProfileURL(applicationDirectory: applicationDirectory,
                                          profileRoot: store.resolveProfileRoot(), instanceID: second)
        )

        let restored = InstanceStore(applicationDirectory: applicationDirectory,
                                     discoverSystemBrowsers: false, monitorProcesses: false)
        XCTAssertEqual(restored.resolveProfileRoot(), profileRoot.standardizedFileURL)
    }

    @MainActor
    func testPluginRootScanFindsDirectAndBrowserProfileExtensions() throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-plugin-scan-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let direct = root.appendingPathComponent("direct", isDirectory: true)
        let nested = root.appendingPathComponent("Default/Extensions/extension-id/1.0_0", isDirectory: true)
        try FileManager.default.createDirectory(at: direct, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: nested, withIntermediateDirectories: true)
        try Data("{}".utf8).write(to: direct.appendingPathComponent("manifest.json"))
        try Data("{}".utf8).write(to: nested.appendingPathComponent("manifest.json"))

        let found = Set(InstanceStore.discoverPluginDirectories(in: [root]).map(\.path))

        XCTAssertEqual(found, Set([direct.path, nested.path]))
    }

    @MainActor
    func testManagedRuntimeUninstallDeletesValidatedInstallDirectory() throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-runtime-uninstall-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let installation = root.appendingPathComponent(
            "Runtimes/1.2.3/\(RuntimeInstaller.platform)", isDirectory: true
        )
        let executable = installation.appendingPathComponent(
            "Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing"
        )
        try FileManager.default.createDirectory(
            at: executable.deletingLastPathComponent(), withIntermediateDirectories: true
        )
        try Data("test".utf8).write(to: executable)
        let store = InstanceStore(applicationDirectory: root, discoverSystemBrowsers: false)
        let runtime = BrowserRuntime(
            name: "Chrome for Testing 1.2.3",
            version: "1.2.3",
            architecture: RuntimeInstaller.platform,
            executablePath: executable.path,
            source: .managed,
            browserKind: .chromeForTesting
        )
        store.runtimes.append(runtime)

        XCTAssertTrue(store.uninstallRuntime(runtime))
        XCTAssertFalse(FileManager.default.fileExists(atPath: installation.path))
        XCTAssertFalse(store.runtimes.contains(where: { $0.id == runtime.id }))
    }

    func testDockBadgeSequenceAndValidation() throws {
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 1), "A")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 26), "Z")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 27), "AA")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 28), "AB")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 52), "AZ")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 53), "BA")
        XCTAssertEqual(DockBadgeLabel.defaultLabel(for: 702), "ZZ")
        XCTAssertEqual(try DockBadgeLabel.normalize(" ab "), "AB")
        XCTAssertThrowsError(try DockBadgeLabel.normalize(""))
        XCTAssertThrowsError(try DockBadgeLabel.normalize("ABC"))
        XCTAssertThrowsError(try DockBadgeLabel.normalize("A1"))
        XCTAssertThrowsError(try DockBadgeLabel.normalize("中"))
    }

    func testBrowserIdentityColorsAreStableAndCycleAfterPalette() {
        XCTAssertEqual(BrowserIdentityColor.color(for: "A"), .init(red: 242, green: 98, blue: 21))
        XCTAssertEqual(BrowserIdentityColor.color(for: "B"), .init(red: 37, green: 99, blue: 235))
        XCTAssertEqual(BrowserIdentityColor.color(for: "C"), .init(red: 22, green: 163, blue: 74))
        XCTAssertEqual(BrowserIdentityColor.color(for: "G"), BrowserIdentityColor.color(for: "A"))
        XCTAssertEqual(BrowserIdentityColor.color(for: "AA"), BrowserIdentityColor.palette[2])
    }

    func testNewProfileCanInstallGeneratedThemeWithoutAffectingRestores() throws {
        let settings = LaunchSettings()
        let color = BrowserIdentityColor.color(for: "B")
        let firstLaunch = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/new-profile",
            debugPort: 9441,
            plugins: [],
            identityColor: color
        )
        XCTAssertTrue(firstLaunch.contains("--install-autogenerated-theme=37,99,235"))

        let restored = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/restored-profile",
            debugPort: 9442,
            plugins: [],
            restoreLastSession: true
        )
        XCTAssertFalse(restored.contains(where: { $0.hasPrefix("--install-autogenerated-theme") }))
    }

    func testInstanceColorSettingDefaultsOnAndRoundTripsOff() throws {
        let legacy = try JSONDecoder().decode(LaunchSettings.self, from: Data("{}".utf8))
        XCTAssertTrue(legacy.colorizeBrowserInstances)

        var disabled = LaunchSettings()
        disabled.colorizeBrowserInstances = false
        let restored = try JSONDecoder().decode(
            LaunchSettings.self,
            from: JSONEncoder().encode(disabled)
        )
        XCTAssertFalse(restored.colorizeBrowserInstances)
        XCTAssertEqual(restored.configurationVersion, LaunchSettings.currentConfigurationVersion)
    }

    func testInstanceColorSettingControlsResolvedBrowserColor() {
        var settings = LaunchSettings()
        XCTAssertEqual(
            BrowserLauncher.resolvedIdentityColor(badge: "C", settings: settings),
            BrowserIdentityColor.color(for: "C")
        )
        settings.colorizeBrowserInstances = false
        XCTAssertNil(BrowserLauncher.resolvedIdentityColor(badge: "C", settings: settings))
    }

    @MainActor
    func testDisabledDevelopmentUpdaterCannotCheckOrInstall() async {
        let updater = AppUpdateManager(currentVersion: "0.1.8-dev", updatesEnabled: false)
        XCTAssertFalse(updater.updatesEnabled)
        XCTAssertEqual(updater.actionLabel, "开发版不更新")
        await updater.checkForUpdates()
        XCTAssertEqual(updater.phase, .upToDate)
        updater.installUpdate()
        XCTAssertEqual(updater.phase, .upToDate)
    }

    func testDockBadgeIconCanRenderOneOrTwoLetters() {
        let base = NSImage(size: NSSize(width: 256, height: 256))
        base.lockFocus()
        NSColor.systemBlue.setFill()
        NSBezierPath(ovalIn: NSRect(x: 16, y: 16, width: 224, height: 224)).fill()
        base.unlockFocus()

        for label in ["A", "AB"] {
            let icon = BrowserProcessIcon.renderIcon(baseIcon: base, badge: label, size: 512)
            XCTAssertEqual(icon.size, NSSize(width: 512, height: 512))
            XCTAssertNotNil(icon.tiffRepresentation)
        }
    }

    func testTrayIconHasCompactCanvasAndSafeArea() {
        let icon = TrayIconRenderer.makeImage()
        XCTAssertEqual(icon.size, NSSize(width: 18, height: 18))
        XCTAssertTrue(icon.isTemplate)
        XCTAssertGreaterThanOrEqual(TrayIconRenderer.contentBounds.minY, 0.25)
        XCTAssertLessThanOrEqual(TrayIconRenderer.contentBounds.maxY, 17.75)
        XCTAssertNotNil(icon.tiffRepresentation)
    }

    func testBrowserKindAndSystemSourceAreExplicit() {
        XCTAssertEqual(BrowserKind.infer(name: "Google Chrome for Testing", path: "/tmp/chrome"), .chromeForTesting)
        XCTAssertEqual(BrowserKind.infer(name: "Microsoft Edge", path: "/Applications/Microsoft Edge.app"), .edge)
        XCTAssertEqual(BrowserKind.infer(name: "Microsoft Edge Beta", path: "/Applications/Microsoft Edge Beta.app"), .edge)
        let runtime = BrowserRuntime(
            name: "Google Chrome",
            version: "151.0.7922.108",
            architecture: "macos-arm64",
            executablePath: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            source: .system,
            browserKind: .chrome
        )
        XCTAssertTrue(runtime.isSystemEnvironment)
        XCTAssertEqual(runtime.displayTitle, "Google Chrome")
        XCTAssertEqual(runtime.versionLabel, "151.0.7922.108")
    }

    func testLegacyStateWithoutBrowserMetadataStillDecodes() throws {
        let fixture = #"""
        {
          "runtimes": [{
            "id": "11111111-1111-1111-1111-111111111111",
            "name": "Google Chrome", "version": "150.0.0.0",
            "architecture": "macos-arm64",
            "executablePath": "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            "source": "local", "createdAt": "2026-08-08T00:00:00Z"
          }],
          "plugins": [],
          "instances": [{
            "id": "22222222-2222-2222-2222-222222222222",
            "name": "浏览器实例 1",
            "runtimeID": "11111111-1111-1111-1111-111111111111",
            "runtimeName": "Google Chrome", "mode": "quick",
            "processID": 123, "debugPort": 9222,
            "profilePath": "/tmp/profile", "startURL": "chrome://newtab",
            "startedAt": "2026-08-08T00:00:00Z", "status": "stopped"
          }],
          "settings": {
            "homeURL": "chrome://newtab", "proxyServer": "", "debugPort": 9222,
            "restrictWebRTC": true, "disableNotifications": true,
            "ignoreCertificateErrors": false, "additionalFlags": "", "defaultPluginIDs": []
          }
        }
        """#
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        let state = try decoder.decode(PersistedState.self, from: Data(fixture.utf8))
        XCTAssertEqual(state.runtimes.first?.kind, .chrome)
        XCTAssertNil(state.instances.first?.runtimeVersion)
        XCTAssertEqual(state.instances.first?.runtimeKind, nil)
        XCTAssertNil(state.instances.first?.lastPageTitle)
        XCTAssertNil(state.instances.first?.thumbnailPath)
        XCTAssertNil(state.instances.first?.thumbnailUpdatedAt)
        XCTAssertNil(state.instances.first?.dockBadge)
        XCTAssertEqual(state.settings.dockBadge, "")
        XCTAssertTrue(state.settings.ignoreCertificateErrors)
        XCTAssertTrue(state.settings.useTestType)
        XCTAssertEqual(state.settings.presetProxyServer, "http://127.0.0.1:8083")
    }

    func testCurrentSettingsRespectUserChoiceAfterCertificateDefaultMigration() throws {
        let fixture = #"{"configurationVersion":2,"ignoreCertificateErrors":false}"#
        let settings = try JSONDecoder().decode(LaunchSettings.self, from: Data(fixture.utf8))
        XCTAssertFalse(settings.ignoreCertificateErrors)
        XCTAssertEqual(settings.configurationVersion, LaunchSettings.currentConfigurationVersion)
    }

    @MainActor
    func testPreviewApplicationDataMigratesToYTrayWithoutLosingManagedPaths() throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-brand-migration-test-\(UUID().uuidString)", isDirectory: true)
        let legacy = root.appendingPathComponent("legacy", isDirectory: true)
        let current = root.appendingPathComponent("YTray", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)

        let runtime = BrowserRuntime(
            name: "Chrome for Testing",
            version: "151.0.0.0",
            architecture: "macos-arm64",
            executablePath: legacy.appendingPathComponent("Runtimes/151/chrome").path,
            source: .managed,
            browserKind: .chromeForTesting
        )
        let plugin = BrowserPlugin(
            name: "Local extension",
            version: "1.0",
            path: legacy.appendingPathComponent("Plugins/local-extension").path,
            manifestVersion: 3
        )
        let instance = BrowserInstance(
            name: "管理员身份",
            runtimeID: runtime.id,
            runtimeName: runtime.name,
            mode: .quick,
            processID: 0,
            debugPort: 9222,
            profilePath: legacy.appendingPathComponent("Profiles/admin").path,
            startURL: "https://example.com/admin",
            status: .stopped,
            lastScreenshotPath: legacy.appendingPathComponent("Screenshots/admin.png").path,
            thumbnailPath: legacy.appendingPathComponent("Thumbnails/admin.png").path
        )
        var settings = LaunchSettings()
        settings.defaultRuntimeID = runtime.id
        settings.presetProxyRemark = "Yak MITM"
        let state = PersistedState(
            runtimes: [runtime],
            plugins: [plugin],
            instances: [instance],
            settings: settings
        )
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(state).write(to: legacy.appendingPathComponent("state.json"))

        let store = InstanceStore(
            applicationDirectory: current,
            discoverSystemBrowsers: false,
            legacyApplicationDirectory: legacy
        )

        XCTAssertFalse(FileManager.default.fileExists(atPath: legacy.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: current.appendingPathComponent("state.json").path))
        XCTAssertEqual(store.runtimes.first?.executablePath,
                       current.appendingPathComponent("Runtimes/151/chrome").path)
        XCTAssertEqual(store.plugins.first?.path,
                       current.appendingPathComponent("Plugins/local-extension").path)
        XCTAssertEqual(store.instances.first?.profilePath,
                       current.appendingPathComponent("Profiles/admin").path)
        XCTAssertEqual(store.instances.first?.thumbnailPath,
                       current.appendingPathComponent("Thumbnails/admin.png").path)
        XCTAssertEqual(store.instances.first?.lastScreenshotPath,
                       current.appendingPathComponent("Screenshots/admin.png").path)
        XCTAssertEqual(store.settings.defaultRuntimeID, runtime.id)
        XCTAssertEqual(store.settings.presetProxyRemark, "Yak MITM")
    }

    func testProcessBootstrapExecutesOriginalBrowserWithoutChangingItsBundle() {
        let arguments = BrowserLauncher.buildProcessArguments(
            iconURL: URL(fileURLWithPath: "/tmp/instance-A.png"),
            browserExecutable: URL(fileURLWithPath: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"),
            browserArguments: ["--user-data-dir=/tmp/profile", "chrome://newtab"]
        )
        XCTAssertEqual(arguments, [
            "--browser-process",
            "/tmp/instance-A.png",
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            "--user-data-dir=/tmp/profile",
            "chrome://newtab",
        ])
        XCTAssertFalse(arguments.contains(where: { $0.contains("codesign") || $0.contains("xattr") }))
    }

    func testWidgetUsesCompactStateDependentHeight() {
        XCTAssertEqual(WidgetMetrics.height(runningCount: 0, historyCount: 0), 561)
        XCTAssertEqual(WidgetMetrics.height(runningCount: 1, historyCount: 0), 567)
        XCTAssertEqual(
            WidgetMetrics.height(
                runningCount: 0,
                historyCount: 0,
                proxyAdvancedExpanded: true
            ),
            637
        )
        XCTAssertLessThan(WidgetMetrics.height(runningCount: 0, historyCount: 1), 612)
        XCTAssertEqual(
            WidgetMetrics.height(runningCount: 8, historyCount: 0),
            WidgetMetrics.height(runningCount: 4, historyCount: 0)
        )
    }

    @MainActor
    func testMCPDefaultsPersistAndCopiedConfigurationContainsAuthentication() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-mcp-settings-test-\(UUID().uuidString)", isDirectory: true)
        let suite = "io.yaklang.ytray.mcp-tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        let controller = YTrayMCPController(store: store, defaults: defaults)

        XCTAssertTrue(controller.isEnabled)
        XCTAssertEqual(controller.configuredPort, YTrayMCPController.defaultPort)
        XCTAssertTrue(controller.browserService.authorization?.hasPrefix("Bearer ") == true)
        XCTAssertEqual(controller.browserService.url, "http://127.0.0.1:51373/mcp")
        controller.setEnabled(false)
        controller.draftPort = "65536"
        XCTAssertFalse(controller.applyPort())
        XCTAssertEqual(controller.configuredPort, YTrayMCPController.defaultPort)
        controller.draftPort = "52123"
        XCTAssertTrue(controller.applyPort())
        let configuration = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(controller.configurationJSON.utf8)) as? [String: Any])
        let configuredServers = configuration["mcpServers"] as? [String: [String: Any]]
        XCTAssertEqual(configuredServers?["ytray-browser"]?["url"] as? String, controller.endpoint)
        XCTAssertTrue((configuredServers?["ytray-browser"]?["headers"] as? [String: String])?["Authorization"]?.hasPrefix("Bearer ") == true)

        let restored = YTrayMCPController(store: store, defaults: defaults)
        XCTAssertFalse(restored.isEnabled)
        XCTAssertEqual(restored.configuredPort, 52_123)

        let attributes = try FileManager.default.attributesOfItem(
            atPath: directory.appendingPathComponent("MCP/token").path
        )
        XCTAssertEqual((attributes[.posixPermissions] as? NSNumber)?.intValue, 0o600)
    }

    @MainActor
    func testMCPRouterListsToolsAndOmitsSensitiveInstanceFields() async throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-mcp-router-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        var sensitiveSettings = LaunchSettings()
        sensitiveSettings.proxyPassword = "must-not-leak"
        let instance = BrowserInstance(
            name: "MCP Browser",
            runtimeID: UUID(),
            runtimeName: "Chrome for Testing",
            runtimeVersion: "151.0",
            runtimeKind: .chromeForTesting,
            runtimeSource: .managed,
            mode: .quick,
            processID: 1234,
            debugPort: 19222,
            profilePath: "/private/secret-profile",
            startURL: "https://example.test",
            lastPageTitle: "Example",
            lastPageURL: "https://example.test/current",
            settingsSnapshot: sensitiveSettings
        )
        store.instances = [instance]
        let router = YTrayMCPRouter(store: store)

        let listToolsBody = try JSONSerialization.data(withJSONObject: [
            "jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": [:],
        ])
        let toolsResponse = await router.handle(body: listToolsBody)
        let toolsText = String(decoding: toolsResponse.body, as: UTF8.self)
        XCTAssertEqual(toolsResponse.status, 200)
        let desktop = DesktopNativeTools.definitions + [["name": "system_status"], ["name": "end_session"]]
        for tool in MCPServer.tools + router.toolDefinitions + desktop.map(MCPToolTitles.localized) {
            let name = try XCTUnwrap(tool["name"] as? String)
            let meta = try XCTUnwrap(tool["_meta"] as? [String: Any], name)
            let titles = try XCTUnwrap(meta["yaklang.com/titleI18n"] as? [String: String], name)
            let en = try XCTUnwrap(titles["en"], name)
            let zh = try XCTUnwrap(titles["zh"], name)
            XCTAssertEqual(tool["title"] as? String, en, name)
            XCTAssertEqual(MCPToolTitles.title(name), zh, name)
            XCTAssertFalse(zh.isEmpty || en.isEmpty || en == zh, name)
            if name == "browser_list_pages" { XCTAssertEqual(zh, "查看浏览器标签页") }
        }
        for name in ["list_instances", "get_cdp_info", "get_page_content", "evaluate_javascript",
                     "browser_list_instances", "browser_list_pages", "browser_open", "browser_observe", "browser_click",
                     "browser_type", "browser_scroll", "browser_verify_action", "browser_request_handoff",
                     "browser_wait_handoff", "browser_focus", "browser_request_files", "browser_set_files"] {
            XCTAssertTrue(toolsText.contains(name))
        }

        let callBody = try JSONSerialization.data(withJSONObject: [
            "jsonrpc": "2.0",
            "id": 2,
            "method": "tools/call",
            "params": ["name": "list_instances", "arguments": [:]],
        ])
        let callResponse = await router.handle(body: callBody)
        let callText = String(decoding: callResponse.body, as: UTF8.self)
        XCTAssertTrue(callText.contains(instance.id.uuidString))
        XCTAssertTrue(callText.contains("19222"))
        XCTAssertFalse(callText.contains("must-not-leak"))
        XCTAssertFalse(callText.contains("secret-profile"))
    }

    @MainActor
    func testMCPHTTPServerRequiresBearerTokenAndInitializes() async throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-mcp-http-test-\(UUID().uuidString)", isDirectory: true)
        let suite = "io.yaklang.ytray.mcp-http-tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let port = BrowserLauncher.nextAvailablePort(startingAt: 52_500)
        defaults.set(port, forKey: YTrayMCPController.portKey)
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        let controller = YTrayMCPController(store: store, defaults: defaults)
        controller.startIfEnabled()
        defer { controller.stop() }
        XCTAssertEqual(controller.phase, .running)

        let initializeBody = try JSONSerialization.data(withJSONObject: [
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": [
                "protocolVersion": "2025-11-25",
                "capabilities": [:],
                "clientInfo": ["name": "YTrayTests", "version": "1"],
            ],
        ])
        let endpoint = try XCTUnwrap(URL(string: controller.endpoint))
        var request = URLRequest(url: endpoint)
        request.httpMethod = "POST"
        request.httpBody = initializeBody
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")

        let (_, unauthorizedResponse) = try await URLSession.shared.data(for: request)
        XCTAssertEqual((unauthorizedResponse as? HTTPURLResponse)?.statusCode, 401)

        let authorization = try XCTUnwrap(controller.browserService.authorization)
        request.setValue(authorization, forHTTPHeaderField: "Authorization")
        request.setValue("2025-11-25", forHTTPHeaderField: "MCP-Protocol-Version")
        request.setValue("https://attacker.example", forHTTPHeaderField: "Origin")
        let (_, forbiddenResponse) = try await URLSession.shared.data(for: request)
        XCTAssertEqual((forbiddenResponse as? HTTPURLResponse)?.statusCode, 403)

        request.setValue(nil, forHTTPHeaderField: "Origin")
        let (data, response) = try await URLSession.shared.data(for: request)
        XCTAssertEqual((response as? HTTPURLResponse)?.statusCode, 200)
        let responseText = String(decoding: data, as: UTF8.self)
        XCTAssertTrue(responseText.contains("2025-11-25"))
        XCTAssertTrue(responseText.contains("YTray"))
    }

    func testMCPReadsAndEvaluatesARealBrowserPageWhenAvailable() async throws {
        guard let executable = ProcessInfo.processInfo.environment["YTRAY_CFT_PATH"],
              FileManager.default.isExecutableFile(atPath: executable) else {
            throw XCTSkip("Set YTRAY_CFT_PATH to run the real MCP CDP integration test")
        }
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-mcp-cdp-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let page = directory.appendingPathComponent("context.html")
        try Data("<title>Human Context</title><main id='context'>opened by the user</main>".utf8)
            .write(to: page)
        let port = BrowserLauncher.nextAvailablePort(startingAt: 52_700)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: executable)
        process.arguments = [
            "--headless=new",
            "--no-first-run",
            "--no-default-browser-check",
            "--remote-debugging-address=127.0.0.1",
            "--remote-debugging-port=\(port)",
            "--remote-allow-origins=http://127.0.0.1:\(port)",
            "--user-data-dir=\(directory.appendingPathComponent("profile").path)",
            page.absoluteString,
        ]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        defer {
            if process.isRunning {
                process.terminate()
                process.waitUntilExit()
            }
        }
        let isReady = await BrowserDevTools.waitUntilReady(debugPort: port, attempts: 60)
        XCTAssertTrue(isReady)

        let content = try await BrowserDevTools.pageContent(
            debugPort: port,
            maximumCharacters: 10_000,
            includeHTML: true
        )
        XCTAssertEqual(content["title"] as? String, "Human Context")
        XCTAssertTrue((content["text"] as? String)?.contains("opened by the user") ?? false)
        XCTAssertTrue((content["html"] as? String)?.contains("id=\"context\"") ?? false)

        let evaluation = try await BrowserDevTools.evaluateJavaScript(
            debugPort: port,
            expression: "document.querySelector('#context').textContent.toUpperCase()"
        )
        let remoteObject = try XCTUnwrap(evaluation["result"] as? [String: Any])
        XCTAssertEqual(remoteObject["value"] as? String, "OPENED BY THE USER")
    }

    func testWidgetPositionStaysAttachedToTrayAndInsideScreen() {
        let frame = WidgetPositioning.frame(
            size: NSSize(width: 390, height: 447),
            trayAnchor: NSRect(x: 980, y: 1_415, width: 40, height: 25),
            visibleFrame: NSRect(x: 0, y: 91, width: 1_440, height: 1_324)
        )
        XCTAssertEqual(frame.midX, 1_000, accuracy: 0.5)
        XCTAssertEqual(frame.maxY, 1_409, accuracy: 0.5)

        let rightEdge = WidgetPositioning.frame(
            size: NSSize(width: 390, height: 447),
            trayAnchor: NSRect(x: 1_420, y: 1_415, width: 20, height: 25),
            visibleFrame: NSRect(x: 0, y: 91, width: 1_440, height: 1_324)
        )
        XCTAssertEqual(rightEdge.maxX, 1_432, accuracy: 0.5)
        XCTAssertGreaterThanOrEqual(rightEdge.minY, 99)

        let appKitTray = WidgetPositioning.appKitFrame(
            fromQuartz: CGRect(x: 2_527, y: 0, width: 54, height: 24),
            primaryScreenTop: 1_440
        )
        XCTAssertEqual(appKitTray, NSRect(x: 2_527, y: 1_416, width: 54, height: 24))
    }

    func testTrayWindowIDRejectsValuesOutsideCGWindowIDRange() {
        XCTAssertNil(WidgetPositioning.windowID(exactly: 0))
        XCTAssertEqual(WidgetPositioning.windowID(exactly: Int(UInt32.max)), UInt32.max)
        XCTAssertNil(WidgetPositioning.windowID(exactly: Int(UInt32.max) + 1))
    }

    func testManagerWindowUsesAvailableScreenWithoutStartingAtMinimumWidth() {
        let spacious = ManagerWindowMetrics.contentSize(for: NSRect(x: 0, y: 0, width: 1_440, height: 900))
        XCTAssertEqual(spacious, ManagerWindowMetrics.preferredSize)
        XCTAssertGreaterThan(spacious.width, ManagerWindowMetrics.minimumSize.width)
        XCTAssertGreaterThan(spacious.height, ManagerWindowMetrics.minimumSize.height)
        XCTAssertEqual(
            ManagerWindowMetrics.contentSize(for: NSRect(x: 0, y: 0, width: 1_024, height: 700)),
            NSSize(width: 976, height: 652)
        )
        XCTAssertEqual(
            ManagerWindowMetrics.contentSize(for: NSRect(x: 0, y: 0, width: 800, height: 600)),
            ManagerWindowMetrics.minimumSize
        )
    }

    func testEdgeDockDefaultsAboveCapTrayAndClampsInsideScreen() {
        XCTAssertEqual(EdgeDockPreferences.defaultYPercent, 58)
        let screen = NSRect(x: 0, y: 0, width: 1_440, height: 900)
        let right = EdgeDockPositioning.frame(
            screenFrame: screen,
            onLeft: false,
            yPercent: EdgeDockPreferences.defaultYPercent
        )
        XCTAssertEqual(right.maxX, screen.maxX)
        XCTAssertEqual(right.midY, screen.height * 0.58, accuracy: 0.5)

        let left = EdgeDockPositioning.frame(
            screenFrame: screen,
            onLeft: true,
            yPercent: 100
        )
        XCTAssertEqual(left.minX, screen.minX)
        XCTAssertLessThanOrEqual(left.maxY, screen.maxY - EdgeDockPositioning.screenMargin)
    }

    func testFullWidgetOpensInsideAndBesideEitherScreenEdge() {
        let visible = NSRect(x: 0, y: 25, width: 1_440, height: 850)
        let size = NSSize(width: 390, height: 468)
        let rightTab = NSRect(x: 1_410, y: 470, width: 30, height: 112)
        let right = EdgeWidgetPositioning.frame(
            size: size,
            tabFrame: rightTab,
            onLeft: false,
            visibleFrame: visible
        )
        XCTAssertEqual(right.maxX, rightTab.minX - EdgeWidgetPositioning.gap)
        XCTAssertGreaterThanOrEqual(right.minY, visible.minY + EdgeWidgetPositioning.screenMargin)

        let leftTab = NSRect(x: 0, y: 470, width: 30, height: 112)
        let left = EdgeWidgetPositioning.frame(
            size: size,
            tabFrame: leftTab,
            onLeft: true,
            visibleFrame: visible
        )
        XCTAssertEqual(left.minX, leftTab.maxX + EdgeWidgetPositioning.gap)
        XCTAssertLessThanOrEqual(left.maxY, visible.maxY - EdgeWidgetPositioning.screenMargin)
    }

    func testEdgeLaunchButtonsOnlyAppearWhileWidgetIsClosed() {
        XCTAssertTrue(EdgeDockVisibilityPolicy.shouldShowLaunchButtons(
            widgetPresented: false,
            tabHovered: true
        ))
        XCTAssertFalse(EdgeDockVisibilityPolicy.shouldShowLaunchButtons(
            widgetPresented: true,
            tabHovered: true
        ))
        XCTAssertFalse(EdgeDockVisibilityPolicy.shouldShowLaunchButtons(
            widgetPresented: false,
            tabHovered: false
        ))
    }

    func testTransientWidgetDismissalPolicy() {
        XCTAssertTrue(WidgetDismissalPolicy.shouldHide(isPinned: false, hasAttachedSheet: false))
        XCTAssertFalse(WidgetDismissalPolicy.shouldHide(isPinned: true, hasAttachedSheet: false))
        XCTAssertFalse(WidgetDismissalPolicy.shouldHide(isPinned: false, hasAttachedSheet: true))
        XCTAssertFalse(WidgetDismissalPolicy.shouldHide(
            isPinned: false,
            hasAttachedSheet: false,
            isBusy: true
        ))
    }

    @MainActor
    func testHistoryCanBeRenamedAndDeletedWithoutTouchingRunningInstances() {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-history-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        let runtimeID = UUID()
        let history = BrowserInstance(
            name: "浏览器实例 1", runtimeID: runtimeID, runtimeName: "Google Chrome",
            mode: .quick, processID: 0, debugPort: 9222, profilePath: "/tmp/history",
            startURL: "chrome://newtab", status: .stopped, lastPageTitle: "登录页"
        )
        let running = BrowserInstance(
            name: "浏览器实例 2", runtimeID: runtimeID, runtimeName: "Google Chrome",
            mode: .quick, processID: Int32(ProcessInfo.processInfo.processIdentifier), debugPort: 9223,
            profilePath: "/tmp/running", startURL: "chrome://newtab"
        )
        store.instances = [history, running]

        store.renameHistory(history, name: "登录调试")
        store.renameHistory(running, name: "不应修改")
        XCTAssertEqual(store.historyInstances.first?.name, "登录调试")
        XCTAssertEqual(store.runningInstances.first?.name, "浏览器实例 2")

        store.removeHistory(history)
        XCTAssertTrue(store.historyInstances.isEmpty)
        XCTAssertEqual(store.runningInstances.count, 1)
    }

    func testRestoreChecksProxyIdentityAndEndpointBeforeLoadingPassword() throws {
        let saved = ProxyPreset(server: "http://one.example:8080", remark: "", username: "shared", password: "right")
        let other = ProxyPreset(server: "http://two.example:8080", remark: "", username: "shared", password: "wrong")
        var snapshot = LaunchSettings()
        snapshot.applyProxy(saved)
        var restored = try JSONDecoder().decode(LaunchSettings.self, from: JSONEncoder().encode(snapshot))
        XCTAssertThrowsError(try restored.restoreProxyCredentials(from: [other]))
        var changed = other
        changed.id = saved.id
        XCTAssertThrowsError(try restored.restoreProxyCredentials(from: [changed]))
        try restored.restoreProxyCredentials(from: [other, saved])
        XCTAssertEqual(restored.proxyPassword, saved.password)
    }

    func testNewIdentityNetworkPreference() throws {
        let legacy = try JSONDecoder().decode(LaunchSettings.self, from: Data("{}".utf8))
        XCTAssertEqual(legacy.newIdentityNetwork, .direct)
        for choice in [IdentityNetwork.ask, .proxy] {
            var settings = legacy
            settings.newIdentityNetwork = choice
            let data = try JSONEncoder().encode(settings)
            XCTAssertEqual(try JSONDecoder().decode(LaunchSettings.self, from: data).newIdentityNetwork, choice)
        }
    }

    func testIdentityTagsNetworkAndPersistedActivityMetadata() throws {
        let encoder = JSONEncoder()
        let decoder = JSONDecoder()
        var identity = BrowserInstance(name: "管理员", runtimeID: UUID(), runtimeName: "Chrome",
                                       mode: .quick, processID: 1, debugPort: 9222,
                                       profilePath: "/tmp/profile", startURL: "about:blank")
        let legacy = try decoder.decode(BrowserInstance.self, from: encoder.encode(identity))
        XCTAssertNil(legacy.tags)
        XCTAssertNil(legacy.nextNetwork)
        let preset = UUID()
        identity.tags = ["生产", "测试"]
        identity.nextNetwork = .proxy(preset)
        let restored = try decoder.decode(BrowserInstance.self, from: encoder.encode(identity))
        XCTAssertTrue(restored.matches("生产"))
        XCTAssertEqual(restored.pendingProxyID, preset)
        let activity = IdentityActivity(instanceID: identity.id, badge: "A", action: "click", source: .mcp, category: .browser, succeeded: false,
                                        clientID: UUID(), clientName: "Private client", step: 3)
        let data = try encoder.encode(activity)
        let saved = try decoder.decode(IdentityActivity.self, from: data)
        XCTAssertEqual(saved.source, .mcp)
        XCTAssertEqual(saved.category, .browser)
        XCTAssertFalse(saved.succeeded)
        let network = IdentityActivity(instanceID: nil, badge: "", action: "probe", category: .network)
        XCTAssertNil(try decoder.decode(IdentityActivity.self, from: encoder.encode(network)).instanceID)
        XCTAssertEqual(saved.action, activity.action)
        XCTAssertEqual(saved.clientID, activity.clientID)
        XCTAssertEqual(saved.clientName, activity.clientName)
        XCTAssertEqual(saved.step, activity.step)
    }

    @MainActor
    func testSleepingIdentitiesSurviveDuplicateBadgesAndReserveTheirLetters() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-history-merge-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let runtimeID = UUID()
        let older = BrowserInstance(
            name: "旧 A", runtimeID: runtimeID, runtimeName: "Google Chrome",
            mode: .quick, processID: 0, debugPort: 9222, profilePath: "/tmp/old-a",
            startURL: "chrome://newtab", startedAt: Date(timeIntervalSince1970: 1),
            status: .stopped, dockBadge: "A"
        )
        let newest = BrowserInstance(
            name: "新 A", runtimeID: runtimeID, runtimeName: "Google Chrome",
            mode: .quick, processID: 0, debugPort: 9223, profilePath: "/tmp/new-a",
            startURL: "chrome://newtab", startedAt: Date(timeIntervalSince1970: 2),
            status: .stopped, dockBadge: "A"
        )
        let running = BrowserInstance(
            name: "运行中 B", runtimeID: runtimeID, runtimeName: "Google Chrome",
            mode: .quick, processID: Int32(ProcessInfo.processInfo.processIdentifier), debugPort: 9224,
            profilePath: "/tmp/running-b", startURL: "chrome://newtab", dockBadge: "B"
        )
        let state = PersistedState(instances: [older, newest, running])
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(state).write(to: directory.appendingPathComponent("state.json"))

        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        XCTAssertEqual(store.historyInstances.map(\.id), [older.id, newest.id])
        XCTAssertEqual(store.nextAvailableDockBadge(), "C")
        XCTAssertEqual(store.runningInstances.map(\.name), ["运行中 B"])

        store.removeAllHistory()
        XCTAssertTrue(store.historyInstances.isEmpty)
        XCTAssertEqual(store.runningInstances.map(\.name), ["运行中 B"])
    }

    @MainActor
    func testRemovingHistoryDeletesManagedThumbnailButKeepsExportedScreenshot() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-thumbnail-cleanup-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let instanceID = UUID()
        let thumbnail = InstanceThumbnailStorage.thumbnailURL(
            for: instanceID,
            applicationDirectory: directory
        )
        try FileManager.default.createDirectory(
            at: thumbnail.deletingLastPathComponent(),
            withIntermediateDirectories: true
        )
        try Data("thumbnail".utf8).write(to: thumbnail)
        let exported = directory.appendingPathComponent("exported.png")
        try Data("exported".utf8).write(to: exported)
        let history = BrowserInstance(
            id: instanceID,
            name: "历史",
            runtimeID: UUID(),
            runtimeName: "Chrome",
            mode: .quick,
            processID: 0,
            debugPort: 9222,
            profilePath: "/tmp/history",
            startURL: "chrome://newtab",
            status: .stopped,
            lastScreenshotPath: exported.path,
            thumbnailPath: thumbnail.path,
            thumbnailUpdatedAt: Date()
        )
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        store.instances = [history]

        store.removeHistory(history)

        XCTAssertFalse(FileManager.default.fileExists(atPath: thumbnail.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: exported.path))
    }

    @MainActor
    func testLaunchFailureClearsLoadingStateAndReportsError() {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-launch-state-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)

        store.launch(mode: .quick)

        XCTAssertFalse(store.isLaunching)
        XCTAssertEqual(store.launchPhase, .idle)
        XCTAssertNil(store.launchingMode)
        XCTAssertEqual(store.launchMessage, "")
        XCTAssertNotNil(store.errorMessage)
    }

    @MainActor
    func testProxyReportIsScopedToMatchingPresetCredentialsAndTarget() throws {
        XCTAssertEqual(HTTPProxyAddress.displayAddress("https://[::1]:9080"), "[::1]:9080")
        XCTAssertEqual(HTTPProxyAddress.displayAddress("http://localhost:9090"), "localhost:9090")
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { do { try FileManager.default.removeItem(at: directory) } catch { XCTFail(error.localizedDescription) } }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        var proxy = ProxyPreset(server: "https://localhost:9080", remark: "local")
        store.saveProxyPreset(proxy, target: "")
        store.selectProxyPreset(proxy)
        let report = ProxyCheckReport(details: [ProxyCheckDetail(target: "https://example.test", isSuccess: true,
                                                                 message: "OK", elapsedMilliseconds: 17)])
        store.cacheProxyReport(report, for: proxy, target: "")
        XCTAssertEqual(store.proxyCheckReport, report)
        var snapshot = LaunchSettings()
        snapshot.proxyServer = proxy.server
        XCTAssertEqual(store.proxyReport(for: snapshot), report)
        proxy.password = "new"
        store.saveProxyPreset(proxy, target: "")
        XCTAssertNil(store.proxyCheckReport)
        XCTAssertNil(store.proxyReport(for: snapshot))
        store.cacheProxyReport(report, for: proxy, target: "obsolete")
        XCTAssertNil(store.proxyReports[proxy.id])
    }

    func testHTTPProxyNormalizationOnlyAcceptsHTTPProxyAddresses() throws {
        XCTAssertEqual(try HTTPProxyAddress.normalize("127.0.0.1:8083"), "http://127.0.0.1:8083")
        XCTAssertEqual(try HTTPProxyAddress.normalize(" HTTPS://proxy.example:8443/ "), "https://proxy.example:8443")
        XCTAssertEqual(try HTTPProxyAddress.normalize("http://[::1]:8083"), "http://[::1]:8083")
        XCTAssertThrowsError(try HTTPProxyAddress.normalize(""))
        XCTAssertThrowsError(try HTTPProxyAddress.normalize("socks5://127.0.0.1:1080"))
        XCTAssertThrowsError(try HTTPProxyAddress.normalize("http://proxy.example/path"))
        XCTAssertThrowsError(try HTTPProxyAddress.normalize("http://proxy.example:99999"))
        XCTAssertThrowsError(try HTTPProxyAddress.normalize("http://proxy.example:"))
        XCTAssertThrowsError(try HTTPProxyAddress.normalize("http://user:secret@proxy.example:8080"))

        XCTAssertEqual(
            try HTTPProxyAddress.build(scheme: .https, host: "proxy.example", port: 8443),
            "https://proxy.example:8443"
        )
        let endpoint = try HTTPProxyAddress.split("http://[::1]:8083")
        XCTAssertEqual(endpoint.scheme, .http)
        XCTAssertEqual(endpoint.host, "::1")
        XCTAssertEqual(endpoint.port, 8083)
    }

    func testWorkspaceTemplateAndClientConfig() throws {
        let template = IdentityTemplate(name: "测试", randomize: true, blockNotifications: false,
                                        environment: BrowserEnvironment(webRTC: .restricted),
                                        regionPool: ["Asia/Tokyo"], windowPool: ["1280×800"])
        var settings = LaunchSettings()
        settings.additionalFlags = "--lang=en-US\n--window-size=1024,768\n--disable-translate"
        template.apply(to: &settings)
        XCTAssertEqual(settings.additionalFlags, "--disable-translate\n--lang=ja-JP\n--window-size=1280,800")
        XCTAssertFalse(settings.disableNotifications)
        XCTAssertTrue(settings.restrictWebRTC)
        XCTAssertFalse(LaunchSettings.validFlags("--proxy-server=localhost:1234"))
        var proxy = ProxyPreset(server: "http://127.0.0.1:8011", remark: "已保存")
        proxy.saved = true
        settings.rememberProxy(proxy, templates: [])
        for port in 8012...8019 {
            settings.rememberProxy(ProxyPreset(server: "http://127.0.0.1:\(port)", remark: ""), templates: [])
        }
        let data = try JSONEncoder().encode(settings)
        let restored = try JSONDecoder().decode(LaunchSettings.self, from: data)
        XCTAssertEqual(restored.recentProxyPresets.last?.id, proxy.id)
        XCTAssertEqual(restored.recentProxyPresets.count, 6)
        let service = MCPClientConfig.Service(.browser, url: "http://127.0.0.1:1234/mcp", token: "test-only")
        let entries = [MCPClientConfig.Service(.identity, url: MCPServer.endpoint), service,
                       MCPClientConfig.Service(.computer, url: "http://127.0.0.1:1234/system/mcp", token: "system-only")]
        let json = try MCPClientConfig.render(entries, client: .cursor, preview: false)
        let root = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: [String: Any]])
        XCTAssertEqual(Set(try XCTUnwrap(root["mcpServers"]).keys), ["ytray", "ytray-browser", "ytray-system"])
        let toml = try MCPClientConfig.render(entries, client: .codexCLI, preview: true)
        for entry in entries { XCTAssertTrue(toml.contains("[mcp_servers.\(entry.name)]")) }
        for client in MCPClientConfig.Client.allCases {
            let preview = try MCPClientConfig.render([service], client: client, preview: true)
            XCTAssertFalse(preview.contains("test-only"))
            XCTAssertTrue(preview.contains("ytray-browser"))
            XCTAssertTrue(try MCPClientConfig.render([service], client: client, preview: false).contains("Bearer test-only"))
        }
    }

    @MainActor
    func testTemplateSurvivesProxyUpdatesRotationAndRestart() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        store.updatePresetProxyPort(8000)
        XCTAssertNotNil(store.rememberPresetProxy())
        let firstID = try XCTUnwrap(store.settings.recentProxyPresets.first?.id)
        let template = IdentityTemplate(name: "调试", network: .saved, proxyID: firstID, homeURL: "about:blank")
        store.saveTemplate(template)
        store.updatePresetProxyRemark("修改后的备注")
        XCTAssertNotNil(store.rememberPresetProxy())
        XCTAssertEqual(firstID, store.settings.recentProxyPresets.first?.id)
        for index in 1...6 {
            store.updatePresetProxyPort(8000 + index)
            XCTAssertNotNil(store.rememberPresetProxy())
        }

        let restored = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        XCTAssertEqual(restored.templates, [template])
        let proxies = restored.settings.recentProxyPresets
        XCTAssertEqual(proxies.count, 6)
        XCTAssertEqual(proxies.last?.remark, "修改后的备注")
        XCTAssertNil(template.missingReference(runtimes: [], proxies: proxies))
        XCTAssertNotNil(template.missingReference(runtimes: [], proxies: []))
        restored.removeTemplate(template)
        XCTAssertTrue(restored.templates.isEmpty)
    }

    @MainActor
    func testProxyPresetHistoryKeepsFiveRecentEntriesWithRemarks() {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-proxy-history-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        XCTAssertEqual(store.settings.presetProxyServer, "http://127.0.0.1:8083")
        XCTAssertTrue(store.settings.ignoreCertificateErrors)

        for index in 1...6 {
            store.updatePresetProxyPort(8_000 + index)
            store.updatePresetProxyRemark("代理 \(index)")
            store.updatePresetProxyUsername("user-\(index)")
            store.updatePresetProxyPassword("password-\(index)")
            XCTAssertNotNil(store.rememberPresetProxy())
        }
        XCTAssertEqual(store.settings.recentProxyPresets.count, 5)
        XCTAssertEqual(store.settings.recentProxyPresets.first?.server, "http://127.0.0.1:8006")
        XCTAssertEqual(store.settings.recentProxyPresets.first?.remark, "代理 6")
        XCTAssertEqual(store.settings.recentProxyPresets.first?.username, "user-6")
        XCTAssertEqual(store.settings.recentProxyPresets.first?.password, "password-6")
        XCTAssertFalse(store.settings.recentProxyPresets.contains { $0.server.hasSuffix(":8001") })

        store.updatePresetProxyRemark("最新备注")
        XCTAssertNotNil(store.rememberPresetProxy())
        XCTAssertEqual(store.settings.recentProxyPresets.count, 5)
        XCTAssertEqual(store.settings.recentProxyPresets.first?.remark, "最新备注")

        store.updatePresetProxyUsername("")
        store.updatePresetProxyPassword("")
        store.selectProxyPreset(store.settings.recentProxyPresets[0])
        XCTAssertEqual(store.settings.presetProxyUsername, "user-6")
        XCTAssertEqual(store.settings.presetProxyPassword, "password-6")

        XCTAssertEqual(store.quickLaunchConfiguration(usePresetProxy: true)?.proxyServer,
                       "http://127.0.0.1:8006")
        XCTAssertEqual(store.quickLaunchConfiguration(usePresetProxy: false)?.proxyServer, "")
    }

    @MainActor
    func testProxyPresetAndBrowserSelectionPersistAcrossRestart() {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-proxy-persistence-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let runtime = BrowserRuntime(
            name: "Chrome for Testing",
            version: "151.0.0.0",
            architecture: "macos-arm64",
            executablePath: "/not/launched/chrome",
            source: .managed,
            browserKind: .chromeForTesting
        )

        do {
            let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
            store.runtimes = [runtime]
            store.selectDefaultRuntime(runtime)
            store.updatePresetProxyPort(8083)
            store.updatePresetProxyRemark("Yak MITM")
            store.updatePresetProxyUsername("yak-user")
            store.updatePresetProxyPassword("session-only-secret")
            store.updatePresetProxyCheckTarget("internal.example.test/login")
            XCTAssertEqual(store.rememberPresetProxy(), "http://127.0.0.1:8083")
        }

        let restored = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        XCTAssertEqual(restored.settings.defaultRuntimeID, runtime.id)
        XCTAssertEqual(restored.settings.presetProxyServer, "http://127.0.0.1:8083")
        XCTAssertEqual(restored.settings.presetProxyRemark, "Yak MITM")
        XCTAssertEqual(restored.settings.presetProxyUsername, "yak-user")
        XCTAssertEqual(restored.settings.presetProxyPassword, "session-only-secret")
        XCTAssertEqual(restored.settings.presetProxyCheckTarget, "internal.example.test/login")
        XCTAssertEqual(restored.settings.recentProxyPresets.count, 1)
        XCTAssertEqual(restored.settings.recentProxyPresets.first?.remark, "Yak MITM")
        XCTAssertEqual(restored.settings.recentProxyPresets.first?.username, "yak-user")
        XCTAssertEqual(restored.settings.recentProxyPresets.first?.password, "session-only-secret")
        XCTAssertTrue(restored.runningInstances.isEmpty)

        let stateData = try? Data(contentsOf: directory.appendingPathComponent("state.json"))
        XCTAssertTrue(String(data: stateData ?? Data(), encoding: .utf8)?.contains("session-only-secret") ?? false)
        let attributes = try? FileManager.default.attributesOfItem(
            atPath: directory.appendingPathComponent("state.json").path
        )
        let permissions = (attributes?[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(permissions, 0o600)
    }

    func testLegacyProxyPresetWithoutPasswordStillDecodes() throws {
        let data = Data(#"{"server":"http://127.0.0.1:8083","remark":"旧代理","username":"yak"}"#.utf8)
        let preset = try JSONDecoder().decode(ProxyPreset.self, from: data)
        XCTAssertEqual(preset.server, "http://127.0.0.1:8083")
        XCTAssertEqual(preset.username, "yak")
        XCTAssertEqual(preset.password, "")
    }

    func testInvalidProxyPortsReturnValidationFailure() async {
        for number in [-1, 0, 65536, Int.max] {
            let endpoint = ProxyEndpoint(scheme: .http, host: "127.0.0.1", port: number, server: "")
            let result = await ProxyConnectivityChecker.check(endpoint: endpoint, username: "", password: "")
            XCTAssertFalse(result.isSuccess)
            XCTAssertNil(result.connectionMS)
        }
    }

    func testProxyProbeBuildsBasicAuthenticationAndInterpretsResponses() throws {
        let target = try ProxyConnectivityChecker.normalizeTarget("example.com")
        let request = ProxyConnectivityChecker.probeRequest(target: target, username: "yak", password: "secret")
        let requestText = String(data: request, encoding: .utf8) ?? ""
        XCTAssertTrue(requestText.hasPrefix("CONNECT example.com:443 HTTP/1.1"))
        XCTAssertTrue(requestText.contains("Proxy-Authorization: Basic eWFrOnNlY3JldA=="))

        let customTarget = try ProxyConnectivityChecker.normalizeTarget("baidu.com/search")
        let customRequest = ProxyConnectivityChecker.probeRequest(target: customTarget, username: "", password: "")
        XCTAssertTrue(String(decoding: customRequest, as: UTF8.self).hasPrefix("CONNECT baidu.com:443 HTTP/1.1"))

        for line in ["HTTP/1.1 200 Connection established", "HTTP/1.1 200"] {
            let response = ProxyConnectivityChecker.interpretResponse(
                Data("\(line)\r\nProxy-Agent: example\r\n\r\n".utf8), usedCredentials: true)
            XCTAssertTrue(response.isSuccess)
            XCTAssertEqual(response.connectStatus, 200)
            XCTAssertTrue(response.sentCredentials)
        }
        for usedCredentials in [true, false] {
            let rejected = ProxyConnectivityChecker.interpretResponse(
                Data("HTTP/1.1 407\r\n\r\n".utf8), usedCredentials: usedCredentials)
            XCTAssertFalse(rejected.isSuccess)
            XCTAssertEqual(rejected.connectStatus, 407)
            XCTAssertEqual(rejected.sentCredentials, usedCredentials)
        }
        let invalid = ProxyConnectivityChecker.interpretResponse(
            Data("invalid\r\nX-Test: 200 OK\r\n\r\n".utf8), usedCredentials: false)
        XCTAssertFalse(invalid.isSuccess)
        XCTAssertNil(invalid.connectStatus)
    }

    func testRefusedLocalProxyReturnsBeforeTheProbeDeadline() async throws {
        let listener = try NWListener(using: .tcp, on: .any)
        let ready = expectation(description: "listener ready")
        let closed = expectation(description: "listener closed")
        listener.stateUpdateHandler = { state in
            switch state {
            case .ready: ready.fulfill()
            case .cancelled: closed.fulfill()
            default: break
            }
        }
        listener.newConnectionHandler = { $0.cancel() }
        listener.start(queue: DispatchQueue(label: "ytray-tests.refused"))
        await fulfillment(of: [ready], timeout: 2)
        let port = try XCTUnwrap(listener.port).rawValue
        listener.cancel()
        await fulfillment(of: [closed], timeout: 2)
        let endpoint = try HTTPProxyAddress.split("http://127.0.0.1:\(port)")
        let target = try ProxyConnectivityChecker.normalizeTarget("http://example.test/")
        let result = await ProxyConnectivityChecker.probe(endpoint: endpoint, username: "", password: "",
                                                           target: target, timeout: 10, requestTarget: true)
        XCTAssertFalse(result.isSuccess)
        XCTAssertNil(result.tunnel)
        XCTAssertLessThan(result.elapsedMilliseconds, 5000)
    }

    func testProxyTargetsNormalizeDomainsAndAnySuccessMakesReportSuccessful() throws {
        XCTAssertEqual(ProxyConnectivityChecker.defaultTimeout, 10)
        XCTAssertEqual(ProxyConnectivityChecker.defaultTargetStrings.count, 3)
        XCTAssertEqual(
            try ProxyConnectivityChecker.normalizeTarget("example.org/path?q=1").absoluteString,
            "https://example.org/path?q=1"
        )
        XCTAssertEqual(
            try ProxyConnectivityChecker.normalizeTarget("http://127.0.0.1:8080/health").absoluteString,
            "http://127.0.0.1:8080/health"
        )
        XCTAssertThrowsError(try ProxyConnectivityChecker.normalizeTarget("ftp://example.org"))

        let report = ProxyCheckReport(details: [
            ProxyCheckDetail(target: "https://example.com/", isSuccess: false,
                             message: "超时", elapsedMilliseconds: 10_000),
            ProxyCheckDetail(target: "https://www.baidu.com/", isSuccess: true,
                             message: "检测成功", elapsedMilliseconds: 120),
            ProxyCheckDetail(target: "https://www.google.com/", isSuccess: false,
                             message: "连接失败", elapsedMilliseconds: 500),
        ])
        XCTAssertTrue(report.isSuccess)
        XCTAssertEqual(report.successCount, 1)
        XCTAssertEqual(report.message, "检测成功 · 1/3 个目标可访问")
    }

    func testHeadUsesEstablishedTunnelWithoutSendingProxyCredentialsToTarget() async throws {
        let listener = try NWListener(using: .tcp, on: .any)
        defer { listener.cancel() }
        let queue = DispatchQueue(label: "ytray-tests.tunnel")
        let ready = expectation(description: "ready")
        let accepted = expectation(description: "one socket")
        accepted.assertForOverFulfill = true
        listener.stateUpdateHandler = { state in
            if case .ready = state { ready.fulfill() }
        }
        listener.newConnectionHandler = { connection in
            accepted.fulfill()
            connection.start(queue: queue)
            connection.receive(minimumIncompleteLength: 1, maximumLength: 8192) { data, _, _, _ in
                let connect = String(decoding: data ?? Data(), as: UTF8.self)
                XCTAssertTrue(connect.hasPrefix("CONNECT example.test:80 HTTP/1.1"))
                XCTAssertTrue(connect.contains("Proxy-Authorization: Basic "))
                connection.send(content: Data("HTTP/1.1 200\r\n\r\n".utf8), completion: .contentProcessed { _ in
                    connection.receive(minimumIncompleteLength: 1, maximumLength: 8192) { data, _, _, _ in
                        let head = String(decoding: data ?? Data(), as: UTF8.self)
                        XCTAssertTrue(head.hasPrefix("HEAD /health?q=1 HTTP/1.1"))
                        XCTAssertFalse(head.contains("Authorization"))
                        connection.send(content: Data("HTTP/1.1 204\r\n\r\n".utf8),
                                        completion: .contentProcessed { _ in connection.cancel() })
                    }
                })
            }
        }
        listener.start(queue: queue)
        await fulfillment(of: [ready], timeout: 2)
        let endpoint = try HTTPProxyAddress.split("http://127.0.0.1:\(try XCTUnwrap(listener.port).rawValue)")
        let target = try ProxyConnectivityChecker.normalizeTarget("http://example.test/health?q=1")
        let detail = await ProxyConnectivityChecker.probe(endpoint: endpoint, username: "test", password: "only",
                                                          target: target, timeout: 3, requestTarget: true)
        await fulfillment(of: [accepted], timeout: 2)
        XCTAssertEqual(detail.tunnel?.connectStatus, 200)
        XCTAssertEqual(detail.tunnel?.sentCredentials, true)
        XCTAssertEqual(detail.targetStatus, 204)
        XCTAssertTrue(detail.isSuccess)
        XCTAssertNotNil(detail.targetMS)
        XCTAssertNil(detail.targetTLSMS)
    }

    func testProxyCheckerPerformsRealConnectAndDetectsAuthenticationFailure() async throws {
        let listener = try NWListener(using: .tcp, on: .any)
        let queue = DispatchQueue(label: "ytray-tests.proxy-listener")
        let ready = expectation(description: "proxy listener ready")
        listener.stateUpdateHandler = { state in
            if case .ready = state { ready.fulfill() }
        }
        listener.newConnectionHandler = { connection in
            connection.start(queue: queue)
            connection.receive(minimumIncompleteLength: 1, maximumLength: 8_192) { data, _, _, _ in
                let request = String(data: data ?? Data(), encoding: .utf8) ?? ""
                let authorized = request.contains("Proxy-Authorization: Basic eWFrOnNlY3JldA==")
                let response = authorized
                    ? "HTTP/1.1 200 Connection established\r\n\r\n"
                    : "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"
                connection.send(content: Data(response.utf8), completion: .contentProcessed { _ in
                    connection.cancel()
                })
            }
        }
        listener.start(queue: queue)
        await fulfillment(of: [ready], timeout: 2)
        let port = try XCTUnwrap(listener.port).rawValue
        let endpoint = ProxyEndpoint(
            scheme: .http,
            host: "127.0.0.1",
            port: Int(port),
            server: "http://127.0.0.1:\(port)"
        )

        let success = await ProxyConnectivityChecker.check(
            endpoint: endpoint,
            username: "yak",
            password: "secret",
            timeout: 2
        )
        XCTAssertTrue(success.isSuccess)

        let rejected = await ProxyConnectivityChecker.check(
            endpoint: endpoint,
            username: "yak",
            password: "wrong",
            timeout: 2
        )
        XCTAssertFalse(rejected.isSuccess)
        XCTAssertEqual(rejected.connectStatus, 407)
        XCTAssertTrue(rejected.sentCredentials)

        let report = await ProxyConnectivityChecker.checkDefaultTargets(
            endpoint: endpoint,
            username: "yak",
            password: "secret",
            customTarget: "internal.example.test/health",
            timeout: 2
        )
        // The listener accepts CONNECT, then closes without providing an HTTP target.
        XCTAssertTrue(report.details.allSatisfy { $0.tunnel?.connectStatus == 200 })
        XCTAssertFalse(report.isSuccess)
        XCTAssertEqual(report.details.count, 4)
        XCTAssertEqual(report.successCount, 0)
        XCTAssertEqual(report.details.last?.target, "https://internal.example.test/health")
        listener.cancel()
    }

    func testExitDetailsRequireValidAddress() throws {
        let data = Data(#"{"ip":"2001:db8::1","region":"上海","city":"上海","isp":"示例"}"#.utf8)
        XCTAssertEqual(try ProxyConnectivityChecker.parseExit(data), "2001:db8::1 · 上海 · 示例")
        XCTAssertThrowsError(try ProxyConnectivityChecker.parseExit(Data(#"{"ip":"invalid"}"#.utf8)))
    }

    func testProxyAuthenticationExtensionUsesRestrictedFilesAndLoadsInternally() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-proxy-auth-extension-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let instanceID = UUID()
        let extensionURL = try XCTUnwrap(ProxyAuthenticationExtension.write(
            instanceID: instanceID,
            username: "yak-user",
            password: "secret-value",
            proxyServer: "http://127.0.0.1:8083",
            applicationDirectory: directory
        ))
        let manifest = try String(contentsOf: extensionURL.appendingPathComponent("manifest.json"))
        let script = try String(contentsOf: extensionURL.appendingPathComponent("background.js"))
        XCTAssertTrue(manifest.contains("webRequestAuthProvider"))
        XCTAssertTrue(script.contains("secret-value"))
        XCTAssertTrue(script.contains("details.isProxy"))
        XCTAssertTrue(script.contains("details.challenger?.port !== proxyPort"))
        XCTAssertTrue(script.contains("const proxyPort = 8083"))

        let scriptAttributes = try FileManager.default.attributesOfItem(
            atPath: extensionURL.appendingPathComponent("background.js").path
        )
        XCTAssertEqual((scriptAttributes[.posixPermissions] as? NSNumber)?.intValue, 0o600)

        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: LaunchSettings(),
            profilePath: "/tmp/proxy-auth-profile",
            debugPort: 9340,
            plugins: [],
            internalExtensionPaths: [extensionURL.path]
        )
        XCTAssertTrue(arguments.contains("--load-extension=\(extensionURL.path)"))
        XCTAssertTrue(arguments.contains("--disable-extensions-except=\(extensionURL.path)"))

        ProxyAuthenticationExtension.remove(instanceID: instanceID, applicationDirectory: directory)
        XCTAssertFalse(FileManager.default.fileExists(atPath: extensionURL.path))
    }

    func testOfficialChromeAndChromeForTestingExtensionCapabilitiesAreExplicit() {
        XCTAssertFalse(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .chrome))
        XCTAssertFalse(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .chromeBeta))
        XCTAssertFalse(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .chromeCanary))
        XCTAssertTrue(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .chromeForTesting))
        XCTAssertTrue(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .chromium))
        XCTAssertTrue(BrowserLauncher.supportsCommandLineExtensions(runtimeKind: .edge))
    }

    func testEveryMacOSLaunchModeAvoidsTheBlockingSystemKeychain() throws {
        for mode in [LaunchMode.quick, .isolated, .custom] {
            let arguments = try BrowserLauncher.buildArguments(
                mode: mode,
                settings: LaunchSettings(),
                profilePath: "/tmp/keychain-profile-\(mode.rawValue)",
                debugPort: 9321,
                plugins: []
            )
            XCTAssertEqual(arguments.filter { $0 == "--use-mock-keychain" }.count, 1)
        }
    }

    func testBrowserProcessBootstrapDoesNotAddAOneSecondDelay() {
        XCTAssertLessThanOrEqual(YTrayMain.browserProcessBootstrapDelay, 0.1)
    }

    @MainActor
    func testProcessMonitoringDoesNotRetainDiscardedStores() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("ytray-store-lifetime-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        var store: InstanceStore? = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        weak var released = store
        XCTAssertNotNil(released)
        store = nil
        XCTAssertNil(released, "The repeating process monitor must not retain a discarded store")
    }

    func testModernChromeDefersPluginStartupInsteadOfRejectingTheRuntime() throws {
        let plugin = BrowserPlugin(name: "Local", version: "1", path: "/tmp/plugin", manifestVersion: 3)
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick, settings: LaunchSettings(), profilePath: "/tmp/profile",
            debugPort: 9231, plugins: [plugin], runtimeKind: .chrome,
            runtimeVersion: "152.0", deferExtensionStartup: true
        )
        XCTAssertEqual(arguments.last, "about:blank")
        XCTAssertFalse(arguments.contains(where: { $0.hasPrefix("--load-extension") }))
        XCTAssertFalse(arguments.contains(where: { $0.hasPrefix("--disable-extensions-except") }))
        for (kind, version) in [(BrowserKind.chrome, "136.0"), (.chromeForTesting, "151.0"), (.chromium, "152.0"), (.edge, "152.0")] {
            let legacy = try BrowserLauncher.buildArguments(
                mode: .quick, settings: LaunchSettings(), profilePath: "/tmp/profile",
                debugPort: 9231, plugins: [plugin], runtimeKind: kind,
                runtimeVersion: version, deferExtensionStartup: true
            )
            XCTAssertTrue(legacy.contains("--load-extension=/tmp/plugin"), "Retain supported CLI loading for \(kind)")
            XCTAssertTrue(legacy.contains("--disable-extensions-except=/tmp/plugin"))
        }
    }

    func testRealChromeForTestingUsesGeneratedProxyAuthenticationExtensionWhenConfigured() async throws {
        guard let executablePath = ProcessInfo.processInfo.environment["YTRAY_CFT_PATH"],
              FileManager.default.isExecutableFile(atPath: executablePath) else {
            throw XCTSkip("Set YTRAY_CFT_PATH to run the real authenticated-proxy smoke test")
        }

        let listener = try NWListener(using: .tcp, on: .any)
        let queue = DispatchQueue(label: "ytray-tests.authenticated-proxy")
        let ready = expectation(description: "authenticated proxy ready")
        let authorizedProbe = expectation(description: "Chrome sent authenticated proxy request")
        let fulfillAuthorizedProbe = TestOnce { authorizedProbe.fulfill() }
        listener.stateUpdateHandler = { state in
            if case .ready = state { ready.fulfill() }
        }
        listener.newConnectionHandler = { connection in
            connection.start(queue: queue)
            connection.receive(minimumIncompleteLength: 1, maximumLength: 16_384) { data, _, _, _ in
                let request = String(data: data ?? Data(), encoding: .utf8) ?? ""
                let authorized = request.contains("Proxy-Authorization: Basic eWFrOnNlY3JldA==")
                if authorized && request.contains("ytray-auth.invalid/probe") {
                    fulfillAuthorizedProbe.run()
                }
                let body = "<html><head><title>Proxy Auth Ready</title></head><body>ok</body></html>"
                let response: String
                if authorized {
                    response = "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)"
                } else {
                    response = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"YTray\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                }
                connection.send(content: Data(response.utf8), completion: .contentProcessed { _ in
                    connection.cancel()
                })
            }
        }
        listener.start(queue: queue)
        await fulfillment(of: [ready], timeout: 2)
        defer { listener.cancel() }
        let proxyPort = try XCTUnwrap(listener.port).rawValue

        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-real-proxy-auth-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let instanceID = UUID()
        let extensionURL = try XCTUnwrap(ProxyAuthenticationExtension.write(
            instanceID: instanceID,
            username: "yak",
            password: "secret",
            proxyServer: "http://127.0.0.1:\(proxyPort)",
            applicationDirectory: directory
        ))
        let debugPort = BrowserLauncher.nextAvailablePort(startingAt: 18_383)
        var settings = LaunchSettings()
        settings.proxyServer = "http://127.0.0.1:\(proxyPort)"
        settings.homeURL = "data:text/html,<title>Proxy Auth Bootstrap</title>"
        // Chrome's headless mode does not reliably activate unpacked extension
        // service workers. Keep the opt-in integration test offscreen while
        // exercising the same extension path used by the desktop app.
        settings.additionalFlags = "--disable-gpu\n--window-position=-20000,-20000\n--window-size=800,600"
        let profile = directory.appendingPathComponent("Profile", isDirectory: true)
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: profile.path,
            debugPort: debugPort,
            plugins: [],
            internalExtensionPaths: [extensionURL.path]
        )
        let process = Process()
        process.executableURL = URL(fileURLWithPath: executablePath)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        defer {
            if process.isRunning { process.terminate() }
            ProxyAuthenticationExtension.remove(instanceID: instanceID, applicationDirectory: directory)
        }

        let browserReady = await BrowserDevTools.waitUntilReady(debugPort: debugPort)
        XCTAssertTrue(browserReady)
        try await Task.sleep(nanoseconds: 900_000_000)
        try await BrowserDevTools.navigate(
            debugPort: debugPort,
            to: "http://ytray-auth.invalid/probe"
        )
        let title = await BrowserDevTools.currentPageTitle(debugPort: debugPort, attempts: 60)
        await fulfillment(of: [authorizedProbe], timeout: 8)
        XCTAssertEqual(title, "Proxy Auth Ready")
    }

    @MainActor
    func testSelectingBrowserForQuickConfigurationDoesNotLaunchIt() {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-runtime-selection-test-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false)
        let runtime = BrowserRuntime(
            name: "Chrome for Testing",
            version: "151.0.0.0",
            architecture: "macos-arm64",
            executablePath: "/not/launched/chrome",
            source: .managed,
            browserKind: .chromeForTesting
        )
        store.runtimes = [runtime]

        store.selectDefaultRuntime(runtime)

        XCTAssertEqual(store.settings.defaultRuntimeID, runtime.id)
        XCTAssertTrue(store.runningInstances.isEmpty)
        XCTAssertFalse(store.isLaunching)
    }

    func testMirrorManifestMatchesPublishedArrayShape() throws {
        let fixture = #"""
        {
          "generated_at": "2026-08-08T04:21:15Z",
          "versions": [{
            "version": "151.0.7922.77",
            "artifacts": [{
              "os": "macos", "arch": "arm64", "format": "zip",
              "url": "https://example.test/chrome.zip", "size": 187103225,
              "sha256": "4b3caaabb967070f1541ff5b0fd2c95b2ba839be33a58842a8a877ec5f3fbd9b"
            }]
          }]
        }
        """#
        let manifest = try JSONDecoder().decode(MirrorManifest.self, from: Data(fixture.utf8))
        XCTAssertEqual(manifest.versions.first?.artifacts.first?.os, "macos")
        XCTAssertEqual(manifest.versions.first?.artifacts.first?.arch, "arm64")
        XCTAssertEqual(manifest.versions.first?.artifacts.first?.format, "zip")
    }

    func testQuickArgumentsKeepEveryInstanceIsolatedAndDebugLocal() throws {
        var settings = LaunchSettings()
        settings.proxyServer = "http://127.0.0.1:8080"
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/ytray-test-profile",
            debugPort: 9333,
            plugins: []
        )
        XCTAssertTrue(arguments.contains("--user-data-dir=/tmp/ytray-test-profile"))
        XCTAssertTrue(arguments.contains("--remote-debugging-address=127.0.0.1"))
        XCTAssertTrue(arguments.contains("--remote-debugging-port=9333"))
        XCTAssertTrue(arguments.contains("--remote-allow-origins=http://127.0.0.1:9333"))
        XCTAssertTrue(arguments.contains("--no-first-run"))
        XCTAssertTrue(arguments.contains("--no-default-browser-check"))
        XCTAssertTrue(arguments.contains("--proxy-server=http://127.0.0.1:8080"))
        XCTAssertFalse(arguments.contains("--no-proxy-server"))
        XCTAssertTrue(arguments.contains("--force-webrtc-ip-handling-policy=disable_non_proxied_udp"))
        XCTAssertTrue(arguments.contains("--ignore-certificate-errors"))
        XCTAssertTrue(arguments.contains("--test-type"))
    }

    func testTestTypeDefaultsOnAndOptOutSurvivesPersistence() throws {
        XCTAssertTrue(LaunchSettings().useTestType)
        var settings = LaunchSettings()
        settings.useTestType = false
        let restored = try JSONDecoder().decode(LaunchSettings.self, from: JSONEncoder().encode(settings))
        XCTAssertFalse(restored.useTestType)
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick, settings: restored, profilePath: "/tmp/profile",
            debugPort: 9333, plugins: []
        )
        XCTAssertFalse(arguments.contains("--test-type"))
    }

    func testNoProxyAndHTTPProxyLaunchesHaveExclusiveNetworkArguments() throws {
        var directSettings = LaunchSettings()
        directSettings.proxyServer = ""
        let directArguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: directSettings,
            profilePath: "/tmp/direct-profile",
            debugPort: 9336,
            plugins: []
        )
        XCTAssertTrue(directArguments.contains("--no-proxy-server"))
        XCTAssertFalse(directArguments.contains(where: { $0.hasPrefix("--proxy-server=") }))

        var proxySettings = LaunchSettings()
        proxySettings.proxyServer = "http://127.0.0.1:8083"
        let proxyArguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: proxySettings,
            profilePath: "/tmp/proxy-profile",
            debugPort: 9337,
            plugins: []
        )
        XCTAssertTrue(proxyArguments.contains("--proxy-server=http://127.0.0.1:8083"))
        XCTAssertFalse(proxyArguments.contains("--no-proxy-server"))

        for arguments in [directArguments, proxyArguments] {
            XCTAssertTrue(arguments.contains("--remote-debugging-address=127.0.0.1"))
            XCTAssertTrue(arguments.contains("--no-first-run"))
            XCTAssertTrue(arguments.contains("--no-default-browser-check"))
            XCTAssertTrue(arguments.contains("--ignore-certificate-errors"))
            XCTAssertTrue(arguments.contains("--disable-notifications"))
            XCTAssertTrue(arguments.contains("--force-webrtc-ip-handling-policy=disable_non_proxied_udp"))
        }
    }

    func testBasicSettingsCanDisableOptionalBrowserFlags() throws {
        var settings = LaunchSettings()
        settings.restrictWebRTC = false
        settings.disableNotifications = false
        settings.ignoreCertificateErrors = false
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/optional-flags-profile",
            debugPort: 9338,
            plugins: []
        )
        XCTAssertFalse(arguments.contains("--disable-webrtc"))
        XCTAssertFalse(arguments.contains("--force-webrtc-ip-handling-policy=disable_non_proxied_udp"))
        XCTAssertFalse(arguments.contains("--disable-notifications"))
        XCTAssertFalse(arguments.contains("--ignore-certificate-errors"))
        XCTAssertTrue(arguments.contains("--no-proxy-server"))
    }

    func testChromeForTestingBannerIsDisabledOnlyForTestingRuntime() throws {
        let settings = LaunchSettings()
        let testingArguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/cft-profile",
            debugPort: 9334,
            plugins: [],
            runtimeKind: .chromeForTesting
        )
        XCTAssertTrue(testingArguments.contains("--disable-infobars"))

        let regularChromeArguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/chrome-profile",
            debugPort: 9335,
            plugins: [],
            runtimeKind: .chrome
        )
        XCTAssertFalse(regularChromeArguments.contains("--disable-infobars"))
    }

    func testIsolatedModeDoesNotCopyProxyPluginsOrExtraFlags() throws {
        var settings = LaunchSettings()
        settings.proxyServer = "socks5://127.0.0.1:1080"
        settings.additionalFlags = "--incognito"
        let plugin = BrowserPlugin(name: "Test", version: "1", path: "/tmp/plugin", manifestVersion: 3)
        let arguments = try BrowserLauncher.buildArguments(
            mode: .isolated,
            settings: settings,
            profilePath: "/tmp/profile",
            debugPort: 9444,
            plugins: [plugin]
        )
        XCTAssertFalse(arguments.contains(where: { $0.hasPrefix("--proxy-server") }))
        XCTAssertFalse(arguments.contains(where: { $0.hasPrefix("--load-extension") }))
        XCTAssertFalse(arguments.contains("--incognito"))
        XCTAssertTrue(arguments.contains("--user-data-dir=/tmp/profile"))
        XCTAssertTrue(arguments.contains("--ignore-certificate-errors"))
    }

    func testRestoreUsesExistingProfileAndRestoresSessionWithoutOpeningExtraHomePage() throws {
        var settings = LaunchSettings()
        settings.homeURL = "https://should-not-open.example/"
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/existing-profile",
            debugPort: 9445,
            plugins: [],
            restoreLastSession: true
        )
        XCTAssertTrue(arguments.contains("--user-data-dir=/tmp/existing-profile"))
        XCTAssertTrue(arguments.contains("--restore-last-session"))
        XCTAssertFalse(arguments.contains("https://should-not-open.example/"))
    }

    func testCustomFlagsCannotOverrideIsolationBoundary() {
        var settings = LaunchSettings()
        settings.additionalFlags = "--user-data-dir=/tmp/shared"
        XCTAssertThrowsError(try BrowserLauncher.buildArguments(
            mode: .custom,
            settings: settings,
            profilePath: "/tmp/isolated",
            debugPort: 9555,
            plugins: []
        ))

        for proxyFlag in [
            "--proxy-server=http://127.0.0.1:9999",
            "--no-proxy-server",
            "--proxy-pac-url=http://127.0.0.1/proxy.pac",
            "--proxy-auto-detect",
            "--proxy-bypass-list=localhost",
        ] {
            settings.additionalFlags = proxyFlag
            XCTAssertThrowsError(try BrowserLauncher.buildArguments(
                mode: .custom,
                settings: settings,
                profilePath: "/tmp/isolated",
                debugPort: 9555,
                plugins: []
            ), "代理边界不应被附加参数覆盖：\(proxyFlag)")
        }

        settings.additionalFlags = "--install-autogenerated-theme=1,2,3"
        XCTAssertThrowsError(try BrowserLauncher.buildArguments(
            mode: .custom,
            settings: settings,
            profilePath: "/tmp/isolated",
            debugPort: 9555,
            plugins: []
        ))
    }

    func testUnpackedPluginsUseBothChromeFlags() throws {
        var settings = LaunchSettings()
        settings.defaultPluginIDs = []
        let plugin = BrowserPlugin(name: "Local", version: "1.0", path: "/tmp/local-extension", manifestVersion: 3)
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/profile",
            debugPort: 9666,
            plugins: [plugin]
        )
        XCTAssertTrue(arguments.contains("--load-extension=/tmp/local-extension"))
        XCTAssertTrue(arguments.contains("--disable-extensions-except=/tmp/local-extension"))
    }

    func testToolbarPinsUseChromiumIDsAndPreserveUnrelatedPreferences() throws {
        let key = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA1bj9d0jEOY87aT9nk4Ov7svZVnrFPD0dJsS39exzqMIJGMkGmqQ7J4TfFLlAV3Ckm9uszkMyw1oKKM/5ejd662B2uTcolHcSzmEVKLTGLvwUylWE6YJWcb3b5G88bzkcQepnNdz3gg3JvMhwPBNMk4qeSAHtX7u6S5zjoX4AyvQg5/qs29zViUTZoPcSEprJidaMilKwGxsJ5VpgtUXCE7JoKgadm/CK4iwJF5yCmKrkCi6xFwrt/qfrLAd6qXae7d5PDztxNyU+KSHX6FUHFfvJx9cmeIjIIJiZ35RHV78oT2beATSrU70uxg6in2JMy0z9SnpoV4euJ4Xyh6f/cwIDAQAB"
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-pin-test-\(UUID().uuidString)", isDirectory: true)
        let extensionURL = root.appendingPathComponent("extension", isDirectory: true)
        let profile = root.appendingPathComponent("profile", isDirectory: true)
        let preferencesURL = profile.appendingPathComponent("Default/Preferences")
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(at: extensionURL, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: preferencesURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("{\"name\":\"Pinned\",\"version\":\"1\",\"manifest_version\":3,\"key\":\"\(key)\"}".utf8)
            .write(to: extensionURL.appendingPathComponent("manifest.json"))
        try JSONSerialization.data(withJSONObject: [
            "browser": ["check_default_browser": false],
            "extensions": ["pinned_extensions": ["unrelated"]],
        ]).write(to: preferencesURL)
        var plugin = BrowserPlugin(name: "Pinned", version: "1", path: extensionURL.path, manifestVersion: 3)
        plugin.pinToToolbar = true

        XCTAssertEqual(ExtensionInstaller.chromiumExtensionID(for: plugin), "mcnaombmlombekhbonfndagbcfhmoail")
        XCTAssertEqual(ExtensionInstaller.chromiumExtensionID(
            extensionPath: "/tmp/ytray-extension", manifestKey: nil
        ), "odmgfgfejpmnoccolgbojlnldbjmlmnl")
        try BrowserLauncher.preparePinnedExtensions(profile: profile, loadedPlugins: [plugin])
        var preferences = try XCTUnwrap(JSONSerialization.jsonObject(
            with: Data(contentsOf: preferencesURL)
        ) as? [String: Any])
        var extensions = try XCTUnwrap(preferences["extensions"] as? [String: Any])
        XCTAssertEqual(extensions["pinned_extensions"] as? [String], ["unrelated", "mcnaombmlombekhbonfndagbcfhmoail"])
        XCTAssertEqual((preferences["browser"] as? [String: Any])?["check_default_browser"] as? Bool, false)

        plugin.pinToToolbar = false
        try BrowserLauncher.preparePinnedExtensions(
            profile: profile, loadedPlugins: [], configuredPlugins: [plugin]
        )
        preferences = try XCTUnwrap(JSONSerialization.jsonObject(
            with: Data(contentsOf: preferencesURL)
        ) as? [String: Any])
        extensions = try XCTUnwrap(preferences["extensions"] as? [String: Any])
        XCTAssertEqual(extensions["pinned_extensions"] as? [String], ["unrelated"])
    }

    func testManagedExtensionReceivesTheYTrayInstanceBadgeAtStartup() throws {
        var settings = LaunchSettings()
        settings.homeURL = "https://example.test/account"
        let plugin = BrowserPlugin(
            name: ExtensionInstaller.extensionName,
            version: "1.0",
            path: "/tmp/yakit-extension",
            manifestVersion: 3
        )
        let instanceID = try XCTUnwrap(UUID(uuidString: "00000000-0000-4000-8000-000000000003"))
        let arguments = try BrowserLauncher.buildArguments(
            mode: .quick,
            settings: settings,
            profilePath: "/tmp/profile-c",
            debugPort: 9667,
            plugins: [plugin],
            runtimeKind: .chromeForTesting,
            managedInstanceID: instanceID,
            instanceBadge: "C",
            runtimeVersion: "152.0.7977.82"
        )

        let bootstrap = try XCTUnwrap(arguments.first { $0.contains("/ytray-bootstrap.html") })
        XCTAssertTrue(bootstrap.contains("manager=ytray"))
        XCTAssertTrue(bootstrap.contains("instanceId=00000000-0000-4000-8000-000000000003"))
        XCTAssertTrue(bootstrap.contains("badge=C"))
        let queryItems = try XCTUnwrap(URLComponents(string: bootstrap)?.queryItems)
        XCTAssertEqual(queryItems.first { $0.name == "engineTargetV2" }?.value, #"{"mode":"auto"}"#)
        XCTAssertNil(queryItems.first { $0.name == "engineTarget" })
        XCTAssertEqual(
            URLComponents(string: bootstrap)?.queryItems?.first { $0.name == "browserName" }?.value,
            "Chrome for Testing"
        )
        XCTAssertEqual(
            URLComponents(string: bootstrap)?.queryItems?.first { $0.name == "browserVersion" }?.value,
            "152.0.7977.82"
        )
        XCTAssertEqual(
            URLComponents(string: bootstrap)?.queryItems?.first { $0.name == "target" }?.value,
            settings.homeURL
        )
        XCTAssertFalse(arguments.contains(settings.homeURL))
    }

    @MainActor
    func testAppUpdateVersionComparisonHandlesPrereleases() {
        XCTAssertEqual(AppUpdateManager.compareVersions("0.1.3", "0.1.2"), .orderedDescending)
        XCTAssertEqual(AppUpdateManager.compareVersions("0.1.3", "0.1.3-beta.4"), .orderedDescending)
        XCTAssertEqual(AppUpdateManager.compareVersions("0.1.3-beta.10", "0.1.3-beta.2"), .orderedDescending)
        XCTAssertEqual(AppUpdateManager.compareVersions("0.1.3-beta10", "0.1.3-beta2"), .orderedDescending)
        XCTAssertEqual(AppUpdateManager.compareVersions("v0.1.2+build.9", "0.1.2"), .orderedSame)
    }

    @MainActor
    func testAppUpdateSelectsTheNativeDMGAsset() throws {
        let manifest = AppReleaseManifest(
            schemaVersion: 1,
            product: "ytray",
            version: "0.1.3",
            assets: [
                AppReleaseAsset(
                    platform: "darwin", architecture: "amd64", kind: "dmg",
                    filename: "intel.dmg", url: URL(string: "https://example.com/intel.dmg")!,
                    sha256: String(repeating: "a", count: 64), size: 100
                ),
                AppReleaseAsset(
                    platform: "darwin", architecture: "arm64", kind: "dmg",
                    filename: "arm.dmg", url: URL(string: "https://example.com/arm.dmg")!,
                    sha256: String(repeating: "b", count: 64), size: 100
                ),
            ]
        )

        let selected = try XCTUnwrap(AppUpdateManager.selectAsset(
            from: manifest, platform: "darwin", architecture: "arm64", kind: "dmg"
        ))
        XCTAssertEqual(selected.filename, "arm.dmg")
    }

    func testPluginIconUsesLargestSafeDeclaredBitmap() throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-plugin-icon-\(UUID().uuidString)", isDirectory: true)
        let icons = root.appendingPathComponent("icons", isDirectory: true)
        let outside = root.deletingLastPathComponent()
            .appendingPathComponent("ytray-outside-icon-\(UUID().uuidString).png")
        try FileManager.default.createDirectory(at: icons, withIntermediateDirectories: true)
        defer {
            try? FileManager.default.removeItem(at: root)
            try? FileManager.default.removeItem(at: outside)
        }

        try Data([1]).write(to: icons.appendingPathComponent("16.png"))
        try Data([2]).write(to: icons.appendingPathComponent("128.png"))
        try Data([3]).write(to: outside)
        let manifest = """
        {"name":"Test","version":"1","manifest_version":3,"icons":{
          "16":"icons/16.png","128":"icons/128.png","512":"../\(outside.lastPathComponent)"
        }}
        """
        try Data(manifest.utf8).write(to: root.appendingPathComponent("manifest.json"))

        XCTAssertEqual(
            PluginIconSource.resolveIconPath(pluginDirectory: root.path),
            icons.appendingPathComponent("128.png").resolvingSymlinksInPath().path
        )
    }
}

private final class TestLaunchAtLoginBackend: LaunchAtLoginBackend {
    var status: LaunchAtLoginStatus = .disabled
    var registerCount = 0
    var unregisterCount = 0

    func register() throws {
        registerCount += 1
        status = .enabled
    }

    func unregister() throws {
        unregisterCount += 1
        status = .disabled
    }

    func openSystemSettings() {}
}

private final class TestOnce: @unchecked Sendable {
    private let lock = NSLock()
    private var didRun = false
    private let action: () -> Void

    init(_ action: @escaping () -> Void) {
        self.action = action
    }

    func run() {
        lock.lock()
        guard !didRun else {
            lock.unlock()
            return
        }
        didRun = true
        lock.unlock()
        action()
    }
}
