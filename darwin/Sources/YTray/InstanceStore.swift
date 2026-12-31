import AppKit
import Combine
import Foundation
import Darwin

@MainActor
final class InstanceStore: NSObject, ObservableObject {
    @Published var runtimes: [BrowserRuntime] = []
    @Published var plugins: [BrowserPlugin] = []
    @Published private(set) var pluginUndo: [UUID: BrowserPlugin] = [:]
    @Published var instances: [BrowserInstance] = []
    @Published var activities: [IdentityActivity] = []
    var sessions: [BrowserActivitySession.Key: BrowserActivitySession] = [:]
    @Published var settings = LaunchSettings()
    @Published private(set) var templates: [IdentityTemplate] = []

    @Published var availableVersions: [MirrorVersion] = []
    @Published var isInstalling = false
    @Published var activityMessage = ""
    @Published var runtimeInstallProgress: RuntimeInstallProgress?
    @Published var errorMessage: String?
    @Published var extensionManifest: ExtensionManifest?
    @Published var isInstallingExtension = false
    @Published var extensionStatusMessage = ""
    @Published private(set) var launchPhase: BrowserLaunchPhase = .idle
    @Published private(set) var launchMessage = ""
    @Published private(set) var launchingMode: LaunchMode?
    @Published private(set) var launchingUsesProxy: Bool?
    @Published private(set) var restoringInstanceID: UUID?
    @Published var proxyCheckPhase: ProxyCheckPhase = .idle
    @Published var proxyCheckMessage = ""
    @Published var proxyCheckReport: ProxyCheckReport?
    @Published var proxyReports: [UUID: ProxyCheckReport] = [:]
    @Published private(set) var isMCPAvailable = false
    @Published private(set) var mcpStatusMessage = "等待 MCP 服务启动"

    lazy var systemControl = SystemControlController(applicationDirectory: applicationDirectory)

    let applicationDirectory: URL
    var confirmLaunchWithoutPlugins: (ExtensionLaunchPrompt) -> Bool = { $0.present() }
    private let browserProcessLauncher: URL?
    private var discardingLaunchID: UUID?
    private let stateURL: URL
    private var processes: [UUID: Process] = [:]
    private var environmentSessions: [UUID: BrowserEnvironmentSession] = [:]
    private let stateWriter = StateWriter()
    private var timer: Timer?
    private var titleRefreshInFlight = false
    private var thumbnailCapturesInFlight: Set<UUID> = []
    private var lastThumbnailAttempt: [UUID: Date] = [:]
    private var launchToken: UUID?
    private(set) var launchingInstanceID: UUID?
    var proxyCheckToken: UUID?
    private var yakitLaunchApprovals: [UUID: YakitLaunchApproval] = [:]
    private var mcpServer: MCPServer?

    private static let thumbnailRefreshInterval: TimeInterval = 12
    private static let yakitLaunchApprovalLifetime: TimeInterval = 120
    private static var applicationDirectoryName: String { AppEnvironment.applicationDirectoryName }
    private static let legacyApplicationDirectoryName = ["Instance", "Dock"].joined()

    var isLaunching: Bool {
        launchPhase == .preparing || launchPhase == .waiting
    }

    func setMCPStatus(available: Bool, message: String) {
        isMCPAvailable = available
        mcpStatusMessage = message
    }

    func startMCPService() -> Bool {
        if mcpServer == nil { mcpServer = MCPServer(store: self) }
        return mcpServer?.start() ?? false
    }

    func stopMCPService() {
        mcpServer?.stop()
        mcpServer = nil
        setMCPStatus(available: false, message: "MCP 服务已停止，可随时重新启动")
    }

    func setMCPAutoStart(_ enabled: Bool) {
        guard settings.mcpAutoStart != enabled else { return }
        settings.mcpAutoStart = enabled
        saveSettings()
    }

    func rememberYakitLaunch(_ instanceID: UUID, now: Date = Date()) {
        guard settings.autoConnectYakit else { return }
        yakitLaunchApprovals[instanceID] = YakitLaunchApproval(
            expiresAt: now.addingTimeInterval(Self.yakitLaunchApprovalLifetime)
        )
    }

    func claimYakitLaunch(_ instanceID: UUID, requestID: String, now: Date = Date())
        -> (approved: Bool, reason: String) {
        guard settings.autoConnectYakit else { return (false, "disabled") }
        guard var approval = yakitLaunchApprovals[instanceID] else { return (false, "not_found") }
        guard now <= approval.expiresAt else {
            yakitLaunchApprovals[instanceID] = nil
            return (false, "expired")
        }
        guard instances.contains(where: { $0.id == instanceID && $0.status == .running }) else {
            yakitLaunchApprovals[instanceID] = nil
            return (false, "not_running")
        }
        if approval.requestID == nil {
            approval.requestID = requestID
            yakitLaunchApprovals[instanceID] = approval
            return (true, "")
        }
        return approval.requestID == requestID ? (true, "") : (false, "already_claimed")
    }

    private struct YakitLaunchApproval {
        let expiresAt: Date
        var requestID: String?
    }

