import AppKit
import SwiftUI

@MainActor
struct SettingsPage: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var launchAtLogin: LaunchAtLoginManager
    @ObservedObject private var updater = AppUpdateManager.shared
    let quitApplication: () -> Void
    let refreshEdgeDock: () -> Void
    let showUpdates: () -> Void

    @Environment(\.dismiss) private var dismiss
    @AppStorage("managerAppearance") private var appearance = ManagerAppearance.system
    @AppStorage(EdgeDockPreferences.enabledKey) private var edgeEnabled = true
    @AppStorage(EdgeDockPreferences.leftKey) private var edgeLeft = false
    @State private var confirmDisableLogin = false
    private enum Section: String, CaseIterable {
        case general = "通用", appearance = "外观", startup = "启动默认", isolation = "隔离行为", updates = "更新", diagnostics = "诊断"

        var icon: String {
            switch self {
            case .general: return "gearshape"
            case .appearance: return "paintpalette"
            case .startup: return "play"
            case .isolation: return "shield"
            case .updates: return "arrow.triangle.2.circlepath"
            case .diagnostics: return "waveform.path.ecg"
            }
        }
    }

    @State private var section = Section.general

    var body: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 2) {
                Text("设置").font(.headline).padding(10)
                ForEach(Section.allCases, id: \.self) { title in
                    Button { section = title } label: {
                        HStack {
                            Capsule().fill(section == title ? Brand.orange : .clear).frame(width: 3, height: 15)
                            Image(systemName: title.icon).frame(width: 18)
                            Text(title.rawValue).fontWeight(section == title ? .semibold : .regular)
                            Spacer()
                        }.frame(height: 35).contentShape(Rectangle())
                            .background(Brand.orange.opacity(section == title ? 0.12 : 0), in: RoundedRectangle(cornerRadius: 7))
                    }.buttonStyle(.plain)
                }
                Spacer()
            }.padding(10).frame(width: 180)
            Divider()
            VStack(spacing: 0) {
                HStack {
                    Text(section.rawValue).font(.title3.bold())
                    Spacer()
                    Button { dismiss() } label: { Image(systemName: "xmark") }
                        .buttonStyle(.plain).keyboardShortcut(.cancelAction).help("关闭")
                }.padding(.horizontal, 22).padding(.top, 18)
                ScrollView {
                    VStack(alignment: .leading, spacing: 14) {
                        switch section {
                        case .general:
                            general
                            Text("外观").font(.headline)
                            themes
                        case .appearance: themes
                        case .startup:
                            startupPanel
                            advancedFlagsPanel
                        case .isolation: browserBehaviorPanel
                        case .updates:
                            Text("YTray v\(updater.currentVersion)").fontWeight(.medium)
                            Text(updater.statusText).foregroundStyle(.secondary)
                            updateToggle
                            Button("查看应用与插件更新", action: showUpdates)
                        case .diagnostics:
                            Text(store.diagnosticLogPath).textSelection(.enabled).foregroundStyle(.secondary)
                            Button("打开诊断日志") { store.openDiagnosticLog() }
                            Divider()
                            Text("退出 YTray 后，已启动的浏览器可以继续运行。").foregroundStyle(.secondary)
                            Button("退出 YTray", action: quitApplication)
                                .buttonStyle(ManagerButtonStyle(emphasis: .destructive))
                                .keyboardShortcut("q", modifiers: .command)
                        }
                    }.padding(22).frame(maxWidth: .infinity, alignment: .leading)
                }.id(section)
                Divider()
                HStack {
                    Label("更改自动保存", systemImage: "checkmark").font(.callout).foregroundStyle(.secondary)
                    Spacer()
                    Button("完成") { dismiss() }.keyboardShortcut(.defaultAction).buttonStyle(ManagerButtonStyle(emphasis: .primary))
                        .accessibilityIdentifier("workspace.settings.done")
                }.padding(.horizontal, 20).frame(height: 48)
            }.background(Color(nsColor: .controlBackgroundColor))
        }
        .tint(Brand.orange)
        .onChange(of: store.settings) { store.saveSettings() }
        .onChange(of: edgeEnabled) { refreshEdgeDock() }
        .onChange(of: edgeLeft) { refreshEdgeDock() }
        .sheet(isPresented: $confirmDisableLogin) {
            DisableLoginSheet(manager: launchAtLogin)
        }
    }

    private var general: some View {
        VStack(spacing: 0) {
            settingToggle("开机自动启动", detail: launchAtLogin.statusDetail, isOn: Binding(
                get: { launchAtLogin.isEnabled }, set: { enabled in
                    if enabled { _ = launchAtLogin.setEnabled(true) }
                    else { confirmDisableLogin = true }
                }
            )).disabled(launchAtLogin.status == .unavailable)
            HStack {
                Button("刷新登录状态") { launchAtLogin.refresh() }
                    .accessibilityIdentifier("workspace.settings.refreshLogin")
                Button("打开系统登录项设置") { launchAtLogin.openSystemSettings() }
            }
            if let error = launchAtLogin.errorMessage { Text(error).font(.caption).foregroundStyle(.red) }
            Divider()
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("屏幕边缘悬浮条").fontWeight(.medium)
                    Text("贴边悬停展开小组件").font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                Picker("位置", selection: $edgeLeft) {
                    Text("左侧").tag(true)
                    Text("右侧").tag(false)
                }.labelsHidden().pickerStyle(.segmented).frame(width: 110).disabled(!edgeEnabled)
                Toggle("屏幕边缘悬浮条", isOn: $edgeEnabled).labelsHidden().toggleStyle(.switch)
            }.frame(minHeight: 54)
            Divider()
            HStack {
                Text("关闭主窗口时保留在菜单栏")
                Spacer()
                Text("始终开启").foregroundStyle(.secondary)
            }.frame(height: 46)
            Divider()
            updateToggle
            Divider()
        }
    }

    private var updateToggle: some View {
        settingToggle("自动检查更新", detail: "在后台检查 YTray 的可用版本。", isOn: $updater.automaticallyChecks)
            .disabled(!updater.updatesEnabled)
    }

    private var themes: some View {
        HStack(spacing: 10) {
            theme(.system, "跟随系统")
            theme(.light, "浅色")
            theme(.dark, "深色")
        }
    }

    private func theme(_ value: ManagerAppearance, _ title: String) -> some View {
        let selected = appearance == value
        return Button { appearance = value } label: {
            VStack(spacing: 8) {
                HStack(spacing: 0) {
                    if value != .dark { Color(white: 0.96) }
                    if value != .light { Color(white: 0.12) }
                }.frame(height: 48).clipShape(RoundedRectangle(cornerRadius: 6))
                    .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.primary.opacity(0.10)))
                Text(selected ? "●  \(title)" : title).foregroundStyle(selected ? Brand.orange : Color.secondary)
            }.padding(10).frame(maxWidth: .infinity)
                .background(selected ? Brand.orange.opacity(0.10) : Color.primary.opacity(0.025), in: RoundedRectangle(cornerRadius: 8))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(selected ? Brand.orange : Color.primary.opacity(0.10)))
        }.buttonStyle(.plain)
    }

    private var advancedFlagsPanel: some View {
        GroupBox {
            VStack(alignment: .leading, spacing: 6) {
                TextEditor(text: $store.settings.additionalFlags)
                    .font(.system(size: 12, design: .monospaced))
                    .frame(height: 72)
                    .scrollContentBackground(.hidden)
                    .padding(6)
                    .background(Color(nsColor: .textBackgroundColor), in: RoundedRectangle(cornerRadius: 7))
                    .overlay(RoundedRectangle(cornerRadius: 7).stroke(Color.primary.opacity(0.12)))
                Text("每行一个 --flag。实例隔离、调试端口、代理和插件由 YTray 管理。")
                    .font(.system(size: 11)).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(4)
        } label: {
            Label("Chrome 高级参数", systemImage: "terminal")
        }
    }

    private var startupPanel: some View {
        GroupBox {
            Grid(alignment: .leading, horizontalSpacing: 10, verticalSpacing: 8) {
                GridRow {
                    Text("默认运行时").foregroundStyle(.secondary)
                    RuntimeSelection(choices: store.runtimes, selection: $store.settings.defaultRuntimeID)
                }
                GridRow {
                    Text("启动地址").foregroundStyle(.secondary)
                    TextField("chrome://newtab", text: $store.settings.homeURL)
                        .textFieldStyle(ManagerTextFieldStyle())
                }
                GridRow {
                    Text("调试端口").foregroundStyle(.secondary)
                    HStack(spacing: 8) {
                        TextField("9222", value: $store.settings.debugPort, format: .number)
                            .textFieldStyle(ManagerTextFieldStyle())
                            .frame(width: 80)
                        Text("占用时自动递增")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
            }
            .font(.callout)
            .padding(4)
        } label: {
            Label("默认启动", systemImage: "play.circle")
        }
    }

    private var browserBehaviorPanel: some View {
        GroupBox {
            VStack(spacing: 0) {
                settingToggle(
                    "启动后自动连接 Yakit",
                    detail: "仅自动批准当前 YTray 启动或恢复的实例",
                    isOn: $store.settings.autoConnectYakit
                )
                Divider()
                settingToggle(
                    "限制 WebRTC 本地 IP 暴露",
                    detail: "禁止非代理 UDP 连接",
                    isOn: $store.settings.restrictWebRTC
                )
                Divider()
                settingToggle(
                    "关闭浏览器通知",
                    detail: "减少测试过程中的系统提示",
                    isOn: $store.settings.disableNotifications
                )
                Divider()
                settingToggle(
                    "忽略证书错误",
                    detail: "适用于本地代理与网络调试",
                    isOn: $store.settings.ignoreCertificateErrors
                )
                Divider()
                settingToggle(
                    "测试模式（--test-type）",
                    detail: "隐藏命令行参数提示；会改变部分浏览器行为",
                    isOn: $store.settings.useTestType
                )
                if AppEnvironment.instanceColorThemesEnabled {
                    Divider()
                    settingToggle(
                        "使用 A/B/C 独立主题色",
                        detail: "仅影响之后创建的新实例",
                        isOn: $store.settings.colorizeBrowserInstances
                    )
                }
            }
            .padding(.horizontal, 8)
        } label: {
            Label("浏览器默认行为", systemImage: "switch.2")
        }
    }

    private func settingToggle(_ title: String, detail: String, isOn: Binding<Bool>) -> some View {
        ManagerToggleRow(title: title, detail: detail, isOn: isOn)
    }
}
