import AppKit
import SwiftUI

enum ManagerAppearance: String { case system, light, dark }

enum ManagerSection: String, CaseIterable, Identifiable {
    case instances = "全部身份"
    case running = "运行中"
    case sleeping = "休眠"
    case runtimes = "浏览器"
    case network = "网络与代理"
    case plugins = "插件"
    case templates = "环境模板"
    case mcp = "MCP 接入"
    case system = "电脑控制"
    case activity = "活动"
    case settings = "设置"
    case production = "生产"
    case testing = "测试"

    var toolbarTitle: String {
        switch self {
        case .network, .plugins, .templates: return "资源库"
        case .mcp, .system, .activity: return "自动化"
        default: return identityTag.map { "标签 · " + $0 } ?? rawValue
        }
    }

    var identityTag: String? { self == .production || self == .testing ? rawValue : nil }

    var id: String { rawValue }
    var shortcut: KeyboardShortcut? {
        switch self {
        case .instances: return KeyboardShortcut("1")
        case .running: return KeyboardShortcut("2")
        case .sleeping: return KeyboardShortcut("3")
        case .runtimes: return KeyboardShortcut("4")
        case .network: return KeyboardShortcut("5")
        case .plugins: return KeyboardShortcut("6")
        case .templates: return KeyboardShortcut("7")
        case .mcp: return KeyboardShortcut("8")
        case .system: return KeyboardShortcut("9")
        case .activity: return KeyboardShortcut("0")
        case .settings: return KeyboardShortcut(",")
        case .production, .testing: return nil
        }
    }

    var icon: String {
        switch self {
        case .instances: return "person.2"
        case .running: return "bolt"
        case .sleeping: return "moon"
        case .production, .testing: return "circle.fill"
        case .runtimes: return "macwindow"
        case .network: return "globe"
        case .plugins: return "shippingbox"
        case .templates: return "square.3.layers.3d"
        case .mcp: return "server.rack"
        case .system: return "desktopcomputer"
        case .activity: return "waveform.path.ecg"
        case .settings: return "gearshape"
        }
    }
}

@MainActor
final class ManagerNavigation: ObservableObject {
    @Published var selection = ManagerSection.instances
    @Published var settingsPresented = false
    @Published var selectedID: UUID?
    @Published var showDetail = false
    @Published var query = ""
    @Published var activityIdentity: BrowserInstance?
    @Published var updatesRequested = false

    func open(_ section: ManagerSection) {
        settingsPresented = section == .settings
        if !settingsPresented {
            activityIdentity = nil
            selection = section
            query = ""
            showDetail = false
        }
    }

    func reveal(_ id: UUID) {
        open(.instances)
        selectedID = id
        showDetail = true
    }
}

private struct ManagerDragArea: NSViewRepresentable {
    final class DragView: NSView {
        override func mouseDown(with event: NSEvent) {
            if event.clickCount == 2 { window?.performZoom(nil) }
            else { window?.performDrag(with: event) }
        }
    }

    func makeNSView(context: Context) -> DragView { DragView() }
    func updateNSView(_ nsView: DragView, context: Context) {}
}