    init(
        applicationDirectory: URL? = nil,
        discoverSystemBrowsers: Bool = true,
        legacyApplicationDirectory: URL? = nil,
        browserProcessLauncher: URL? = nil,
        monitorProcesses: Bool = true
    ) {
        let usesDefaultApplicationDirectory = applicationDirectory == nil
        let supportDirectory = FileManager.default.urls(
            for: .applicationSupportDirectory,
            in: .userDomainMask
        )[0]
        let base = applicationDirectory ?? supportDirectory
            .appendingPathComponent(Self.applicationDirectoryName, isDirectory: true)
        let legacyBase = legacyApplicationDirectory ?? (applicationDirectory == nil && !AppEnvironment.isDevelopmentBuild
            ? supportDirectory.appendingPathComponent(Self.legacyApplicationDirectoryName, isDirectory: true)
            : nil)
        if let legacyBase {
            Self.moveLegacyApplicationDirectoryIfNeeded(from: legacyBase, to: base)
        }
        self.applicationDirectory = base
        self.browserProcessLauncher = browserProcessLauncher
        self.stateURL = base.appendingPathComponent("state.json")
        super.init()
        do { try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true) }
        catch { report(error) }
        load()
        if let legacyBase {
            rewriteManagedPaths(from: legacyBase, to: base)
        }
        if usesDefaultApplicationDirectory && AppEnvironment.bundledExtensionAutoInstallEnabled {
            installBundledExtensionIfNeeded()
        }
        if discoverSystemBrowsers { refreshSystemBrowsers() }
        refreshProcessStates()
        NotificationCenter.default.addObserver(self, selector: #selector(processDidTerminate(_:)),
                                               name: .ytrayProcessDidTerminate, object: nil)
        if monitorProcesses {
            for instance in runningInstances where instance.settingsSnapshot?.environment?.needsSession == true {
                Task { [weak self] in
                    do { try await self?.connectEnvironment(instance) }
                    catch { DiagnosticLog.error("browser.environment.restore", error) }
                }
            }
            timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
                Task { @MainActor [weak self] in self?.refreshTimerFired() }
            }
        }
        DiagnosticLog.info(
            "store.ready",
            "state loaded; runtimes=\(runtimes.count); plugins=\(plugins.count); instances=\(instances.count)"
        )
    }

    deinit {
        stateWriter.flush()
        timer?.invalidate()
        for session in environmentSessions.values { session.stop() }
        NotificationCenter.default.removeObserver(self)
    }

    private static func moveLegacyApplicationDirectoryIfNeeded(from legacy: URL, to current: URL) {
        let fileManager = FileManager.default
        guard legacy.standardizedFileURL != current.standardizedFileURL,
              !fileManager.fileExists(atPath: current.path),
              fileManager.fileExists(atPath: legacy.path) else { return }
        do {
            try fileManager.createDirectory(
                at: current.deletingLastPathComponent(),
                withIntermediateDirectories: true
            )
            try fileManager.moveItem(at: legacy, to: current)
        } catch {
            // Keep startup usable even if a preview-version directory cannot be moved.
            // The new directory will be created below and the original data remains untouched.
            DiagnosticLog.error("state.migration", error)
        }
    }

    private func rewriteManagedPaths(from legacy: URL, to current: URL) {
        let oldPrefix = legacy.standardizedFileURL.path
        let newPrefix = current.standardizedFileURL.path
        guard oldPrefix != newPrefix else { return }
        var changed = false

        func migratedPath(_ path: String) -> String {
            guard path == oldPrefix || path.hasPrefix(oldPrefix + "/") else { return path }
            changed = true
            return newPrefix + path.dropFirst(oldPrefix.count)
        }

        for index in runtimes.indices {
            runtimes[index].executablePath = migratedPath(runtimes[index].executablePath)
        }
        for index in plugins.indices {
            plugins[index].path = migratedPath(plugins[index].path)
        }
        for index in instances.indices {
            instances[index].profilePath = migratedPath(instances[index].profilePath)
            if let path = instances[index].thumbnailPath {
                instances[index].thumbnailPath = migratedPath(path)
            }
            if let path = instances[index].lastScreenshotPath {
                instances[index].lastScreenshotPath = migratedPath(path)
            }
        }
        if changed { save(deferred: true) }
    }

    var runningInstances: [BrowserInstance] { instances.filter { $0.status == .running } }
    var historyInstances: [BrowserInstance] { instances.filter { $0.status != .running } }
    var systemRuntimes: [BrowserRuntime] {
        runtimes.filter(\.isSystemEnvironment).sorted { $0.displayTitle < $1.displayTitle }
    }
    var managedRuntimes: [BrowserRuntime] {
        runtimes.filter { $0.source == .managed }.sorted { $0.createdAt > $1.createdAt }
    }
    var localBrowserRuntimes: [BrowserRuntime] {
        runtimes.filter { $0.source != .managed }.sorted { $0.displayTitle < $1.displayTitle }
    }
    var defaultRuntime: BrowserRuntime? {
        runtimes.first(where: { $0.id == settings.defaultRuntimeID }) ?? systemRuntimes.first ?? runtimes.first
    }

    func refreshManifest(fetch: () async throws -> [MirrorVersion] = RuntimeInstaller.fetchVersions) async {
        do {
            let versions = try await fetch()
            try Task.checkCancellation()
            availableVersions = versions
        } catch {
            guard !AsyncCancellation.isExpected(error) else { return }
            report(error)
        }
    }

    func install(version: MirrorVersion) async {
        guard !isInstalling else { return }
        isInstalling = true
        errorMessage = nil
        runtimeInstallProgress = nil
        activityMessage = "正在连接下载镜像…"
        defer { isInstalling = false }
        do {
            let runtime = try await RuntimeInstaller.install(
                version: version,
                into: applicationDirectory
            ) { [weak self] value in
                Task { @MainActor in
                    guard let self, self.isInstalling else { return }
                    self.runtimeInstallProgress = value
                    self.activityMessage = value.message
                }
            }
            _ = upsert(runtime)
            activityMessage = "Chrome for Testing \(version.version) 安装完成"
        } catch {
            if AsyncCancellation.isExpected(error) {
                activityMessage = "浏览器安装已取消"
                return
            }
            report(error)
            activityMessage = error.localizedDescription
        }
    }

    /// The managed Yakit extension, if installed under the application's Plugins root.
    /// Matched by extension name + managed path so upgrades keep pointing at it.
    var managedExtension: BrowserPlugin? {
        let prefix = ExtensionInstaller.pluginsRoot(applicationDirectory: applicationDirectory).path
        return plugins.first {
            $0.name == ExtensionInstaller.extensionName && $0.path.hasPrefix(prefix)
        }
    }

    var availableExtensionUpdate: ExtensionReleaseVersion? {
        let installedVersion = managedExtension?.version
        let bundledVersion = ExtensionInstaller.bundledExtension?.version
        return extensionManifest?.versions.first { release in
            ExtensionInstaller.enterpriseArtifact(of: release) != nil
                && ExtensionInstaller.compareVersions(release.version, installedVersion) == .orderedDescending
                && ExtensionInstaller.compareVersions(release.version, bundledVersion) == .orderedDescending
        }
    }

    var isExtensionUpdateAvailable: Bool { availableExtensionUpdate != nil }

    func refreshExtensionManifest(fetch: () async throws -> ExtensionManifest = ExtensionInstaller.fetchManifest) async {
        extensionStatusMessage = "正在获取插件版本…"
        do {
            let manifest = try await fetch()
            try Task.checkCancellation()
            extensionManifest = manifest
            extensionStatusMessage = ""
        } catch {
            guard !AsyncCancellation.isExpected(error) else {
                extensionStatusMessage = ""
                return
            }
            extensionStatusMessage = error.localizedDescription
            report(error)
        }
    }

    func installExtension(version: ExtensionReleaseVersion? = nil) async {
        guard !isInstallingExtension else { return }
        guard let target = version ?? availableExtensionUpdate else {
            if installBundledExtensionIfNeeded(force: true) { return }
            report(YTrayError.extensionInstallFailed("没有可安装的插件版本，请先刷新插件清单"))
            return
        }
        isInstallingExtension = true
        errorMessage = nil
        extensionStatusMessage = "正在下载并校验 Yakit 插件 \(target.version)…"
        defer { isInstallingExtension = false }
        do {
            let directory = try await ExtensionInstaller.install(version: target, into: applicationDirectory)
            registerManagedExtension(directory: directory)
            ExtensionInstaller.clearManagedExtensionRemoved(applicationDirectory: applicationDirectory)
            ExtensionInstaller.cleanupOldVersions(applicationDirectory: applicationDirectory, installedVersion: target.version)
            extensionStatusMessage = "Yakit 插件 \(target.version) 安装完成"
            DiagnosticLog.info("extension.install", "installed Yakit Browser Agent \(target.version)")
        } catch {
            report(error)
            extensionStatusMessage = error.localizedDescription
        }
    }

    /// Upserts the extracted managed-extension directory. Unlike addPlugin this keeps the
    /// previous plugin id on upgrades so settings.defaultPluginIDs stays valid.
    private func registerManagedExtension(directory: URL) {
        do {
            let data = try Data(contentsOf: directory.appendingPathComponent("manifest.json"))
            let manifest = try JSONDecoder().decode(PluginManifest.self, from: data)
            var previous = managedExtension
            if previous == nil, let index = plugins.firstIndex(where: { $0.path == directory.path }) {
                previous = plugins[index]
            }
            var plugin = BrowserPlugin(name: manifest.name, version: manifest.version,
                                       path: directory.path, manifestVersion: manifest.manifestVersion)
            if let previous {
                plugin.id = previous.id
                plugin.enabled = previous.enabled
                plugin.pinToToolbar = previous.pinToToolbar ?? true
                plugin.createdAt = previous.createdAt
                if let index = plugins.firstIndex(where: { $0.id == previous.id }) {
                    plugins[index] = plugin
                } else {
                    plugins.append(plugin)
                }
            } else {
                plugin.pinToToolbar = true
                plugins.removeAll { $0.path == directory.path }
                plugins.append(plugin)
            }
            synchronizeDefaultPluginIDs()
            save()
        } catch {
            report(YTrayError.invalidPlugin(directory.path))
        }
    }

    @discardableResult
    func addLocalRuntime(selectedURL: URL) -> BrowserRuntime? {
        guard let runtime = SystemBrowserDiscovery.inspect(selectedURL: selectedURL) else {
            report(YTrayError.invalidExecutable(selectedURL.path)); return nil
        }
        return upsert(runtime)
    }

    func refreshSystemBrowsers() {
        let discovered = SystemBrowserDiscovery.discover()
        let discoveredPaths = Set(discovered.map(\.executablePath))
        runtimes.removeAll { runtime in
            runtime.source == .system && !discoveredPaths.contains(runtime.executablePath)
        }
        for runtime in discovered { _ = upsert(runtime, persist: false) }
        if settings.defaultRuntimeID == nil
            || !runtimes.contains(where: { $0.id == settings.defaultRuntimeID }) {
            settings.defaultRuntimeID = systemRuntimes.first?.id ?? runtimes.first?.id
        }
        save()
    }

    func removeRuntime(_ runtime: BrowserRuntime) {
        guard !runningInstances.contains(where: { $0.runtimeID == runtime.id }) else {
            report(YTrayError.launchFailed("该运行时仍有实例正在运行")); return
        }
        runtimes.removeAll { $0.id == runtime.id }
        if settings.defaultRuntimeID == runtime.id { settings.defaultRuntimeID = runtimes.first?.id }
        save()
    }

    @discardableResult
    func uninstallRuntime(_ runtime: BrowserRuntime) -> Bool {
        guard runtime.source == .managed else { return false }
        guard !runningInstances.contains(where: { $0.runtimeID == runtime.id }) else {
            report(NSError(domain: "YTray", code: 1, userInfo: [
                NSLocalizedDescriptionKey: "该浏览器仍有实例正在运行，请先停止实例"
            ])); return false
        }
        do {
            let runtimesRoot = applicationDirectory.appendingPathComponent("Runtimes", isDirectory: true)
                .standardizedFileURL.path + "/"
            let installation = applicationDirectory
                .appendingPathComponent("Runtimes/\(runtime.version)/\(RuntimeInstaller.platform)", isDirectory: true)
                .standardizedFileURL
            let installationPrefix = installation.path + "/"
            guard installationPrefix.hasPrefix(runtimesRoot),
                  URL(fileURLWithPath: runtime.executablePath).standardizedFileURL.path.hasPrefix(installationPrefix) else {
                throw NSError(domain: "YTray", code: 2, userInfo: [
                    NSLocalizedDescriptionKey: "浏览器不在 YTray 管理的安装目录中"
                ])
            }
            if FileManager.default.fileExists(atPath: installation.path) {
                try FileManager.default.removeItem(at: installation)
            }
            let versionDirectory = installation.deletingLastPathComponent()
            if FileManager.default.fileExists(atPath: versionDirectory.path),
               try FileManager.default.contentsOfDirectory(atPath: versionDirectory.path).isEmpty {
                try FileManager.default.removeItem(at: versionDirectory)
            }
            removeRuntime(runtime)
            DiagnosticLog.info("runtime.uninstall", "uninstalled Chrome for Testing \(runtime.version)")
            return true
        } catch {
            report(error)
            return false
        }
    }

    func addPlugin(directory: URL) {
        _ = addPlugins(directories: [directory])
    }

    @discardableResult
    func addPlugins(directories roots: [URL]) -> Int {
        var count = 0
        for directory in Self.discoverPluginDirectories(in: roots) {
            do {
                let data = try Data(contentsOf: directory.appendingPathComponent("manifest.json"))
                let manifest = try JSONDecoder().decode(PluginManifest.self, from: data)
                let normalizedPath = directory.standardizedFileURL.path
                let existing = plugins.first { URL(fileURLWithPath: $0.path).standardizedFileURL.path == normalizedPath }
                var plugin = BrowserPlugin(name: manifest.name, version: manifest.version, path: normalizedPath,
                                           manifestVersion: manifest.manifestVersion)
                if let existing {
                    plugin.id = existing.id
                    plugin.enabled = existing.enabled
                    plugin.pinToToolbar = existing.pinToToolbar
                    plugin.createdAt = existing.createdAt
                    if let index = plugins.firstIndex(where: { $0.id == existing.id }) {
                        plugins[index] = plugin
                    }
                } else {
                    let managedRoot = ExtensionInstaller.pluginsRoot(applicationDirectory: applicationDirectory)
                        .standardizedFileURL.path + "/"
                    plugin.pinToToolbar = manifest.name == ExtensionInstaller.extensionName
                        && (normalizedPath + "/").hasPrefix(managedRoot)
                    plugins.append(plugin)
                }
                count += 1
            } catch { continue }
        }
        guard count > 0 else {
            report(YTrayError.invalidPlugin(roots.first?.path ?? "未选择目录")); return 0
        }
        errorMessage = nil
        synchronizeDefaultPluginIDs()
        save()
        return count
    }

    static func discoverPluginDirectories(in roots: [URL]) -> [URL] {
        var pending = roots.map { ($0.standardizedFileURL, 0) }
        var visited = Set<String>()
        var found: [URL] = []
        while !pending.isEmpty && found.count < 256 && visited.count < 4_096 {
            let (directory, depth) = pending.removeFirst()
            guard visited.insert(directory.path).inserted else { continue }
            var isDirectory: ObjCBool = false
            guard FileManager.default.fileExists(atPath: directory.path, isDirectory: &isDirectory),
                  isDirectory.boolValue else { continue }
            if FileManager.default.fileExists(atPath: directory.appendingPathComponent("manifest.json").path) {
                found.append(directory); continue
            }
            guard depth < 5 else { continue }
            do {
                let children = try FileManager.default.contentsOfDirectory(
                    at: directory, includingPropertiesForKeys: [.isDirectoryKey, .isSymbolicLinkKey], options: [.skipsHiddenFiles]
                )
                for child in children {
                    do {
                        let values = try child.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
                        guard values.isDirectory == true, values.isSymbolicLink != true else { continue }
                        pending.append((child.standardizedFileURL, depth + 1))
                    } catch { DiagnosticLog.error("plugins.scan.item", error) }
                }
            } catch { DiagnosticLog.error("plugins.scan.directory", error) }
        }
        return found
    }

    @discardableResult
    private func installBundledExtensionIfNeeded(force: Bool = false) -> Bool {
        let previous = managedExtension
        guard ExtensionInstaller.shouldInstallBundledVersion(
            ExtensionInstaller.bundledVersion(),
            installedVersion: previous?.version,
            allowSameVersion: force
        ) else { return false }
        do {
            guard let bundled = try ExtensionInstaller.installBundled(
                into: applicationDirectory,
                ignoreOptOut: force,
                replaceExisting: force
            ) else { return false }
            registerManagedExtension(directory: bundled.directory)
            ExtensionInstaller.clearManagedExtensionRemoved(applicationDirectory: applicationDirectory)
            ExtensionInstaller.cleanupOldVersions(
                applicationDirectory: applicationDirectory,
                installedVersion: bundled.version
            )
            if let previous {
                if ExtensionInstaller.compareVersions(bundled.version, previous.version) == .orderedDescending {
                    extensionStatusMessage = "已从内置包升级 Yakit 插件 \(previous.version) → \(bundled.version)"
                } else {
                    extensionStatusMessage = "已重新准备内置 Yakit 插件 \(bundled.version)"
                }
            } else {
                extensionStatusMessage = "已准备内置 Yakit 插件 \(bundled.version)"
            }
            DiagnosticLog.info("extension.bundled", extensionStatusMessage)
            return true
        } catch {
            report(error)
            return false
        }
    }

    func setPluginOption(_ plugin: BrowserPlugin, pin: Bool, enabled: Bool) {
        guard var updated = plugins.first(where: { $0.id == plugin.id }) else { return }
        let original = pluginUndo[plugin.id] ?? updated
        if pin {
            updated.pinToToolbar = enabled
            if enabled { updated.enabled = true }
        } else {
            updated.enabled = enabled
            if !enabled { updated.pinToToolbar = false }
        }
        let restored = original.enabled == updated.enabled && (original.pinToToolbar == true) == (updated.pinToToolbar == true)
        pluginUndo[plugin.id] = restored ? nil : original
        updatePlugin(updated)
    }

    func undoPluginOptions() {
        for index in plugins.indices {
            guard let previous = pluginUndo[plugins[index].id] else { continue }
            plugins[index].enabled = previous.enabled
            plugins[index].pinToToolbar = previous.pinToToolbar
        }
        pluginUndo.removeAll()
        synchronizeDefaultPluginIDs()
        save()
    }

    func updatePlugin(_ plugin: BrowserPlugin) {
        guard let index = plugins.firstIndex(where: { $0.id == plugin.id }) else { return }
        plugins[index] = plugin
        synchronizeDefaultPluginIDs()
        save()
    }

    func removePlugin(_ plugin: BrowserPlugin) {
        // The bundled Yakit Browser Agent may be disabled, but remains managed by YTray.
        guard managedExtension?.id != plugin.id else { return }
        pluginUndo.removeValue(forKey: plugin.id)
        plugins.removeAll { $0.id == plugin.id }
        synchronizeDefaultPluginIDs()
        save()
    }

    private func synchronizeDefaultPluginIDs() {
        // The plugin-page switch is the single source of truth: an enabled local
        // extension is loaded by every newly-created non-isolated instance. The
        // custom wizard may still override this list for one launch only.
        settings.defaultPluginIDs = plugins.filter(\.enabled).map(\.id)
    }

    func launch(mode: LaunchMode, customSettings: LaunchSettings? = nil,
                customPluginIDs: [UUID]? = nil, restoring history: BrowserInstance? = nil,
                launchUsesProxy: Bool? = nil, identityName: String? = nil, tags: [String] = []) {
        guard !isLaunching else { return }
        let token = UUID()
        launchToken = token
        launchingMode = mode
        launchingUsesProxy = launchUsesProxy
        restoringInstanceID = history?.id
        launchMessage = "正在准备浏览器…"
        launchPhase = .preparing
        errorMessage = nil
        var configuration = customSettings ?? settings
        if mode == .isolated {
            configuration = LaunchSettings(
                defaultRuntimeID: configuration.defaultRuntimeID ?? settings.defaultRuntimeID,
                profileRootPath: configuration.profileRootPath
            )
        }
        if let history {
            configuration.defaultRuntimeID = history.runtimeID
            configuration.homeURL = history.startURL
            configuration.dockBadge = history.dockBadge ?? ""
        }
        let runtimeID = configuration.defaultRuntimeID ?? runtimes.first?.id
        guard let runtimeID, let runtime = runtimes.first(where: { $0.id == runtimeID }) else {
            finishLaunchFailure(YTrayError.noRuntime, token: token)
            return
        }
        let selectedIDs = customPluginIDs ?? configuration.defaultPluginIDs
        let selectedPlugins = plugins.filter { selectedIDs.contains($0.id) && $0.enabled }
        DiagnosticLog.info(
            "instance.launch",
            "requested runtime=\(runtime.displayTitle); version=\(runtime.versionLabel); mode=\(mode); proxy=\(!configuration.proxyServer.isEmpty); plugins=\(selectedPlugins.count); restoring=\(history != nil)"
        )
        do {
            let requestedBadge = (history?.dockBadge ?? configuration.dockBadge)
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let badge: String
            if requestedBadge.isEmpty {
                guard let available = nextAvailableDockBadge() else {
                    throw YTrayError.launchFailed("所有身份角标均已分配，请先移除不再使用的身份记录。")
                }
                badge = available
            } else {
                badge = try DockBadgeLabel.normalize(requestedBadge)
            }
            if instances.contains(where: { $0.dockBadge == badge && (history == nil || $0.status == .running) }) {
                throw YTrayError.launchFailed("角标 \(badge) 已被其他身份使用")
            }
            let result = try BrowserLauncher.launch(
                runtime: runtime,
                mode: mode,
                settings: configuration,
                plugins: selectedPlugins,
                applicationDirectory: applicationDirectory,
                ordinal: instances.count + 1,
                dockBadge: badge,
                restoring: history,
                configuredPlugins: plugins,
                launcherExecutable: browserProcessLauncher,
                profileRoot: resolveProfileRoot(configuration)
            )
            processes[result.instance.id] = result.process
            result.process.terminationHandler = { terminatedProcess in
                DispatchQueue.main.async {
                    NotificationCenter.default.post(name: .ytrayProcessDidTerminate,
                                                    object: terminatedProcess)
                }
            }
            if let history {
                instances.removeAll { $0.id == history.id }
            }
            var identity = result.instance
            identity.tags = history?.tags ?? tags
            if history == nil, let name = identityName?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty {
                identity.name = name
            }
            instances.insert(identity, at: 0)
            rememberYakitLaunch(result.instance.id)
            save()
            launchingInstanceID = result.instance.id
            launchMessage = "正在启动 \(runtime.displayTitle)…"
            launchPhase = .waiting
            DiagnosticLog.info(
                "instance.launch",
                "process created; instance=\(result.instance.id.uuidString); pid=\(result.instance.processID); debugPort=\(result.instance.debugPort)"
            )
            Task { await waitForBrowser(launch: result, token: token, runtime: runtime,
                                        configuration: configuration, selectedPlugins: selectedPlugins,
                                        history: history) }
        } catch {
            finishLaunchFailure(error, token: token)
        }
    }

    func launch(runtime: BrowserRuntime, mode: LaunchMode = .quick, rememberSelection: Bool) {
        var configuration = settings
        configuration.defaultRuntimeID = runtime.id
        if rememberSelection {
            settings.defaultRuntimeID = runtime.id
            save()
        }
        launch(mode: mode, customSettings: configuration)
    }

    func selectDefaultRuntime(_ runtime: BrowserRuntime) {
        guard runtimes.contains(where: { $0.id == runtime.id }) else { return }
        settings.defaultRuntimeID = runtime.id
        save()
        DiagnosticLog.info(
            "runtime.default",
            "selected \(runtime.displayTitle); version=\(runtime.versionLabel); source=\(runtime.source)"
        )
    }

    func launchConfigured(usePresetProxy: Bool) {
        guard let configuration = quickLaunchConfiguration(usePresetProxy: usePresetProxy) else { return }
        launch(
            mode: .quick,
            customSettings: configuration,
            launchUsesProxy: usePresetProxy
        )
    }

    func quickLaunchConfiguration(usePresetProxy: Bool) -> LaunchSettings? {
        var configuration = settings
        if usePresetProxy {
            guard rememberPresetProxy() != nil, let preset = currentProxyPreset else { return nil }
            configuration.applyProxy(preset)
        } else {
            configuration.applyProxy(nil)
        }
        return configuration
    }

    func restoreHistory(_ instance: BrowserInstance) {
        guard instance.status != .running else { return }
        var configuration = instance.settingsSnapshot ?? settings
        configuration.defaultRuntimeID = instance.runtimeID
        configuration.homeURL = instance.startURL
        configuration.dockBadge = instance.dockBadge ?? ""
        switch instance.nextNetwork {
        case .direct:
            configuration.applyProxy(nil)
        case .proxy(let id):
            guard let preset = settings.recentProxyPresets.first(where: { $0.id == id }) else {
                errorMessage = "所选代理已移除，请重新选择网络"
                return
            }
            configuration.applyProxy(preset)
        case nil:
            do { try configuration.restoreProxyCredentials(from: settings.recentProxyPresets) }
            catch { report(error); return }
        }
        if let flags = instance.nextFlags { configuration.additionalFlags = flags }
        let restoredPluginIDs = instance.nextPluginIDs ?? instance.pluginIDs ?? configuration.defaultPluginIDs
        launch(
            mode: instance.mode,
            customSettings: configuration,
            customPluginIDs: restoredPluginIDs,
            restoring: instance,
            launchUsesProxy: !configuration.proxyServer.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        )
    }

    func runtime(for instance: BrowserInstance) -> BrowserRuntime? {
        runtimes.first(where: { $0.id == instance.runtimeID })
    }

    func stop(_ instance: BrowserInstance) {
        Task { await archiveAndStop(instance) }
    }

    func removeHistory(_ instance: BrowserInstance) {
        guard instance.status != .running else { return }
        instances.removeAll { $0.id == instance.id }
        BrowserProcessIcon.remove(instanceID: instance.id, applicationDirectory: applicationDirectory)
        InstanceThumbnailStorage.removeThumbnail(for: instance, applicationDirectory: applicationDirectory)
        save()
    }

    func removeAllHistory() {
        let history = instances.filter { $0.status != .running }
        for instance in history {
            BrowserProcessIcon.remove(instanceID: instance.id, applicationDirectory: applicationDirectory)
            InstanceThumbnailStorage.removeThumbnail(for: instance, applicationDirectory: applicationDirectory)
        }
        instances.removeAll { $0.status != .running }
        save()
    }

    func renameHistory(_ instance: BrowserInstance, name: String) {
        guard instance.status != .running,
              let index = instances.firstIndex(where: { $0.id == instance.id }) else { return }
        let value = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !value.isEmpty else { return }
        guard instances[index].name != value, instances[index].status != .running else { return }
        instances[index].name = value
        record("修改名称", for: instance)
        save()
    }

    func activate(_ instance: BrowserInstance, targetID: String) async {
        guard runningInstances.contains(where: { $0.id == instance.id && $0.processID == instance.processID }) else { return }
        do {
            try await BrowserDevTools.activate(debugPort: instance.debugPort, targetID: targetID)
            if runningInstances.contains(where: { $0.id == instance.id && $0.processID == instance.processID }) { focus(instance) }
        } catch { report(error) }
    }

    func capture(_ instance: BrowserInstance, targetID: String? = nil) async {
        guard instance.status == .running else { return }
        do {
            let pictures = FileManager.default.urls(for: .picturesDirectory, in: .userDomainMask)[0]
                .appendingPathComponent(Self.applicationDirectoryName, isDirectory: true)
            let output = try await ScreenshotService.capture(debugPort: instance.debugPort,
                                                             instanceID: instance.id,
                                                             outputDirectory: pictures, targetID: targetID)
            if let index = instances.firstIndex(where: { $0.id == instance.id }) {
                instances[index].lastScreenshotPath = output.path
                record("保存截图", for: instance, category: .screenshot)
            }
            save()
            DiagnosticLog.info(
                "instance.capture",
                "captured instance=\(instance.id.uuidString); output=\(output.path)"
            )
            NSWorkspace.shared.activateFileViewerSelecting([output])
        } catch { report(error) }
    }

    func revealProfile(_ instance: BrowserInstance) {
        NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: instance.profilePath)])
    }

    func focus(_ instance: BrowserInstance) {
        NSRunningApplication(processIdentifier: instance.processID)?.activate(options: [.activateAllWindows])
    }

    func toggleTag(_ label: String, for instance: BrowserInstance) {
        guard let index = instances.firstIndex(where: { $0.id == instance.id }) else { return }
        var tags = instances[index].tags ?? []
        if tags.contains(label) { tags.removeAll { $0 == label } }
        else { tags.append(label) }
        instances[index].tags = tags
        record("更新标签", for: instance)
        save()
    }

    func setNextPlugin(_ plugin: BrowserPlugin, enabled: Bool, for instance: BrowserInstance) {
        guard instance.mode != .isolated, plugin.enabled,
              let index = instances.firstIndex(where: { $0.id == instance.id }) else { return }
        let old = instance.pluginIDs ?? instance.settingsSnapshot?.defaultPluginIDs ?? []
        var ids = instances[index].nextPluginIDs ?? old
        ids.removeAll { $0 == plugin.id }
        if enabled { ids.append(plugin.id) }
        instances[index].nextPluginIDs = Set(ids) == Set(old) ? nil : ids
        record("更改插件配置", for: instance)
        save()
    }

    func setNextFlags(_ flags: String, for instance: BrowserInstance) {
        guard instance.mode != .isolated, LaunchSettings.validFlags(flags),
              let index = instances.firstIndex(where: { $0.id == instance.id }) else { return }
        instances[index].nextFlags = flags == (instance.settingsSnapshot?.additionalFlags ?? "") ? nil : flags
        record("更新附加参数", for: instance)
        save()
    }

    func setNextNetwork(proxy: Bool, presetID: UUID? = nil, for instance: BrowserInstance) {
        guard let index = instances.firstIndex(where: { $0.id == instance.id }), instance.mode != .isolated else { return }
        var next: BrowserInstance.PendingNetwork?
        let snapshot = instance.settingsSnapshot
        let usesProxy = snapshot?.proxyServer.isEmpty == false
        if proxy && (!usesProxy || presetID != nil) {
            let id = presetID ?? currentProxyPreset?.id
            guard let preset = settings.recentProxyPresets.first(where: { $0.id == id }) else {
                errorMessage = "请先选择可用的代理。"
                return
            }
            if snapshot?.proxyPresetID != id || snapshot?.proxyServer != preset.server || snapshot?.proxyUsername != preset.username {
                next = .proxy(preset.id)
            }
        } else if !proxy && usesProxy { next = .direct }
        guard instances[index].nextNetwork != next else { return }
        instances[index].nextNetwork = next
        record(next == nil ? "取消网络变更" : proxy ? "下次启动 · HTTP 代理" : "下次启动 · 直连", for: instance, category: .network)
        save()
    }

    func saveTemplate(_ template: IdentityTemplate) {
        if let index = templates.firstIndex(where: { $0.id == template.id }) {
            templates[index] = template
        } else {
            templates.append(template)
        }
        save()
    }

    func removeTemplate(_ template: IdentityTemplate) {
        templates.removeAll { $0.id == template.id }
        save()
    }

    func saveSettings() {
        if !settings.autoConnectYakit { yakitLaunchApprovals.removeAll() }
        save()
    }

    var defaultProfileRoot: URL {
        applicationDirectory.appendingPathComponent("Profiles", isDirectory: true).standardizedFileURL
    }

    func resolveProfileRoot(_ configuration: LaunchSettings? = nil) -> URL {
        let path = (configuration ?? settings).profileRootPath
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return path.isEmpty ? defaultProfileRoot
            : URL(fileURLWithPath: path, isDirectory: true).standardizedFileURL
    }

    func prepareProfileRoot(_ selectedURL: URL) -> String? {
        let root = selectedURL.standardizedFileURL
        let probe = root.appendingPathComponent(".ytray-write-test-\(UUID().uuidString)")
        do {
            try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
            try Data().write(to: probe, options: .atomic)
            try FileManager.default.removeItem(at: probe)
            return root == defaultProfileRoot ? "" : root.path
        } catch {
            if FileManager.default.fileExists(atPath: probe.path) {
                do { try FileManager.default.removeItem(at: probe) } catch { DiagnosticLog.error("profile.cleanup", error) }
            }
            report(NSError(domain: "YTray.ProfileRoot", code: 1, userInfo: [
                NSLocalizedDescriptionKey: "无法使用该数据目录：\(error.localizedDescription)"
            ]))
            return nil
        }
    }

    func setProfileRoot(_ selectedURL: URL?) {
        if let selectedURL {
            guard let path = prepareProfileRoot(selectedURL) else { return }
            settings.profileRootPath = path
        } else {
            settings.profileRootPath = ""
        }
        save()
    }

    var diagnosticLogPath: String {
        applicationDirectory
            .appendingPathComponent("Logs/ytray.log")
            .path
    }

    func openDiagnosticLog() {
        do {
            try DiagnosticLog.openMainLog(applicationDirectory: applicationDirectory)
        } catch {
            report(error)
        }
    }

    @discardableResult
    private func upsert(_ runtime: BrowserRuntime, persist: Bool = true) -> BrowserRuntime {
        var stored = runtime
        if let index = runtimes.firstIndex(where: { $0.executablePath == runtime.executablePath }) {
            stored.id = runtimes[index].id
            stored.createdAt = runtimes[index].createdAt
            runtimes[index] = stored
        } else {
            runtimes.append(stored)
        }
        if settings.defaultRuntimeID == nil { settings.defaultRuntimeID = stored.id }
        if persist { save() }
        return stored
    }

    private func load() {
        guard FileManager.default.fileExists(atPath: stateURL.path) else { return }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        do {
            let data = try Data(contentsOf: stateURL)
            let state = try decoder.decode(PersistedState.self, from: data)
            runtimes = state.runtimes
            plugins = state.plugins
            instances = state.instances
            settings = state.settings
            // Older configurations used the tray editor for new identities too.
            if settings.newIdentityNetwork == .proxy {
                if settings.newIdentityProxyID == nil {
                    let previous = currentProxyPreset
                    settings.newIdentityProxyID = previous?.id
                }
                if settings.newIdentityProxy == nil {
                    settings.newIdentityNetwork = .ask
                    settings.newIdentityProxyID = nil
                }
            }
            templates = state.templates ?? []
            activities = Array((state.activities ?? []).prefix(500))
            let managedID = managedExtension?.id
            for index in plugins.indices where plugins[index].pinToToolbar == nil {
                plugins[index].pinToToolbar = plugins[index].id == managedID
            }
            synchronizeDefaultPluginIDs()
            save()
        } catch {
            DiagnosticLog.error("state.load", error)
        }
    }

    func save(deferred: Bool = false) {
        let state = PersistedState(activities: activities, runtimes: runtimes, plugins: plugins,
                                   instances: instances, settings: settings, templates: templates)
        stateWriter.submit(state, to: stateURL, deferred: deferred)
    }

    func flushState() { stateWriter.flush() }

    private func refreshProcessStates() {
        var changed = false
        for index in instances.indices where instances[index].status == .running {
            let pid = instances[index].processID
            if pid <= 0 || Darwin.kill(pid, 0) != 0 {
                DiagnosticLog.warning(
                    "instance.exit",
                    "browser process is no longer running; instance=\(instances[index].id.uuidString); pid=\(pid)"
                )
                instances[index].status = .stopped
                environmentSessions.removeValue(forKey: instances[index].id)?.stop()
                record("进入休眠", for: instances[index], category: .sleep, source: .system)
                yakitLaunchApprovals[instances[index].id] = nil
                BrowserProcessIcon.remove(
                    instanceID: instances[index].id,
                    applicationDirectory: applicationDirectory
                )
                ProxyAuthenticationExtension.remove(
                    instanceID: instances[index].id,
                    applicationDirectory: applicationDirectory
                )
                changed = true
            }
        }
        if changed {
            save()
        }
    }

    @objc private func refreshTimerFired() {
        refreshProcessStates()
        Task { await refreshRunningPageTitles() }
        scheduleAutomaticThumbnailRefresh()
    }

    @objc private func processDidTerminate(_ notification: Notification) {
        guard let process = notification.object as? Process,
              let id = processes.first(where: { $0.value === process })?.key else { return }
        markStopped(id)
    }

    private func markStopped(_ id: UUID) {
        environmentSessions.removeValue(forKey: id)?.stop()
        yakitLaunchApprovals[id] = nil
        processes[id] = nil
        BrowserProcessIcon.remove(instanceID: id, applicationDirectory: applicationDirectory)
        ProxyAuthenticationExtension.remove(instanceID: id, applicationDirectory: applicationDirectory)
        // The pending startup owns failure cleanup, including its original history.
        // Do not release its launch gate from a process-exit callback.
        guard let index = instances.firstIndex(where: { $0.id == id }) else { return }
        let wasRunning = instances[index].status == .running
        let processID = instances[index].processID
        instances[index].status = .stopped
        if wasRunning { record("进入休眠", for: instances[index], category: .sleep, source: .system) }
        save()
        if wasRunning {
            DiagnosticLog.info(
                "instance.exit",
                "browser exited; instance=\(id.uuidString); pid=\(processID)"
            )
        }
    }

    private func archiveAndStop(_ instance: BrowserInstance) async {
        DiagnosticLog.info(
            "instance.stop",
            "stop requested; instance=\(instance.id.uuidString); pid=\(instance.processID)"
        )
        await captureAndStoreThumbnail(instance)
        await refreshPageTitle(for: instance)
        if let process = processes[instance.id], process.isRunning { process.terminate() }
        else if let application = NSRunningApplication(processIdentifier: instance.processID) {
            _ = application.terminate()
        } else if instance.processID > 0 { Darwin.kill(instance.processID, SIGTERM) }
    }

    private func refreshRunningPageTitles() async {
        guard !titleRefreshInFlight else { return }
        let targets = runningInstances.filter {
            $0.id != launchingInstanceID && $0.id != discardingLaunchID
        }.map { ($0.id, $0.debugPort, $0.processID) }
        guard !targets.isEmpty else { return }
        titleRefreshInFlight = true
        defer { titleRefreshInFlight = false }

        var updates: [(UUID, Int32, BrowserDevTools.PageState)] = []
        await withTaskGroup(of: (UUID, Int32, BrowserDevTools.PageState?).self) { group in
            for (id, port, pid) in targets {
                group.addTask {
                    (id, pid, await BrowserDevTools.currentPageState(debugPort: port))
                }
            }
            for await (id, pid, state) in group {
                if let state { updates.append((id, pid, state)) }
            }
        }

        var changed = false
        for (id, pid, state) in updates {
            guard let index = instances.firstIndex(where: { $0.id == id && $0.processID == pid }),
                  id != launchingInstanceID, id != discardingLaunchID else { continue }
            if !state.title.isEmpty, instances[index].lastPageTitle != state.title {
                instances[index].lastPageTitle = state.title
                changed = true
            }
            if !state.url.isEmpty, instances[index].lastPageURL != state.url {
                instances[index].lastPageURL = state.url
                changed = true
            }
        }
        if changed { save(deferred: true) }
    }

    private func refreshPageTitle(for instance: BrowserInstance) async {
        guard let state = await BrowserDevTools.currentPageState(debugPort: instance.debugPort, attempts: 5),
              let index = instances.firstIndex(where: { $0.id == instance.id }) else { return }
        var changed = false
        if !state.title.isEmpty, instances[index].lastPageTitle != state.title {
            instances[index].lastPageTitle = state.title
            changed = true
        }
        if !state.url.isEmpty, instances[index].lastPageURL != state.url {
            instances[index].lastPageURL = state.url
            changed = true
        }
        if changed { save(deferred: true) }
    }

    private func scheduleAutomaticThumbnailRefresh(force instanceID: UUID? = nil) {
        let now = Date()
        for instance in runningInstances {
            guard instance.id != launchingInstanceID, instance.id != discardingLaunchID else { continue }
            let isForced = instance.id == instanceID
            let lastAttempt = lastThumbnailAttempt[instance.id]
                ?? instance.thumbnailUpdatedAt
                ?? .distantPast
            guard isForced || now.timeIntervalSince(lastAttempt) >= Self.thumbnailRefreshInterval else {
                continue
            }
            guard !thumbnailCapturesInFlight.contains(instance.id) else { continue }
            thumbnailCapturesInFlight.insert(instance.id)
            lastThumbnailAttempt[instance.id] = now
            Task { [weak self] in
                guard let self else { return }
                defer { self.thumbnailCapturesInFlight.remove(instance.id) }
                if instance.thumbnailPath == nil {
                    do { try await Task.sleep(nanoseconds: 450_000_000) } catch { return }
                }
                await self.captureAndStoreThumbnail(instance)
            }
        }
    }

    private func captureAndStoreThumbnail(_ instance: BrowserInstance) async {
        guard instances.contains(where: { $0.id == instance.id && $0.status == .running }) else { return }
        let output = InstanceThumbnailStorage.thumbnailURL(
            for: instance.id,
            applicationDirectory: applicationDirectory
        )
        let captured: URL
        do {
            captured = try await ScreenshotService.captureThumbnail(
                debugPort: instance.debugPort, instanceID: instance.id, outputURL: output
            )
        } catch {
            if !Task.isCancelled { DiagnosticLog.error("preview.capture", error) }
            return
        }
        guard let index = instances.firstIndex(where: { $0.id == instance.id && $0.processID == instance.processID }),
              instance.id != discardingLaunchID else { return }
        let changedPath = instances[index].thumbnailPath != captured.path
        instances[index].thumbnailPath = captured.path
        instances[index].thumbnailUpdatedAt = Date()
        if changedPath { save(deferred: true) }
    }

    func report(_ error: Error) {
        DiagnosticLog.error("store.error", error)
        errorMessage = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
    }

    func environmentConnected(_ instance: BrowserInstance) -> Bool {
        instance.settingsSnapshot?.environment?.needsSession != true || environmentSessions[instance.id] != nil
    }

    private func connectEnvironment(_ instance: BrowserInstance) async throws {
        guard let value = instance.settingsSnapshot?.environment, value.needsSession else { return }
        let id = instance.id
        guard runningInstances.contains(where: { $0.id == id && $0.processID == instance.processID }) else {
            throw YTrayError.launchFailed("浏览器在应用环境模板前已退出")
        }
        let session = BrowserEnvironmentSession()
        environmentSessions.updateValue(session, forKey: id)?.stop()
        do {
            try await session.start(port: instance.debugPort, environment: value) { [weak self, weak session] in
                DispatchQueue.main.async {
                    guard let self, let session, self.environmentSessions[id] === session else { return }
                    self.environmentSessions[id] = nil
                }
            }
            guard environmentSessions[id] === session else { throw CancellationError() }
        } catch {
            if environmentSessions[id] === session { environmentSessions[id] = nil }
            session.stop()
            throw error
        }
    }

    private func waitForBrowser(launch: BrowserLauncher.LaunchResult, token: UUID,
                                runtime: BrowserRuntime, configuration: LaunchSettings,
                                selectedPlugins: [BrowserPlugin], history: BrowserInstance?) async {
        let instance = launch.instance
        let ready = await BrowserDevTools.waitUntilReady(debugPort: instance.debugPort)
        guard launchToken == token else { return }
        guard ready else {
            let stillRunning = instance.processID > 0 && Darwin.kill(instance.processID, 0) == 0
            let detail = stillRunning
                ? "浏览器进程已经创建，但调试端口未在 15 秒内就绪"
                : "浏览器进程在完成启动前退出"
            _ = await discardFailedLaunch(launch, configuration: configuration, history: history)
            finishLaunchFailure(YTrayError.launchFailed(detail), token: token)
            return
        }
        if !launch.extensionPaths.isEmpty {
            launchMessage = "正在加载并验证插件…"
            do {
                try await BrowserExtensionService.ensureLoaded(
                    debugPort: instance.debugPort, paths: launch.extensionPaths,
                    legacyLoadingExpected: launch.legacyExtensionLoadingExpected
                )
            } catch {
                await recoverExtensionLaunch(launch, token: token, runtime: runtime,
                                             configuration: configuration, selectedPlugins: selectedPlugins,
                                             history: history, failure: error)
                return
            }
        }
        guard launchToken == token, launch.process.isRunning else {
            _ = await discardFailedLaunch(launch, configuration: configuration, history: history)
            finishLaunchFailure(YTrayError.launchFailed("浏览器进程在完成启动前退出"), token: token)
            return
        }
        if configuration.environment?.needsSession == true {
            launchMessage = "正在应用环境模板…"
            do { try await connectEnvironment(instance) }
            catch {
                _ = await discardFailedLaunch(launch, configuration: configuration, history: history)
                finishLaunchFailure(error, token: token)
                return
            }
        }
        let usesProxyAuthentication = !(instance.settingsSnapshot?.proxyUsername ?? "").isEmpty
            || !(instance.settingsSnapshot?.proxyPassword ?? "").isEmpty
        let restoreURL = instance.lastPageURL?.trimmingCharacters(in: .whitespacesAndNewlines)
        let navigationTarget: String? = launch.deferredStartupURL ?? (restoringInstanceID == instance.id
            ? ((restoreURL?.isEmpty == false) ? restoreURL : instance.startURL)
            : (usesProxyAuthentication ? instance.startURL : nil))
        if let navigationTarget, !navigationTarget.isEmpty {
            do {
                if usesProxyAuthentication {
                    try await Task.sleep(nanoseconds: 900_000_000)
                }
                try await BrowserDevTools.navigate(debugPort: instance.debugPort, to: navigationTarget)
            } catch {
                _ = await discardFailedLaunch(launch, configuration: configuration, history: history)
                finishLaunchFailure(error, token: token)
                return
            }
        }
        guard launchToken == token else { return }
        launchMessage = "\(instance.runtimeName) 已启动"
        launchPhase = .succeeded
        record(restoringInstanceID == nil ? "启动身份" : "恢复身份", for: instance, category: .launch)
        save()
        DiagnosticLog.info(
            "instance.ready",
            "instance ready; instance=\(instance.id.uuidString); pid=\(instance.processID); debugPort=\(instance.debugPort)"
        )
        launchingMode = nil
        launchingUsesProxy = nil
        launchingInstanceID = nil
        restoringInstanceID = nil
        scheduleAutomaticThumbnailRefresh(force: instance.id)
        do { try await Task.sleep(nanoseconds: 1_200_000_000) } catch { DiagnosticLog.error("launch.feedback", error) }
        guard launchToken == token, launchPhase == .succeeded else { return }
        launchMessage = ""
        launchPhase = .idle
        launchToken = nil
    }

    private func recoverExtensionLaunch(
        _ launch: BrowserLauncher.LaunchResult, token: UUID, runtime: BrowserRuntime,
        configuration: LaunchSettings, selectedPlugins: [BrowserPlugin],
        history: BrowserInstance?, failure: Error
    ) async {
        guard launchToken == token else { return }
        DiagnosticLog.error("extension.load", failure)
        let usesProxy = launchingUsesProxy
        let name = instances.first { $0.id == launch.instance.id }?.name
        guard await discardFailedLaunch(launch, configuration: configuration, history: history) else {
            finishLaunchFailure(YTrayError.launchFailed("插件加载失败，且未能关闭未完成的浏览器实例"), token: token)
            return
        }
        guard launchToken == token else { return }
        let prompt = ExtensionLaunchPrompt(runtime: runtime, settings: configuration,
                                           pluginCount: selectedPlugins.count, failure: failure.localizedDescription)
        // Keep the launch gate held throughout the modal prompt and process cleanup.
        let proceed = confirmLaunchWithoutPlugins(prompt)
        launchPhase = .idle
        launchMessage = ""
        launchingMode = nil
        launchingUsesProxy = nil
        restoringInstanceID = nil
        launchToken = nil
        guard proceed, var retry = prompt.retrySettings(from: configuration) else { return }
        retry.dockBadge = launch.instance.dockBadge ?? configuration.dockBadge
        self.launch(mode: launch.instance.mode, customSettings: retry, customPluginIDs: [],
                    restoring: history, launchUsesProxy: usesProxy, identityName: name)
    }

    @discardableResult
    private func discardFailedLaunch(_ launch: BrowserLauncher.LaunchResult,
                                     configuration: LaunchSettings,
                                     history: BrowserInstance?) async -> Bool {
        let instance = launch.instance
        environmentSessions.removeValue(forKey: instance.id)?.stop()
        discardingLaunchID = instance.id
        launchingInstanceID = nil
        defer { discardingLaunchID = nil }
        if launch.process.isRunning { launch.process.terminate() }
        for _ in 0..<50 {
            if !launch.process.isRunning { break }
            do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
        }
        if launch.process.isRunning {
            Darwin.kill(launch.process.processIdentifier, SIGKILL)
            for _ in 0..<20 {
                if !launch.process.isRunning { break }
                do { try await Task.sleep(nanoseconds: 100_000_000) } catch { break }
            }
        }
        guard !launch.process.isRunning else { return false }
        processes[instance.id] = nil
        BrowserProcessIcon.remove(instanceID: instance.id, applicationDirectory: applicationDirectory)
        ProxyAuthenticationExtension.remove(instanceID: instance.id, applicationDirectory: applicationDirectory)
        instances.removeAll { $0.id == instance.id }
        yakitLaunchApprovals[instance.id] = nil
        if let history { instances.insert(history, at: 0) }
        else {
            let ownedProfile = BrowserLauncher.newProfileURL(
                applicationDirectory: applicationDirectory,
                profileRoot: resolveProfileRoot(configuration),
                instanceID: instance.id
            )
            if URL(fileURLWithPath: instance.profilePath).standardizedFileURL == ownedProfile.standardizedFileURL {
                do { try FileManager.default.removeItem(at: ownedProfile) }
                catch { DiagnosticLog.error("failed-profile-cleanup", error) }
            }
            InstanceThumbnailStorage.removeThumbnail(for: instance, applicationDirectory: applicationDirectory)
        }
        save()
        return true
    }

    private func finishLaunchFailure(_ error: Error, token: UUID) {
        guard launchToken == token else { return }
        launchPhase = .idle
        launchMessage = ""
        launchingMode = nil
        launchingUsesProxy = nil
        launchingInstanceID = nil
        restoringInstanceID = nil
        launchToken = nil
        report(error)
    }

    func nextAvailableDockBadge() -> String? {
        let used = Set(instances.compactMap(\.dockBadge))
        for ordinal in 1...702 {
            let candidate = DockBadgeLabel.defaultLabel(for: ordinal)
            if !used.contains(candidate) { return candidate }
        }
        return nil
    }
}

enum InstanceThumbnailStorage {
    static func thumbnailURL(for instanceID: UUID, applicationDirectory: URL) -> URL {
        applicationDirectory
            .appendingPathComponent("Thumbnails", isDirectory: true)
            .appendingPathComponent("\(instanceID.uuidString).jpg")
    }

    static func removeThumbnail(for instance: BrowserInstance, applicationDirectory: URL) {
        let managedURL = thumbnailURL(for: instance.id, applicationDirectory: applicationDirectory)
        guard FileManager.default.fileExists(atPath: managedURL.path) else { return }
        do { try FileManager.default.removeItem(at: managedURL) } catch { DiagnosticLog.error("preview.cleanup", error) }
    }
}

private extension Notification.Name {
    static let ytrayProcessDidTerminate = Notification.Name("YTrayProcessDidTerminate")
}
