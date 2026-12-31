import AppKit
import SwiftUI

@MainActor
struct AppUpdateVersionButton: View {
    @ObservedObject var updater: AppUpdateManager
    @ObservedObject var store: InstanceStore
    let presenter: AppUpdatePopoverPresenter
    @State private var isHovered = false

    private var displayVersion: String {
        updater.isUpdateAvailable ? updater.availableVersion ?? updater.currentVersion : updater.currentVersion
    }

    private var hasUpdate: Bool { updater.isUpdateAvailable || store.isExtensionUpdateAvailable }

    var body: some View {
        Button {
            presenter.toggle(store: store)
        } label: {
            HStack(spacing: 6) {
                Text("v\(displayVersion)").monospacedDigit()
                if hasUpdate {
                    Circle().fill(Brand.orange).frame(width: 7, height: 7)
                }
            }
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(hasUpdate ? Brand.orange : Color.secondary)
            .padding(.horizontal, 9)
            .frame(height: 24)
            .background(
                hasUpdate ? Brand.orange.opacity(0.14)
                    : Color.primary.opacity(isHovered ? 0.09 : 0.04),
                in: Capsule()
            )
        }
        .buttonStyle(.plain)
        .background(AppUpdatePopoverAnchor(presenter: presenter))
        .onHover { isHovered = $0 }
        .help(Text(updater.isUpdateAvailable
            ? "发现 YTray 新版本 v\(displayVersion)，当前版本 v\(updater.currentVersion)"
            : store.isExtensionUpdateAvailable ? "Yakit Browser Agent 有可用更新"
            : "YTray v\(updater.currentVersion) · 查看版本与更新"))
        .accessibilityLabel(Text(hasUpdate
            ? "YTray 有可用更新"
            : "YTray 当前版本 v\(updater.currentVersion)"))
        .accessibilityIdentifier("YTray 版本与更新")
    }
}

/// Keeps popover ownership outside the SwiftUI toolbar item, whose native host can be
/// replaced during state updates on macOS 26.
@MainActor
final class AppUpdatePopoverPresenter: NSObject, ObservableObject, NSPopoverDelegate {
    private let updater: AppUpdateManager
    private let popover = NSPopover()
    private weak var anchor: NSView?

    init(updater: AppUpdateManager) {
        self.updater = updater
        super.init()
        popover.delegate = self
        popover.behavior = .transient
        popover.animates = true
    }

    func attach(to view: NSView) { anchor = view }

    func toggle(store: InstanceStore) {
        if popover.isShown {
            popover.performClose(nil)
            return
        }
        show(store: store)
    }

    func show(store: InstanceStore) {
        guard !popover.isShown, let anchor, anchor.window != nil else { return }
        let hosting = NSHostingController(rootView: AppUpdatePopover(updater: updater, store: store) { [weak self] in
            self?.popover.performClose(nil)
        })
        hosting.view.layoutSubtreeIfNeeded()
        let fitting = hosting.view.fittingSize
        popover.contentSize = NSSize(width: 420, height: min(650, max(430, fitting.height)))
        popover.contentViewController = hosting
        popover.show(relativeTo: anchor.bounds, of: anchor, preferredEdge: .minY)
        Task {
            async let app: Void = updater.checkForUpdates()
            async let browserAgent: Void = store.refreshExtensionManifest()
            _ = await (app, browserAgent)
        }
    }

    func popoverShouldClose(_ popover: NSPopover) -> Bool {
        guard let event = NSApp.currentEvent,
              event.type == .leftMouseDown,
              let anchor,
              event.window === anchor.window
        else { return true }
        return !anchor.bounds.contains(anchor.convert(event.locationInWindow, from: nil))
    }
}

@MainActor
private struct AppUpdatePopoverAnchor: NSViewRepresentable {
    let presenter: AppUpdatePopoverPresenter

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        presenter.attach(to: view)
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        presenter.attach(to: nsView)
    }
}

@MainActor
private struct AppUpdatePopover: View {
    @ObservedObject var updater: AppUpdateManager
    @ObservedObject var store: InstanceStore
    let dismiss: () -> Void

    private var displayVersion: String {
        updater.isUpdateAvailable ? updater.availableVersion ?? updater.currentVersion : updater.currentVersion
    }