@MainActor
struct ManagerView: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    @ObservedObject var launchAtLogin: LaunchAtLoginManager
    @ObservedObject var mcp: YTrayMCPController
    @ObservedObject private var updater = AppUpdateManager.shared
    @StateObject private var updatePopover = AppUpdatePopoverPresenter(updater: .shared)
    let quitApplication: () -> Void
    var refreshEdgeDock: () -> Void = {}
    @State private var showWizard = false
    @State private var wizardInput = LaunchWizardInput()
    @State private var showNew = false
    @Environment(\.colorScheme) private var scheme
    @State private var showCommands = false
    @State private var confirmDisableLogin = false
    @State private var chosenTemplate: IdentityTemplate?
    @AppStorage("managerAppearance") private var appearance = ManagerAppearance.system

    var body: some View {
        HStack(spacing: 0) {
            sidebar
            Divider()
            VStack(spacing: 0) {
                GeometryReader { geometry in
                    header(compact: geometry.size.width < 800)
                }.frame(height: 52)
                Divider()
                page.frame(maxWidth: .infinity, maxHeight: .infinity)
                    .accessibilityElement(children: .contain)
                    .accessibilityIdentifier("workspace.page.\(navigation.selection)")
            }
            .background(Color(nsColor: .windowBackgroundColor))
        }
        .ignoresSafeArea(.container, edges: .top)
        .buttonStyle(ManagerButtonStyle())
        .controlSize(.regular)
        .tint(Brand.orange)
        .preferredColorScheme(appearance == .system ? nil : appearance == .dark ? .dark : .light)
        .sheet(isPresented: $navigation.settingsPresented) {
            settingsSheet
                .preferredColorScheme(appearance == .system ? nil : appearance == .dark ? .dark : .light)
        }
        .sheet(isPresented: $showCommands) {
            WorkspaceCommands(store: store, navigation: navigation, mcp: mcp) { openNew() }
        }
        .sheet(isPresented: $confirmDisableLogin) {
            DisableLoginSheet(manager: launchAtLogin)
        }

        .alert("开机启动", isPresented: Binding(
            get: { launchAtLogin.errorMessage != nil && !navigation.settingsPresented },
            set: { if !$0 { launchAtLogin.errorMessage = nil } }
        )) { Button("知道了", role: .cancel) {} } message: { Text(launchAtLogin.errorMessage ?? "") }
        .sheet(isPresented: $showWizard) { CustomLaunchWizard(store: store, isPresented: $showWizard, input: wizardInput) }
        .overlay(alignment: .topTrailing) {
            if store.launchPhase != .idle {
                LaunchStatusLine(phase: store.launchPhase, message: store.launchMessage)
                    .padding(.horizontal, 12)
                    .frame(height: 34)
                    .background(.regularMaterial)
                    .clipShape(Capsule())
                    .overlay(Capsule().stroke(Brand.orange.opacity(0.28)))
                    .shadow(color: .black.opacity(0.14), radius: 8, y: 3)
                    .padding(.top, 60).padding(.trailing, 14)
                    .transition(.move(edge: .top).combined(with: .opacity))
            }
        }
        .animation(.easeOut(duration: 0.18), value: store.launchPhase)
        .alert("YTray", isPresented: Binding(
            get: { store.errorMessage != nil },
            set: { if !$0 { store.errorMessage = nil } }
        )) { Button("知道了") { store.errorMessage = nil } } message: { Text(store.errorMessage ?? "") }
    }

    var settingsSheet: some View {
        SettingsPage(store: store, launchAtLogin: launchAtLogin, quitApplication: quitApplication,
                     refreshEdgeDock: refreshEdgeDock, showUpdates: {
                         navigation.settingsPresented = false
                         navigation.updatesRequested = true
                     })
            .frame(width: 720, height: 520)
    }

    @ViewBuilder private var page: some View {
        switch navigation.selection {
        case .instances, .running, .sleeping, .production, .testing:
            IdentityWorkspace(store: store, navigation: navigation) { openNew() }
        case .runtimes: RuntimePage(store: store)
        case .network: NetworkPage(store: store)
        case .activity: ActivityPage(store: store, navigation: navigation, computer: store.systemControl)
        case .templates: TemplatesPage(store: store) { openNew($0) }
        case .system: SystemControlPage(controller: store.systemControl, mcp: mcp, navigation: navigation)
        case .plugins: PluginsPage(store: store)
        case .mcp: MCPPage(store: store, navigation: navigation, mcp: mcp, computer: store.systemControl)
        case .settings: EmptyView()
        }
    }

    private func openNew(_ template: IdentityTemplate? = nil) {
        chosenTemplate = template
        showNew = true
    }

    private func group(_ title: String, _ sections: [ManagerSection]) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.caption.bold()).foregroundStyle(.secondary).padding(.leading, 10).padding(.bottom, 3)
            ForEach(sections) { section in
                ManagerSidebarRow(controller: store.systemControl, section: section, isSelected: navigation.selection == section,
                                  count: count(for: section), active: section == .mcp && store.isMCPAvailable,
                                  sessionActivity: section == .mcp ? store.recentBrowserSessions() : []) {
                    navigation.open(section)
                }
                .keyboardShortcut(section.shortcut)
            }
        }
    }

    private func count(for section: ManagerSection) -> Int? {
        switch section {
        case .instances: return store.instances.count
        case .running: return store.runningInstances.count
        case .sleeping: return store.historyInstances.count
        case .network: return store.proxyReports.values.filter { !$0.isSuccess }.count
        case .plugins: return store.plugins.count
        case .templates: return store.templates.count
        default: return nil
        }
    }

    private var sidebar: some View {
        VStack(spacing: 0) {
            ManagerDragArea().frame(height: 52).overlay(alignment: .leading) {
                AppUpdateVersionButton(updater: updater, store: store, presenter: updatePopover)
                    .padding(.leading, 82)
                    .onChange(of: navigation.updatesRequested, initial: true) {
                        if navigation.updatesRequested {
                            navigation.updatesRequested = false
                            DispatchQueue.main.async { updatePopover.show(store: store) }
                        }
                    }
            }
            ScrollView {
                VStack(spacing: 18) {
                    group("身份", [.instances, .running, .sleeping, .production, .testing])
                    group("资源库", [.runtimes, .network, .plugins, .templates])
                    group("自动化", [.mcp, .system, .activity])
                }.padding(12)
            }
            Divider()
            HStack {
                Button { navigation.open(.settings) } label: { Label("开机启动", systemImage: "power") }
                    .buttonStyle(.plain)
                Spacer()
                Toggle("开机启动", isOn: Binding(get: { launchAtLogin.isEnabled }, set: { value in
                    if value { _ = launchAtLogin.setEnabled(true) }
                    else { confirmDisableLogin = true }
                }))
                .toggleStyle(.switch).labelsHidden().controlSize(.small)
                .disabled(launchAtLogin.status == .unavailable)
            }.help(launchAtLogin.statusDetail).padding(.horizontal, 21).frame(height: 44)
            Button { navigation.open(.settings) } label: {
                HStack {
                    Label("设置", systemImage: "gearshape")
                    Spacer()
                    Text("⌘ ,").foregroundStyle(.secondary)
                }.padding(.horizontal, 21).frame(height: 36).contentShape(Rectangle())
            }.keyboardShortcut(",").buttonStyle(.plain).padding(.bottom, 8)
                .accessibilityIdentifier("workspace.settings")
        }.frame(width: 220).background(.regularMaterial)
    }

    private func header(compact: Bool) -> some View {
        HStack(spacing: 12) {
            Text(navigation.selection.toolbarTitle).font(.system(size: 15, weight: .semibold))
                .fixedSize().allowsHitTesting(false)
            Spacer(minLength: 4)
            Button { showCommands = true } label: {
                HStack {
                    Image(systemName: "magnifyingglass")
                    Text("搜索身份、页面或命令…").lineLimit(1)
                    Spacer()
                    Text("⌘ K").font(.caption)
                }.foregroundStyle(.secondary).padding(.horizontal, 10)
                .frame(maxWidth: 264, minHeight: 30)
                .background(Color.primary.opacity(0.055), in: RoundedRectangle(cornerRadius: 7))
            }.buttonStyle(.plain).keyboardShortcut("k")
            Button { navigation.open(.running) } label: {
                HStack(spacing: 5) {
                    Circle().frame(width: 7, height: 7)
                    Text("\(store.runningInstances.count) 个运行中")
                }.padding(6).background(.green.opacity(0.10), in: RoundedRectangle(cornerRadius: 6))
            }.buttonStyle(.plain).foregroundStyle(WorkspaceStyle.success).fixedSize()
            if !compact {
                Button { navigation.open(.network) } label: {
                    Label("\(store.settings.presetProxyHost):\(store.settings.presetProxyPort)", systemImage: "shield")
                        .lineLimit(1).padding(6).background(.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 6))
                }.buttonStyle(.plain).help("预设代理").frame(maxWidth: 148)
            }
            HStack(spacing: 0) {
                Button { openNew() } label: {
                    Label("新建身份", systemImage: "plus").padding(.horizontal, 11).frame(height: 32).contentShape(Rectangle())
                }.buttonStyle(.plain).keyboardShortcut("n")
                    .accessibilityIdentifier("workspace.newIdentity")
                Color.white.opacity(0.35).frame(width: 1, height: 20)
                Menu {
                    Button("直连启动") { store.launchConfigured(usePresetProxy: false) }
                    Button("使用预设代理启动") { store.launchConfigured(usePresetProxy: true) }
                    Divider()
                    ForEach(store.templates) { template in
                        Button(template.name) { openNew(template) }
                    }
                    Button("高级向导…") { wizardInput = LaunchWizardInput(); showWizard = true }
                } label: {
                    Image(systemName: "chevron.down").frame(width: 28, height: 32).contentShape(Rectangle())
                }.menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("更多启动选项")
            }.fixedSize().fontWeight(.semibold).foregroundStyle(scheme == .dark ? Color.black : .white)
                .background(Color.managerAccent(scheme), in: RoundedRectangle(cornerRadius: 7))
                .disabled(store.isLaunching)
                .popover(isPresented: $showNew, arrowEdge: .bottom) {
                    NewIdentityPanel(store: store, initial: chosenTemplate) { action in
                        showNew = false
                        switch action {
                        case .advanced(let input): wizardInput = input; showWizard = true
                        case .browsers: navigation.open(.runtimes)
                        case .started: navigation.open(.instances)
                        case .cancel: break
                        }
                    }
                }
        }.font(.system(size: 12)).padding(.horizontal, 18).frame(height: 52).background(ManagerDragArea())
    }

}

