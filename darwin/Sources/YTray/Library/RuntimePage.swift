import AppKit
import SwiftUI

struct RuntimePage: View {
    @ObservedObject var store: InstanceStore
    @State private var selectedVersion = ""
    @State private var runtimePendingRemoval: BrowserRuntime?

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    Text("自动发现系统浏览器。仅以隔离参数启动，不修改名称、签名或默认浏览器。")
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("重新扫描") { store.refreshSystemBrowsers() }
                }
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 274), spacing: 12)], spacing: 12) {
                    ForEach(store.runtimes) { runtime in
                        runtimeCard(runtime)
                    }
                    installCard
                    Button(action: chooseRuntime) {
                        VStack(spacing: 6) {
                            Image(systemName: "plus").font(.title3)
                            Text("添加本地浏览器…").font(.callout)
                        }.foregroundStyle(.secondary)
                            .frame(maxWidth: .infinity, minHeight: 116)
                            .contentShape(Rectangle()).overlay(dashedOutline)
                    }.buttonStyle(.plain)
                }
                if store.isInstalling {
                    VStack(alignment: .leading, spacing: 7) {
                        HStack(spacing: 8) {
                            Text(store.runtimeInstallProgress?.message ?? store.activityMessage)
                                .font(.caption).fontWeight(.medium)
                            Spacer()
                            if let progress = store.runtimeInstallProgress,
                               progress.phase == .downloading,
                               progress.totalBytes != nil {
                                Text("\(progress.percent)%")
                                    .font(.caption.monospacedDigit())
                                    .foregroundStyle(.secondary)
                            }
                        }
                        ProgressView(
                            value: Double(store.runtimeInstallProgress?.percent ?? 0),
                            total: 100
                        )
                        .progressViewStyle(.linear)
                        .tint(Brand.orange)
                        HStack {
                            Text(runtimeInstallDetail)
                            Spacer()
                            Text(runtimeInstallStage)
                        }
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 10)
                    .background(Color.primary.opacity(0.035), in: RoundedRectangle(cornerRadius: 9))
                    .transition(.opacity.combined(with: .move(edge: .top)))
                }
                profileRootBar
            }.padding(WorkspaceStyle.inset)
        }
        .task {
            if store.availableVersions.isEmpty { await store.refreshManifest() }
            selectAvailableVersion()
        }
        .animation(.easeOut(duration: 0.16), value: store.isInstalling)
        .sheet(item: $runtimePendingRemoval) { runtime in
            ManagerConfirmation(title: "卸载 Chrome for Testing？", icon: "trash",
                                message: "将删除 Chrome for Testing \(runtime.versionLabel) 的程序文件，实例历史和用户数据会保留。", action: "卸载浏览器") {
                store.uninstallRuntime(runtime)
            }
        }
    }

    private func runtimeCard(_ runtime: BrowserRuntime) -> some View {
        let current = store.settings.defaultRuntimeID == runtime.id
        return VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                RuntimeArtwork(runtime: runtime, size: 32)
                VStack(alignment: .leading, spacing: 3) {
                    Text(runtime.displayTitle).fontWeight(.semibold).lineLimit(1)
                    Text(runtime.versionLabel).font(.caption.monospaced()).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
                if current {
                    Label("默认", systemImage: "star").font(.caption.bold()).foregroundStyle(Brand.orange)
                        .padding(.horizontal, 7).frame(height: 21)
                        .background(Brand.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 5))
                }
            }
            HStack(spacing: 7) {
                Text(runtime.source.title)
                Text(runtime.architecture)
                Spacer(minLength: 0)
                if !current {
                    Button("设为默认") { store.selectDefaultRuntime(runtime) }.buttonStyle(.bordered)
                }
                Menu {
                    Button("使用此浏览器启动") { store.launch(runtime: runtime, rememberSelection: false) }
                    Button("在访达中显示") {
                        NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: runtime.executablePath)])
                    }
                    if runtime.source != .system {
                        Divider()
                        Button(runtime.source == .managed ? "卸载 Chrome for Testing…" : "移除记录", role: .destructive) {
                            if runtime.source == .managed { runtimePendingRemoval = runtime }
                            else { store.removeRuntime(runtime) }
                        }
                    }
                } label: { Image(systemName: "ellipsis").frame(width: 22, height: 24) }
                    .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("更多操作")
            }.font(.caption).foregroundStyle(.secondary).lineLimit(1)
        }
        .frame(height: 88).workspaceCard().help(runtime.executablePath)
    }

    private var dashedOutline: some View {
        RoundedRectangle(cornerRadius: 11).stroke(Color.primary.opacity(0.20), style: StrokeStyle(lineWidth: 1, dash: [4, 3]))
    }

    private func selectAvailableVersion() {
        if !store.availableVersions.contains(where: { $0.version == selectedVersion }) {
            selectedVersion = store.availableVersions.first?.version ?? ""
        }
    }

    private var installCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Label("获取 Chrome for Testing", systemImage: "arrow.down.to.line").fontWeight(.semibold)
                Spacer()
                Button {
                    Task { await store.refreshManifest(); selectAvailableVersion() }
                } label: { Image(systemName: "arrow.clockwise") }.buttonStyle(.plain).help("刷新版本")
            }
            Text("固定版本，适合可复现测试。下载后自动校验。").font(.caption).foregroundStyle(.secondary)
            HStack {
                Picker("版本", selection: $selectedVersion) {
                    if selectedVersion.isEmpty { Text("选择镜像版本").tag("") }
                    ForEach(store.availableVersions) { Text($0.version).tag($0.version) }
                }.labelsHidden()
                Button(store.isInstalling ? "安装中…" : "安装") {
                    guard let version = store.availableVersions.first(where: { $0.version == selectedVersion }) else { return }
                    Task { await store.install(version: version) }
                }.buttonStyle(.borderedProminent).disabled(selectedVersion.isEmpty || store.isInstalling)
            }
        }.frame(height: 88).padding(14).overlay(dashedOutline)
    }

    private var runtimeInstallStage: String {
        switch store.runtimeInstallProgress?.phase {
        case .connecting, .none: return "连接镜像"
        case .downloading: return "下载中"
        case .verifying: return "校验文件"
        case .extracting: return "解压安装"
        case .completed: return "安装完成"
        }
    }

    private var profileRootBar: some View {
        HStack(spacing: 10) {
            Label("可用浏览器", systemImage: "globe")
                .font(.callout.weight(.semibold))
            Text("\(store.runtimes.count)")
                .font(.caption)
                .foregroundStyle(.secondary)
                .padding(.horizontal, 7)
                .padding(.vertical, 2)
                .background(Color.primary.opacity(0.06), in: Capsule())
            Divider().frame(height: 18)
            Text("新实例数据").font(.caption).foregroundStyle(.secondary)
            Text(store.resolveProfileRoot().path)
                .font(.caption.monospaced())
                .lineLimit(1)
                .textSelection(.enabled)
                .help(Text(store.resolveProfileRoot().path))
            Spacer()
            if !store.settings.profileRootPath.isEmpty {
                Button("恢复默认") { store.setProfileRoot(nil) }
                    .buttonStyle(ManagerButtonStyle())
            }
            Button("选择目录…") { chooseProfileRoot() }
                .buttonStyle(ManagerButtonStyle())
        }
        .padding(.horizontal, 12)
        .frame(height: 42)
        .background(Color.primary.opacity(0.035), in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color.primary.opacity(0.10)))
    }

    private var runtimeInstallDetail: String {
        if let summary = store.runtimeInstallProgress?.byteSummary { return summary }
        switch store.runtimeInstallProgress?.phase {
        case .verifying: return "下载已完成"
        case .extracting: return "文件校验已通过"
        case .completed: return "已写入浏览器目录"
        case .connecting, .downloading, .none: return "正在准备下载…"
        }
    }

    private func chooseRuntime() {
        let panel = NSOpenPanel()
        panel.title = "选择 Chrome.app 或 Chrome 可执行文件"
        panel.canChooseDirectories = true
        panel.canChooseFiles = true
        panel.allowsMultipleSelection = false
        if panel.runModal() == .OK, let url = panel.url { store.addLocalRuntime(selectedURL: url) }
    }

    private func chooseProfileRoot() {
        let panel = NSOpenPanel()
        panel.title = "选择浏览器实例数据的父目录"
        panel.message = "YTray 会为每个实例创建独立子目录。"
        panel.prompt = "选择"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        let current = store.resolveProfileRoot()
        panel.directoryURL = FileManager.default.fileExists(atPath: current.path)
            ? current : current.deletingLastPathComponent()
        if panel.runModal() == .OK, let url = panel.url { store.setProfileRoot(url) }
    }
}