    var body: some View {
        VStack(spacing: 10) {
            HStack(alignment: .center) {
                Text("更新通知")
                    .font(.system(size: 13.5, weight: .semibold))
                    .padding(.bottom, 10)
                    .overlay(alignment: .bottom) { Rectangle().fill(Brand.orange).frame(height: 2) }
                Spacer()
                Toggle("自动检测更新", isOn: $updater.automaticallyChecks)
                    .font(.system(size: 11.5))
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .disabled(!updater.updatesEnabled)
            }
            .padding(.horizontal, 2)

            VStack(spacing: 0) {
                HStack(spacing: 9) {
                    Image(nsImage: NSApp.applicationIconImage)
                        .resizable().interpolation(.high).frame(width: 28, height: 28)
                    VStack(alignment: .leading, spacing: 3) {
                        HStack(spacing: 7) {
                            Text("YTray v\(displayVersion)").font(.system(size: 12.5, weight: .semibold))
                            if updater.isUpdateAvailable { updateBadge }
                        }
                        Text(updater.statusText)
                            .font(.system(size: 10.5))
                            .foregroundStyle(updater.phase == .failed ? Color.red : Color.secondary)
                            .lineLimit(1)
                    }
                    Spacer()
                    Button(updater.isUpdateAvailable ? "立即更新" : updater.actionLabel) {
                        if updater.isUpdateAvailable {
                            dismiss()
                            updater.installUpdate()
                        } else {
                            Task { await updater.checkForUpdates() }
                        }
                    }
                    .buttonStyle(.borderless)
                    .foregroundStyle(Brand.orange)
                    .disabled(updater.isBusy || !updater.updatesEnabled)
                }
                .padding(.horizontal, 10).frame(height: 58)
                .background(Brand.orange.opacity(0.12))

                ScrollView {
                    Text(notes)
                        .font(.system(size: 11.5))
                        .foregroundStyle(.secondary)
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(10)
                }
                .frame(minHeight: 72, maxHeight: 150)

                Divider().padding(.horizontal, 10)
                HStack(spacing: 6) {
                    Text(updater.lastCheck.map { "上次检查：\($0.formatted())" } ?? "尚未检查更新")
                        .font(.system(size: 9.5)).foregroundStyle(.tertiary)
                    Spacer()
                    if updater.releaseNotesURL != nil {
                        Button("完整说明") { updater.openReleaseNotes() }.buttonStyle(.borderless)
                    }
                    Button("手动下载") { updater.openDownloads() }
                        .buttonStyle(.borderless).disabled(!updater.updatesEnabled)
                }
                .padding(.horizontal, 10).frame(height: 38)
            }
            .background(Color(nsColor: .controlBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 7))
            .overlay(RoundedRectangle(cornerRadius: 7).stroke(Brand.orange.opacity(0.38)))

            VStack(spacing: 0) {
                HStack(spacing: 9) {
                    if let installed = store.managedExtension {
                        PluginArtwork(plugin: installed).frame(width: 28, height: 28)
                    } else {
                        Text("Y").font(.system(size: 13, weight: .bold)).foregroundStyle(.white)
                            .frame(width: 28, height: 28).background(Brand.orange, in: Circle())
                    }
                    VStack(alignment: .leading, spacing: 3) {
                        HStack(spacing: 7) {
                            Text(extensionTitle).font(.system(size: 12.5, weight: .semibold))
                            if store.isExtensionUpdateAvailable { updateBadge }
                        }
                        Text(installedExtensionVersion.map { "当前版本：v\($0)" } ?? "当前未安装")
                            .font(.system(size: 10.5)).foregroundStyle(.secondary)
                    }
                    Spacer()
                    if showsBundledExtension && !canInstallBundledExtension && !store.isInstallingExtension {
                        Text("内置").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.orange)
                    } else {
                        Button(extensionActionTitle) { Task { await runExtensionAction() } }
                            .buttonStyle(.borderless)
                            .foregroundStyle(Brand.orange)
                            .disabled(!extensionActionEnabled)
                    }
                }
                .padding(.horizontal, 10).frame(height: 58)
                .background(Brand.orange.opacity(0.12))

                ScrollView {
                    Text(extensionNotes)
                        .font(.system(size: 11.5))
                        .foregroundStyle(.secondary)
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(10)
                }
                .frame(minHeight: 72, maxHeight: 150)

                Divider().padding(.horizontal, 10)
                HStack(spacing: 8) {
                    if store.isInstallingExtension { ProgressView().controlSize(.small) }
                    Text(extensionStatus)
                        .font(.system(size: 9.5)).foregroundStyle(.tertiary).lineLimit(1)
                    Spacer()
                }
                .padding(.horizontal, 10).frame(height: 38)
            }
            .background(Color(nsColor: .controlBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 7))
            .overlay(RoundedRectangle(cornerRadius: 7).stroke(Brand.orange.opacity(0.38)))
        }
        .padding(12)
        .frame(width: 420)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("YTray 版本更新弹层")
    }

    private var updateBadge: some View {
        Text("新版本")
            .font(.system(size: 9.5, weight: .medium)).foregroundStyle(Brand.orange)
            .padding(.horizontal, 6).padding(.vertical, 2)
            .background(Color(nsColor: .controlBackgroundColor), in: Capsule())
    }

    private var notes: String {
        if let notes = updater.releaseNotesText, !notes.isEmpty { return notes }
        return updater.isBusy ? "正在获取版本说明…" : "检查更新后可查看当前版本说明。"
    }

    private var bundledExtension: ExtensionInstaller.BundledExtensionDescriptor? { ExtensionInstaller.bundledExtension }
    private var installedExtensionVersion: String? { store.managedExtension?.version }

    private var canInstallBundledExtension: Bool {
        ExtensionInstaller.shouldInstallBundledVersion(bundledExtension?.version, installedVersion: installedExtensionVersion)
    }

    private var extensionVersion: String? {
        store.availableExtensionUpdate?.version ?? (canInstallBundledExtension ? bundledExtension?.version : installedExtensionVersion)
    }

    private var showsBundledExtension: Bool {
        guard let bundledExtension else { return false }
        return extensionVersion == bundledExtension.version
    }

    private var extensionTitle: String {
        extensionVersion.map { "Yakit Browser Agent v\($0)" } ?? "Yakit Browser Agent"
    }

    private var extensionActionTitle: String {
        if store.isInstallingExtension { return "更新中…" }
        if store.isExtensionUpdateAvailable { return installedExtensionVersion == nil ? "立即下载" : "立即更新" }
        if canInstallBundledExtension { return "安装内置版" }
        if store.extensionManifest == nil { return "检查更新" }
        return installedExtensionVersion == nil ? "暂无可用版本" : "已是最新"
    }

    private var extensionActionEnabled: Bool {
        !store.isInstallingExtension && (store.extensionManifest == nil || canInstallBundledExtension
            || store.isExtensionUpdateAvailable)
    }

    private var extensionNotes: String {
        let version = extensionVersion
        let release = store.availableExtensionUpdate ?? store.extensionManifest?.versions.first { $0.version == version }
        let notes = ((showsBundledExtension ? bundledExtension?.notes : nil) ?? release?.notes ?? [])
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        if !notes.isEmpty {
            return notes.enumerated().map { "\($0.offset + 1). \($0.element)" }.joined(separator: "\n")
        }
        if showsBundledExtension, let version {
            return "当前安装包内置 Yakit Browser Agent v\(version)。"
        }
        if let release {
            let commit = release.commit.isEmpty ? "-" : String(release.commit.prefix(10))
            return "发布时间：\(release.publishedAt)\n构建：\(commit)"
        }
        if installedExtensionVersion != nil { return "当前版本暂无更新说明。" }
        return store.extensionManifest == nil
            ? "打开更新通知后会同时检查浏览器插件版本。"
            : "当前更新清单中没有可用的企业版扩展包。"
    }

    private var extensionStatus: String {
        if !store.extensionStatusMessage.isEmpty { return store.extensionStatusMessage }
        if showsBundledExtension { return "随 YTray 安装包提供" }
        return store.extensionManifest.map { "更新清单：\($0.updatedAt)" } ?? "尚未检查更新"
    }

    private func runExtensionAction() async {
        guard !store.isInstallingExtension else { return }
        if store.extensionManifest == nil, !canInstallBundledExtension {
            await store.refreshExtensionManifest()
            guard store.isExtensionUpdateAvailable else { return }
        }
        await store.installExtension()
    }
}