@MainActor
private struct SystemRunningIndicator: View {
    @ObservedObject var controller: SystemControlController
    var body: some View {
        if controller.phase == .running { Circle().fill(.green).frame(width: 7, height: 7).help("电脑控制已开启") }
    }
}

private struct ManagerSidebarRow: View {
    let controller: SystemControlController
    let section: ManagerSection
    let isSelected: Bool
    let count: Int?
    let active: Bool
    let sessionActivity: [BrowserActivitySession]
    let action: () -> Void
    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 9) {
                if section.identityTag != nil {
                    Circle().fill(section == .production ? Brand.orange : Color.purple)
                        .frame(width: 8, height: 8).frame(width: 17)
                } else {
                    Image(systemName: section.icon)
                        .foregroundStyle(isSelected ? Brand.orange : Color.secondary)
                        .frame(width: 17)
                }
                Text(section.rawValue)
                    .lineLimit(1)
                    .fixedSize(horizontal: true, vertical: false)
                    .foregroundStyle(isSelected && section.identityTag != nil ? Brand.orange : Color.primary)
                Spacer()
                if section == .mcp {
                    TimelineView(.periodic(from: .now, by: 5)) { time in
                        let sessions = Set(sessionActivity.filter { time.date.timeIntervalSince($0.timestamp) < 60 }.map(\.clientID))
                        if !sessions.isEmpty {
                            Text("\(sessions.count) 个会话").font(.caption.bold()).foregroundStyle(Brand.orange)
                                .padding(.horizontal, 6).padding(.vertical, 2)
                                .background(Brand.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 4))
                                .help("过去一分钟操作过运行中身份的 MCP 会话")
                        } else if active {
                            Circle().fill(.green).frame(width: 7, height: 7).help("实例管理服务已开启")
                        }
                    }
                }
                if section == .system { SystemRunningIndicator(controller: controller) }
                if let count, section != .network || count > 0 {
                    Text(String(count)).font(.caption.monospacedDigit())
                        .foregroundStyle(section == .network ? Color.red : Color.secondary)
                }
            }
                .font(.system(size: 13, weight: isSelected ? .semibold : .medium))
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 10)
                .frame(height: 30)
                .background(
                    isSelected ? (section.identityTag == nil ? Color.primary.opacity(0.08) : Brand.orange.opacity(0.12))
                        : Color.primary.opacity(isHovered ? 0.055 : 0),
                    in: RoundedRectangle(cornerRadius: 8)
                )
                .overlay(alignment: .leading) {
                    if isSelected && section.identityTag == nil {
                        Capsule().fill(Brand.orange).frame(width: 3, height: 20).padding(.leading, 1)
                    }
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { isHovered = $0 }
        .accessibilityIdentifier("workspace.nav.\(section)")
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }
}
