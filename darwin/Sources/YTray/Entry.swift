import AppKit
import Darwin
import SwiftUI

@main
enum YTrayMain {
    // A short main-run-loop grace period lets Dock register the per-instance
    // icon before exec replaces this helper with Chromium. A full second made
    // every macOS browser launch feel needlessly slow.
    static let browserProcessBootstrapDelay: TimeInterval = 0.1

    @MainActor
    static func main() {
        if BrowserEngineNativeHost.runIfRequested(arguments: CommandLine.arguments) { return }
        if ApplicationRelauncher.runHelperIfRequested(arguments: CommandLine.arguments) { return }
        if CommandLine.arguments.contains("--diagnose-environment") {
            print("name=\(AppEnvironment.displayName)")
            if let identity = AppSigningIdentity.current {
                print("signing_adhoc=\(identity.isAdHoc)")
                print("signing_team=\(identity.teamIdentifier ?? "missing")")
                print("signing_cdhash=\(identity.codeHash ?? "missing")")
            }
            print("bundle_id=\(Bundle.main.bundleIdentifier ?? "missing")")
            print("development=\(AppEnvironment.isDevelopmentBuild)")
            print("application_directory=\(AppEnvironment.applicationDirectoryName)")
            print("instance_color_themes=\(AppEnvironment.instanceColorThemesEnabled)")
            print("app_updates=\(AppEnvironment.appUpdatesEnabled)")
            print("launch_at_login=\(AppEnvironment.launchAtLoginEnabled)")
            for badge in ["A", "B", "C"] {
                print("badge_\(badge)=\(BrowserIdentityColor.color(for: badge).chromeThemeArgument)")
            }
            return
        }

        if let index = CommandLine.arguments.firstIndex(of: "--browser-process") {
            runBrowserProcess(argumentIndex: index)
            return
        }

        let application = NSApplication.shared
        if CommandLine.arguments.contains("--smoke-system-control") {
            runSystemControlSmoke(application: application)
            return
        }
        for mode in ["--render-mcp-window", "--render-computer-permissions"] {
            if let index = CommandLine.arguments.firstIndex(of: mode), index + 1 < CommandLine.arguments.count {
                renderControlUI(application: application, output: CommandLine.arguments[index + 1], permissions: mode == "--render-computer-permissions")
                return
            }
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-widget") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-widget.png"
            renderWidget(application: application, output: output)
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-wizard") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-wizard.png"
            renderWizard(application: application, output: output)
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-manager") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-manager.png"
            let section = index + 2 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 2] : String(describing: ManagerSection.instances)
            renderManager(application: application, output: output, section: section)
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-dock-icon") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-icon.png"
            let source = index + 2 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 2] : "/Applications/Google Chrome.app"
            let badge = index + 3 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 3] : "A"
            renderDockIcon(application: application, output: output, sourceApp: source, badge: badge)
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-tray-icon") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-tray-icon.png"
            renderTrayIcon(application: application, output: output)
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--render-edge-dock") {
            let output = index + 1 < CommandLine.arguments.count
                ? CommandLine.arguments[index + 1] : "/tmp/ytray-edge-dock.png"
            do {
                try YTrayEdgeDockController.renderPreview(to: URL(fileURLWithPath: output))
            } catch {
                fputs("edge dock render failed: \(error)\n", stderr)
                exit(1)
            }
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--smoke-browser"),
           index + 1 < CommandLine.arguments.count {
            smokeBrowser(application: application, executablePath: CommandLine.arguments[index + 1])
            return
        }
        if let index = CommandLine.arguments.firstIndex(of: "--smoke-launch-state"),
           index + 1 < CommandLine.arguments.count {
            smokeLaunchState(application: application, executablePath: CommandLine.arguments[index + 1])
            return
        }
        DiagnosticLog.initialize(applicationDirectory: AppEnvironment.defaultApplicationDirectory)
        let controller = AppController()
        application.delegate = controller
        application.setActivationPolicy(.accessory)
        // NSApplication's delegate is weak. Own it for the entire event loop,
        // including optimized builds and system-managed launch/reopen events.
        withExtendedLifetime(controller) { application.run() }
    }

    @MainActor
    private static func runBrowserProcess(argumentIndex index: Int) {
        guard index + 2 < CommandLine.arguments.count else {
            fputs("browser process bootstrap requires <icon> <browser> [arguments...]\n", stderr)
            exit(2)
        }
        let iconPath = CommandLine.arguments[index + 1]
        let browserPath = CommandLine.arguments[index + 2]
        let browserArguments = Array(CommandLine.arguments.dropFirst(index + 3))
        guard FileManager.default.isExecutableFile(atPath: browserPath),
              let icon = NSImage(contentsOfFile: iconPath) else {
            fputs("browser process bootstrap received an invalid browser or icon\n", stderr)
            exit(2)
        }

        let application = NSApplication.shared
        application.setActivationPolicy(.regular)
        application.finishLaunching()
        // Newer macOS releases can restore the bundle icon while finishLaunching registers
        // the Dock tile. Apply the per-instance icon only after that registration completes.
        application.applicationIconImage = icon
        application.dockTile.display()

        DispatchQueue.main.asyncAfter(deadline: .now() + browserProcessBootstrapDelay) {
            let arguments = [browserPath] + browserArguments
            var pointers = arguments.map { strdup($0) }
            pointers.append(nil)
            execv(browserPath, &pointers)
            perror("execv")
            pointers.compactMap { $0 }.forEach { free($0) }
            exit(3)
        }
        application.run()
    }

    @MainActor
    private static func renderDockIcon(application: NSApplication, output: String,
                                       sourceApp: String, badge: String) {
        application.setActivationPolicy(.prohibited)
        do {
            let normalized = try DockBadgeLabel.normalize(badge)
            let base = NSWorkspace.shared.icon(forFile: sourceApp)
            let identityColor = AppEnvironment.instanceColorThemesEnabled
                ? BrowserIdentityColor.color(for: normalized)
                : nil
            let icon = BrowserProcessIcon.renderIcon(
                baseIcon: base,
                badge: normalized,
                identityColor: identityColor
            )
            guard let tiff = icon.tiffRepresentation,
                  let bitmap = NSBitmapImageRep(data: tiff),
                  let png = bitmap.representation(using: .png, properties: [:]) else {
                throw YTrayError.launchFailed("无法生成 Dock 图标 PNG")
            }
            try png.write(to: URL(fileURLWithPath: output), options: .atomic)
            print("dock icon rendered: \(output) badge=\(normalized)")
        } catch {
            fputs("dock icon render failed: \(error.localizedDescription)\n", stderr)
        }
    }

    @MainActor
    private static func renderTrayIcon(application: NSApplication, output: String) {
        let pixels = 220
        guard let bitmap = NSBitmapImageRep(
            bitmapDataPlanes: nil, pixelsWide: pixels, pixelsHigh: pixels,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
            isPlanar: false, colorSpaceName: .deviceRGB,
            bytesPerRow: 0, bitsPerPixel: 0
        ) else { return }
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
        NSColor(calibratedWhite: 0.94, alpha: 1).setFill()
        NSRect(x: 0, y: 0, width: pixels, height: pixels).fill()
        NSGraphicsContext.current?.imageInterpolation = .high
        TrayIconRenderer.makeImage().draw(
            in: NSRect(x: 20, y: 20, width: 180, height: 180),
            from: NSRect(origin: .zero, size: TrayIconRenderer.canvasSize),
            operation: .sourceOver,
            fraction: 1
        )
        NSGraphicsContext.restoreGraphicsState()
        if let data = bitmap.representation(using: .png, properties: [:]) {
            writePreview(data, output: output)
        }
        application.terminate(nil)
    }

    private static func writePreview(_ data: Data, output: String) {
        do { try data.write(to: URL(fileURLWithPath: output), options: .atomic) }
        catch { fputs("无法写入预览：\(error.localizedDescription)\n", stderr) }
    }

    private static func removePreview(_ scratch: URL) {
        guard FileManager.default.fileExists(atPath: scratch.path) else { return }
        do { try FileManager.default.removeItem(at: scratch) }
        catch { fputs("无法清理预览：\(error.localizedDescription)\n", stderr) }
    }

    @MainActor
    private static func renderControlUI(application: NSApplication, output: String, permissions: Bool) {
        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("ytray-mcp-render-\(UUID())", isDirectory: true)
        let suite = "ytray.mcp.render.\(UUID())"
        guard let defaults = UserDefaults(suiteName: suite) else {
            fputs("无法创建预览偏好设置\n", stderr)
            application.terminate(nil)
            return
        }
        let store = InstanceStore(applicationDirectory: scratch, discoverSystemBrowsers: false)
        let mcp = YTrayMCPController(store: store, defaults: defaults)
        let hosting: NSHostingView<AnyView>
        let size: NSSize
        if permissions {
            hosting = NSHostingView(rootView: AnyView(ComputerControlPermissionView(controller: store.systemControl)))
            size = NSSize(width: 480, height: 490)
        } else {
            let navigation = ManagerNavigation()
            if CommandLine.arguments.contains("--computer-tab") {
                navigation.open(.system)
                hosting = NSHostingView(rootView: AnyView(SystemControlPage(controller: store.systemControl, mcp: mcp, navigation: navigation)))
            } else {
                navigation.open(.mcp)
                hosting = NSHostingView(rootView: AnyView(MCPPage(store: store, navigation: navigation, mcp: mcp, computer: store.systemControl)))
            }
            size = NSSize(width: 860, height: 680)
        }
        hosting.frame = NSRect(origin: .zero, size: size)
        let window = NSWindow(contentRect: hosting.frame, styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.contentView = hosting
        window.title = permissions ? "启用电脑控制" : "YTray · 自动化"
        window.orderFrontRegardless()
        application.setActivationPolicy(.prohibited)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
            hosting.layoutSubtreeIfNeeded()
            if let bitmap = hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds) {
                hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
                if let png = bitmap.representation(using: .png, properties: [:]) { writePreview(png, output: output) }
            }
            defaults.removePersistentDomain(forName: suite)
            removePreview(scratch)
            application.terminate(nil)
        }
        application.run()
        withExtendedLifetime(window) {}
    }

    @MainActor
    private static func renderWidget(application: NSApplication, output: String) {
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-render-\(UUID().uuidString)", isDirectory: true)
        let store = InstanceStore(applicationDirectory: scratch)
        guard let previewDefaults = UserDefaults(suiteName: "ytray.render.\(UUID().uuidString)") else {
            fputs("无法创建预览偏好设置\n", stderr)
            application.terminate(nil)
            return
        }
        let mcp = YTrayMCPController(store: store, defaults: previewDefaults)
        let presentation = WidgetPresentationState()
        if let runtime = store.defaultRuntime {
            var samples: [BrowserInstance] = []
            if CommandLine.arguments.contains("--running") {
                for index in 1...2 {
                    let thumbnail = renderSampleThumbnail(
                        in: scratch,
                        name: "running-\(index)",
                        title: index == 1 ? "YTray 使用说明" : "本地调试控制台",
                        accent: index == 1 ? .systemOrange : .systemBlue
                    )
                    samples.append(BrowserInstance(
                        name: "运行任务 \(index)",
                        runtimeID: runtime.id,
                        runtimeName: runtime.displayTitle,
                        runtimeVersion: runtime.versionLabel,
                        runtimeKind: runtime.kind,
                        runtimeSource: runtime.source,
                        mode: .quick,
                        processID: Int32(9526 + index),
                        debugPort: 9221 + index,
                        profilePath: scratch.appendingPathComponent("Profiles/running-\(index)").path,
                        startURL: "chrome://newtab",
                        thumbnailPath: thumbnail?.path,
                        thumbnailUpdatedAt: Date(),
                        lastPageTitle: index == 1 ? "YTray 使用说明" : "本地调试控制台",
                        dockBadge: DockBadgeLabel.defaultLabel(for: index)
                    ))
                }
            }
            if CommandLine.arguments.contains("--history") {
                for index in 1...3 {
                    let title = ["登录页调试", "项目文档", "代理设置"][index - 1]
                    let thumbnail = renderSampleThumbnail(
                        in: scratch,
                        name: "history-\(index)",
                        title: title,
                        accent: [.systemGreen, .systemPurple, .systemTeal][index - 1]
                    )
                    samples.append(BrowserInstance(
                        name: "历史任务 \(index)",
                        runtimeID: runtime.id,
                        runtimeName: runtime.displayTitle,
                        runtimeVersion: runtime.versionLabel,
                        runtimeKind: runtime.kind,
                        runtimeSource: runtime.source,
                        mode: .quick,
                        processID: 0,
                        debugPort: 9222 + index,
                        profilePath: scratch.appendingPathComponent("Profiles/history-\(index)").path,
                        startURL: "chrome://newtab",
                        status: .stopped,
                        thumbnailPath: thumbnail?.path,
                        thumbnailUpdatedAt: Date(),
                        lastPageTitle: title,
                        dockBadge: DockBadgeLabel.defaultLabel(for: index)
                    ))
                }
            }
            store.instances = samples
            presentation.isProxyAdvancedExpanded = CommandLine.arguments.contains("--proxy-advanced")
        }
        let height = WidgetMetrics.height(
            runningCount: store.runningInstances.count,
            historyCount: store.historyInstances.count,
            proxyAdvancedExpanded: presentation.isProxyAdvancedExpanded
        )
        let hosting = NSHostingView(rootView: WidgetView(
            store: store,
            presentation: presentation,
            launchAtLogin: LaunchAtLoginManager(
                backend: PreviewLaunchAtLoginBackend(),
                packagedApplication: true
            ),
            mcp: mcp,
            openManager: { _ in },
            closeWidget: {}
        ))
        hosting.frame = NSRect(x: 0, y: 0, width: WidgetMetrics.width, height: height)
        let window = NSWindow(contentRect: hosting.frame, styleMask: [.borderless], backing: .buffered, defer: false)
        window.contentView = hosting
        window.backgroundColor = NSColor.clear
        window.isOpaque = false
        window.orderFrontRegardless()
        application.setActivationPolicy(.prohibited)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
            hosting.layoutSubtreeIfNeeded()
            guard let bitmap = hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds) else {
                fputs("cannot allocate widget bitmap\n", stderr)
                application.terminate(nil)
                return
            }
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            if let data = bitmap.representation(using: .png, properties: [:]) {
                writePreview(data, output: output)
            }
            removePreview(scratch)
            application.terminate(nil)
        }
        application.run()
        withExtendedLifetime(window) {}
    }

    @MainActor
    private static func renderWizard(application: NSApplication, output: String) {
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-wizard-render-\(UUID().uuidString)", isDirectory: true)
        let store = renderStore(in: scratch)
        if store.settings.defaultRuntimeID == nil {
            store.settings.defaultRuntimeID = store.runtimes.first?.id
        }
        let size = NSSize(width: 760, height: 580)
        let stepIndex = CommandLine.arguments.firstIndex(of: "--wizard-step")
        let step = stepIndex.flatMap { index in
            index + 1 < CommandLine.arguments.count ? Int(CommandLine.arguments[index + 1]) : nil
        } ?? 0
        let hosting = NSHostingView(rootView: CustomLaunchWizard(store: store, isPresented: .constant(true), initialStep: step))
        hosting.frame = NSRect(origin: .zero, size: size)
        hosting.appearance = renderAppearance
        let window = NSWindow(contentRect: hosting.frame, styleMask: [.borderless], backing: .buffered, defer: false)
        window.contentView = hosting
        window.appearance = renderAppearance
        window.backgroundColor = .windowBackgroundColor
        window.isOpaque = true
        window.orderFrontRegardless()
        application.setActivationPolicy(.prohibited)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
            hosting.layoutSubtreeIfNeeded()
            guard let bitmap = hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds) else {
                fputs("cannot allocate wizard bitmap\n", stderr)
                application.terminate(nil)
                return
            }
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            if let data = bitmap.representation(using: .png, properties: [:]) {
                writePreview(data, output: output)
            }
            removePreview(scratch)
            application.terminate(nil)
        }
        application.run()
        withExtendedLifetime(window) {}
    }

    // CI's virtual display may be smaller than the preferred manager window.
    // Let only the offscreen renderer extend past the visible screen bounds.
    private final class PreviewWindow: NSWindow {
        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }
    }

    @MainActor
    private static func renderManager(application: NSApplication, output: String, section: String) {
        guard let destination = ManagerSection.allCases.first(where: {
            $0.rawValue == section || String(describing: $0) == section
        }) else {
            fputs("Unknown manager section: \(section)\n", stderr)
            exit(2)
        }
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-manager-render-\(UUID().uuidString)", isDirectory: true)
        let store = renderStore(in: scratch)
        let navigation = ManagerNavigation()
        if destination != .settings { navigation.open(destination) }
        if destination == .instances, CommandLine.arguments.contains("--show-detail"), let first = store.instances.first {
            navigation.reveal(first.id)
        }
        let launchAtLogin = LaunchAtLoginManager(
            backend: PreviewLaunchAtLoginBackend(),
            packagedApplication: true
        )
        let manager = ManagerView(
            store: store,
            navigation: navigation,
            launchAtLogin: launchAtLogin,
            mcp: YTrayMCPController(store: store),
            quitApplication: { application.terminate(nil) }
        )
        // A sheet is a separate window. Caching the parent misses its contents
        // and leaves a modal session running when the preview tries to quit.
        let isSheet = destination == .settings
        let content = isSheet
            ? AnyView(manager.settingsSheet.background(Color(nsColor: .windowBackgroundColor)))
            : AnyView(manager)
        let hosting = NSHostingView(rootView: content)
        let managerSize = CommandLine.arguments.contains("--compact")
            ? ManagerWindowMetrics.minimumSize : ManagerWindowMetrics.preferredSize
        hosting.frame = NSRect(origin: .zero, size: isSheet ? hosting.fittingSize : managerSize)
        hosting.appearance = renderAppearance
        let window = PreviewWindow(
            contentRect: hosting.frame,
            styleMask: isSheet ? .borderless : [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        if !isSheet { configureManagerWindow(window) }
        window.contentView = hosting
        window.appearance = renderAppearance
        window.orderFrontRegardless()
        if !isSheet { window.setContentSize(managerSize) }
        application.setActivationPolicy(.prohibited)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) {
            guard isSheet || hosting.bounds.size == managerSize else {
                fputs("Unexpected manager snapshot size: \(hosting.bounds.size), expected \(managerSize)\n", stderr)
                exit(1)
            }
            hosting.layoutSubtreeIfNeeded()
            guard let bitmap = hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds) else {
                fputs("cannot allocate manager bitmap\n", stderr)
                application.terminate(nil)
                return
            }
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            if let data = bitmap.representation(using: .png, properties: [:]) {
                writePreview(data, output: output)
            }
            removePreview(scratch)
            application.terminate(nil)
        }
        application.run()
        withExtendedLifetime(window) {}
    }

    private static var renderAppearance: NSAppearance? {
        NSAppearance(named: CommandLine.arguments.contains("--light") ? .aqua : .darkAqua)
    }

    /// Explicit sample mode is isolated from user data, installed browsers and
    /// process monitoring. Populated tables stay reproducible in CI screenshots.
    @MainActor
    private static func renderStore(in scratch: URL) -> InstanceStore {
        let samples = CommandLine.arguments.contains("--sample-data")
        let store = InstanceStore(applicationDirectory: scratch, discoverSystemBrowsers: !samples,
                                  monitorProcesses: false)
        guard samples else { return store }
        let chrome = BrowserRuntime(name: "Google Chrome", version: "152.0.7977.83", architecture: "macos-arm64",
                                    executablePath: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                                    source: .system, browserKind: .chrome)
        let testing = BrowserRuntime(name: "Chrome for Testing", version: "151.0.7922.77", architecture: "macos-arm64",
                                     executablePath: scratch.appendingPathComponent("Runtimes/Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing").path,
                                     source: .managed, browserKind: .chromeForTesting)
        store.runtimes = [chrome, testing]
        store.settings.defaultRuntimeID = chrome.id
        store.availableVersions = [MirrorVersion(version: testing.version, artifacts: [])]
        let pluginVersion = ExtensionInstaller.bundledVersion() ?? "0.2.4"
        let managed = BrowserPlugin(name: ExtensionInstaller.extensionName, version: pluginVersion,
                                    path: ExtensionInstaller.pluginsRoot(applicationDirectory: scratch)
                                        .appendingPathComponent("yakit-browser-agent/\(pluginVersion)").path,
                                    manifestVersion: 3, pinToToolbar: true)
        let custom = BrowserPlugin(name: "示例本地调试插件", version: "1.0.0",
                                   path: scratch.appendingPathComponent("SampleExtension").path,
                                   manifestVersion: 3, pinToToolbar: false)
        // Give the gallery the same asynchronous manifest-loading path as a
        // real installation, including permissions too long for equal columns.
        for plugin in [managed, custom] {
            let directory = URL(fileURLWithPath: plugin.path, isDirectory: true)
            let permissions = plugin.id == managed.id
                ? ["activeTab", "alarms", "declarativeNetRequest", "storage", "tabs", "webRequestAuthProvider"]
                : ["storage"]
            do {
                try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
                let manifest: [String: Any] = ["manifest_version": 3, "name": plugin.name,
                                               "version": plugin.version, "permissions": permissions]
                try JSONSerialization.data(withJSONObject: manifest).write(to: directory.appendingPathComponent("manifest.json"))
            } catch {
                fputs("Cannot prepare preview plugin: \(error)\n", stderr)
                exit(1)
            }
        }
        store.plugins = [managed, custom]
        store.settings.defaultPluginIDs = [managed.id, custom.id]
        store.extensionManifest = ExtensionManifest(latest: managed.version, updatedAt: "2026-09-16", versions: [])
        store.extensionStatusMessage = "内置插件随 YTray 更新；本地插件独立管理。"
        for index in 0..<3 {
            let running = index == 0
            let title = ["示例 · 本地调试控制台", "示例 · 登录流程检查", "示例 · 项目文档"][index]
            let thumbnail = renderSampleThumbnail(in: scratch, name: "console-\(index)", title: title,
                                                  accent: [.systemOrange, .systemBlue, .systemGreen][index])
            let runtime = running ? chrome : testing
            store.instances.append(BrowserInstance(
                name: "示例身份 \(index + 1)", runtimeID: runtime.id, runtimeName: runtime.displayTitle,
                runtimeVersion: runtime.version, runtimeKind: runtime.kind, runtimeSource: runtime.source,
                mode: .quick, processID: running ? 9527 : 0, debugPort: 9222 + index,
                profilePath: scratch.appendingPathComponent("Profiles/sample-\(index)").path,
                startURL: "chrome://newtab", status: running ? .running : .stopped,
                thumbnailPath: thumbnail?.path, thumbnailUpdatedAt: Date(), lastPageTitle: title,
                dockBadge: DockBadgeLabel.defaultLabel(for: index + 1),
                settingsSnapshot: store.settings, pluginIDs: store.settings.defaultPluginIDs
            ))
        }
        return store
    }

    private static func renderSampleThumbnail(
        in directory: URL,
        name: String,
        title: String,
        accent: NSColor
    ) -> URL? {
        let size = NSSize(width: 640, height: 360)
        let image = NSImage(size: size)
        image.lockFocus()
        NSColor(calibratedWhite: 0.10, alpha: 1).setFill()
        NSRect(origin: .zero, size: size).fill()
        NSColor(calibratedWhite: 0.17, alpha: 1).setFill()
        NSRect(x: 0, y: 312, width: 640, height: 48).fill()
        accent.setFill()
        NSBezierPath(roundedRect: NSRect(x: 28, y: 54, width: 584, height: 218), xRadius: 18, yRadius: 18).fill()
        NSColor.white.withAlphaComponent(0.92).setFill()
        NSBezierPath(roundedRect: NSRect(x: 52, y: 82, width: 536, height: 160), xRadius: 12, yRadius: 12).fill()
        NSString(string: title).draw(
            at: NSPoint(x: 52, y: 322),
            withAttributes: [
                .font: NSFont.systemFont(ofSize: 17, weight: .semibold),
                .foregroundColor: NSColor.white,
            ]
        )
        NSString(string: "页面内容自动缩略图").draw(
            at: NSPoint(x: 178, y: 148),
            withAttributes: [
                .font: NSFont.systemFont(ofSize: 22, weight: .bold),
                .foregroundColor: NSColor.darkGray,
            ]
        )
        image.unlockFocus()
        guard let tiff = image.tiffRepresentation,
              let bitmap = NSBitmapImageRep(data: tiff),
              let data = bitmap.representation(using: .jpeg, properties: [.compressionFactor: 0.72]) else {
            return nil
        }
        let output = directory.appendingPathComponent("\(name).jpg")
        do {
            try data.write(to: output, options: .atomic)
            return output
        } catch {
            return nil
        }
    }

    @MainActor
    private static func smokeBrowser(application: NSApplication, executablePath: String) {
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-browser-smoke-\(UUID().uuidString)", isDirectory: true)
        let runtime = BrowserRuntime(name: "Smoke Chrome", version: "local",
                                     architecture: RuntimeInstaller.platform,
                                     executablePath: executablePath, source: .local)
        var settings = LaunchSettings()
        settings.homeURL = "data:text/html,%3Ctitle%3EYTray%20Smoke%3C/title%3E%3Ch1%3EYTray%3C/h1%3E"
        settings.debugPort = 17_777
        application.setActivationPolicy(.prohibited)
        Task { @MainActor in
            do {
                let launched = try BrowserLauncher.launch(
                    runtime: runtime,
                    mode: .isolated,
                    settings: settings,
                    plugins: [],
                    applicationDirectory: scratch,
                    ordinal: 1,
                    dockBadge: "A"
                )
                var succeeded = false
                do {
                    guard await BrowserDevTools.waitUntilReady(
                        debugPort: launched.instance.debugPort,
                        attempts: 60
                    ) else {
                        throw YTrayError.launchFailed("浏览器调试端口未就绪")
                    }
                    try await BrowserDevTools.navigate(
                        debugPort: launched.instance.debugPort,
                        to: settings.homeURL
                    )
                    let title = await BrowserDevTools.currentPageTitle(
                        debugPort: launched.instance.debugPort,
                        attempts: 30
                    )
                    let image = try await ScreenshotService.capture(
                        debugPort: launched.instance.debugPort,
                        instanceID: launched.instance.id,
                        outputDirectory: scratch.appendingPathComponent("Screenshots", isDirectory: true)
                    )
                    let attributes = try FileManager.default.attributesOfItem(atPath: image.path)
                    let size = (attributes[.size] as? NSNumber)?.intValue ?? 0
                    let thumbnail = try await ScreenshotService.captureThumbnail(
                        debugPort: launched.instance.debugPort,
                        instanceID: launched.instance.id,
                        outputURL: InstanceThumbnailStorage.thumbnailURL(
                            for: launched.instance.id,
                            applicationDirectory: scratch
                        )
                    )
                    let thumbnailAttributes = try FileManager.default.attributesOfItem(atPath: thumbnail.path)
                    let thumbnailSize = (thumbnailAttributes[.size] as? NSNumber)?.intValue ?? 0
                    guard title == "YTray Smoke" else {
                        throw YTrayError.launchFailed("页面标题验证失败：\(title ?? "missing")")
                    }
                    guard size > 0, thumbnailSize > 0 else {
                        throw YTrayError.launchFailed(
                            "截图验证失败：screenshot=\(size) thumbnail=\(thumbnailSize)"
                        )
                    }
                    let runningApp = NSRunningApplication(
                        processIdentifier: launched.instance.processID
                    )
                    print("browser smoke passed: pid=\(launched.instance.processID) port=\(launched.instance.debugPort) badge=A bundle=\(runningApp?.bundleIdentifier ?? "missing") name=\(runningApp?.localizedName ?? "missing") title=\(title ?? "missing") screenshot=\(size) bytes thumbnail=\(thumbnailSize) bytes")
                    succeeded = true
                } catch {
                    fputs("browser smoke failed: \(error.localizedDescription)\n", stderr)
                    let log = scratch.appendingPathComponent("Logs/\(launched.instance.id.uuidString).log")
                    do { fputs(try String(contentsOf: log, encoding: .utf8), stderr) }
                    catch { DiagnosticLog.error("smoke.log", error) }
                }
                launched.process.terminate()
                for _ in 0..<30 {
                    guard Darwin.kill(launched.instance.processID, 0) == 0 else { break }
                    do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
                }
                removePreview(scratch)
                exit(succeeded ? 0 : 1)
            } catch {
                fputs("browser smoke failed: \(error.localizedDescription)\n", stderr)
                removePreview(scratch)
                exit(1)
            }
        }
        application.run()
    }

    @MainActor
    private static func smokeLaunchState(application: NSApplication, executablePath: String) {
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("ytray-launch-state-smoke-\(UUID().uuidString)", isDirectory: true)
        let runtime = BrowserRuntime(name: "Smoke Chrome", version: "local",
                                     architecture: RuntimeInstaller.platform,
                                     executablePath: executablePath, source: .local)
        let store = InstanceStore(applicationDirectory: scratch, discoverSystemBrowsers: false)
        store.runtimes = [runtime]
        store.settings.defaultRuntimeID = runtime.id
        store.settings.homeURL = "data:text/html,<title>Launch State Ready</title><h1>Ready</h1>"
        store.settings.debugPort = 17_781
        application.setActivationPolicy(.prohibited)

        store.launch(mode: .quick)
        Task { @MainActor in
            guard store.isLaunching, store.launchPhase == .waiting else {
                fputs("launch state smoke failed: loading state was not visible immediately\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }
            var initialLaunchReady = false
            for _ in 0..<180 {
                if store.launchPhase == .succeeded {
                    initialLaunchReady = true
                    break
                }
                if store.errorMessage != nil { break }
                do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
            }
            guard initialLaunchReady, let original = store.runningInstances.first else {
                fputs("launch state smoke failed: \(store.errorMessage ?? "browser did not become ready")\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }

            var capturedThumbnail: String?
            for _ in 0..<80 {
                capturedThumbnail = store.runningInstances.first(where: { $0.id == original.id })?.thumbnailPath
                if let capturedThumbnail,
                   FileManager.default.fileExists(atPath: capturedThumbnail) { break }
                do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
            }
            guard let capturedThumbnail,
                  FileManager.default.fileExists(atPath: capturedThumbnail) else {
                fputs("launch state smoke failed: automatic thumbnail was not captured\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }

            let originalIdentity = (original.id, original.name, original.profilePath, original.dockBadge)
            store.stop(original)
            var history: BrowserInstance?
            for _ in 0..<60 {
                history = store.historyInstances.first(where: { $0.id == original.id })
                if history != nil { break }
                do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
            }
            guard let history else {
                fputs("launch state smoke failed: stopped instance did not enter history\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }
            guard history.thumbnailPath == capturedThumbnail,
                  FileManager.default.fileExists(atPath: capturedThumbnail) else {
                fputs("launch state smoke failed: history did not retain its thumbnail\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }

            store.restoreHistory(history)
            guard store.isLaunching, store.restoringInstanceID == history.id else {
                fputs("launch state smoke failed: restore did not enter loading state\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }
            var restoredReady = false
            for _ in 0..<180 {
                if store.launchPhase == .succeeded {
                    restoredReady = true
                    break
                }
                if store.errorMessage != nil { break }
                do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
            }
            guard restoredReady, let restored = store.runningInstances.first,
                  restored.id == originalIdentity.0,
                  restored.name == originalIdentity.1,
                  restored.profilePath == originalIdentity.2,
                  restored.dockBadge == originalIdentity.3 else {
                fputs("launch state smoke failed: restored instance did not inherit identity/profile/badge\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }
            let restoredTitle = await BrowserDevTools.currentPageTitle(
                debugPort: restored.debugPort,
                attempts: 30
            )
            guard restoredTitle == "Launch State Ready" else {
                fputs("launch state smoke failed: last tab was not restored (title=\(restoredTitle ?? "missing"), savedURL=\(restored.lastPageURL ?? "missing"))\n", stderr)
                await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
                return
            }
            print("launch+restore state smoke passed: loading -> succeeded -> history -> restored id=\(restored.id) badge=\(restored.dockBadge ?? "missing") title=\(restoredTitle ?? "missing")")
            await cleanupLaunchStateSmoke(store: store, scratch: scratch, application: application)
        }
        application.run()
    }

    @MainActor
    private static func cleanupLaunchStateSmoke(
        store: InstanceStore,
        scratch: URL,
        application: NSApplication
    ) async {
        let running = store.runningInstances
        let processIDs = running.map(\.processID).filter { $0 > 0 }
        for instance in running { store.stop(instance) }

        for _ in 0..<50 {
            if processIDs.allSatisfy({ Darwin.kill($0, 0) != 0 }) { break }
            do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
        }
        for processID in processIDs where Darwin.kill(processID, 0) == 0 {
            Darwin.kill(processID, SIGTERM)
        }
        for _ in 0..<20 {
            if processIDs.allSatisfy({ Darwin.kill($0, 0) != 0 }) { break }
            do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
        }
        for processID in processIDs where Darwin.kill(processID, 0) == 0 {
            Darwin.kill(processID, SIGKILL)
        }
        for _ in 0..<20 {
            if processIDs.allSatisfy({ Darwin.kill($0, 0) != 0 }) { break }
            do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
        }

        removePreview(scratch)
        application.terminate(nil)
    }
}
