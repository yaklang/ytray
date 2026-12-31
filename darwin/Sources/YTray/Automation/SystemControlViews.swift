import AppKit
import SwiftUI

struct ComputerControlBar: View {
    @ObservedObject var controller: SystemControlController
    let open: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: "desktopcomputer").font(.system(size: 17, weight: .medium))
                .foregroundStyle(controller.isActive ? Brand.orange : .secondary)
            Button(action: open) {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 6) {
                        Text("电脑控制").font(.system(size: 12, weight: .semibold))
                        if controller.isActive {
                            Text(controller.statusText).font(.system(size: 9, weight: .medium)).foregroundStyle(Brand.orange)
                        }
                    }
                    Text(controller.phase == .failed ? "启用失败，点击查看详情" : controller.isActive ? "控制当前桌面 · 可随时关闭" : "开启后允许 Agent 操作本机桌面")
                        .font(.system(size: 10)).foregroundStyle(controller.phase == .failed ? Color.red : .secondary)
                }.frame(maxWidth: .infinity, alignment: .leading)
            }.buttonStyle(.plain)
            ComputerControlSwitch(controller: controller)
        }
        .padding(.horizontal, 11).frame(height: 64)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 9))
        .overlay(RoundedRectangle(cornerRadius: 9).stroke(controller.isActive ? Brand.orange.opacity(0.25) : Color.primary.opacity(0.07)))
    }
}

struct ComputerControlSwitch: View {
    @ObservedObject var controller: SystemControlController
    @State private var showPermissions = false
    @State private var showError = false

    var body: some View {
        Toggle("启用电脑控制", isOn: Binding(get: { controller.isActive }, set: { enabled in
            if !enabled { controller.stop(); return }
            controller.refreshHostPermissions()
            if !controller.hostPermissions.isGranted { showPermissions = true }
            else {
                Task {
                    let enabled = await controller.enableIfAuthorized()
                    if !enabled { showError = controller.phase == .failed }
                }
            }
        }))
        .toggleStyle(.switch).labelsHidden().controlSize(.small).tint(Brand.orange)
        .accessibilityLabel("启用电脑控制")
        .sheet(isPresented: $showPermissions) { ComputerControlPermissionView(controller: controller) }
        .alert("无法启用电脑控制", isPresented: $showError) {
            Button("知道了", role: .cancel) {}
        } message: { Text(controller.lastError) }
    }
}

struct ComputerControlPermissionView: View {
    @ObservedObject var controller: SystemControlController
    @Environment(\.dismiss) private var dismiss
    @State private var message = ""
    private let refresh = Timer.publish(every: 1, on: .main, in: .common).autoconnect()

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            HStack(spacing: 12) {
                Image(systemName: "hand.raised.circle.fill").font(.system(size: 34)).foregroundStyle(Brand.orange)
                VStack(alignment: .leading, spacing: 4) {
                    Text("启用电脑控制").font(.title2.bold())
                    Text("请先为 \(AppEnvironment.displayName) 授予以下系统权限").font(.callout).foregroundStyle(.secondary)
                }
            }
            Text("授权后，Agent 可以读取当前桌面并操作应用。你可以随时关闭小组件中的开关，停止控制。")
                .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            VStack(spacing: 0) {
                permissionRow("辅助功能", detail: "读取应用控件、点击、输入与按键", symbol: "accessibility", granted: controller.hostPermissions.accessibility,
                              request: controller.requestAccessibilityPermission, pane: "Privacy_Accessibility")
                Divider().padding(.horizontal, 12)
                permissionRow("屏幕录制", detail: "读取窗口截图与桌面画面", symbol: "rectangle.inset.filled", granted: controller.hostPermissions.screenRecording,
                              request: controller.requestScreenRecordingPermission, pane: "Privacy_ScreenCapture")
            }
            .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 10))
            DisclosureGroup("当前授权的应用身份") {
                VStack(alignment: .leading, spacing: 6) {
                    Text(Bundle.main.bundleURL.path).textSelection(.enabled)
                    Text("Bundle ID：\(Bundle.main.bundleIdentifier ?? "未知")")
                    if let identity = AppSigningIdentity.current {
                        Text(identity.isAdHoc ? "临时签名：重建后旧授权可能失效" : "稳定签名 · Team \(identity.teamIdentifier ?? "未知")")
                        if let hash = identity.codeHash { Text("当前代码：\(hash.prefix(12))…").textSelection(.enabled) }
                    }
                    Button("在 Finder 中定位本应用") { NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL]) }
                }.font(.caption).padding(.top, 8)
            }.font(.caption)
            if AppSigningIdentity.current?.isAdHoc == true {
                Text("当前是临时签名开发包，重建后 macOS 可能拒绝旧授权。请使用固定签名的开发构建，再在权限列表中重新添加本应用一次。")
                    .font(.caption).foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
            }
            Text(message.isEmpty ? "授权后点“检查并开启”。若系统提示需要重启，点“重启并应用权限”，重开后会回到电脑控制页面。" : message)
                .font(.caption).foregroundStyle(message.isEmpty ? Color.secondary : Color.red)
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("申请所需权限") { controller.requestPermissions() }
                ApplicationRestartButton().controlSize(.small)
                Spacer()
                Button("取消", role: .cancel) {
                    if controller.phase == .starting { controller.stop() }
                    dismiss()
                }.keyboardShortcut(.cancelAction)
                Button(controller.phase == .starting ? "正在开启…" : "检查并开启") {
                    Task {
                        if await controller.enableIfAuthorized() { dismiss() }
                        else { message = controller.hostPermissions.isGranted ? controller.lastError : "系统仍未认可当前进程的权限。如果刚授权，请先点“重启并应用权限”；重启后仍不可用时，再检查列表中的应用是否与当前签名身份匹配。" }
                    }
                }
                .buttonStyle(.borderedProminent).tint(Brand.orange)
                .disabled(controller.phase == .starting).keyboardShortcut(.defaultAction)
            }
        }
        .padding(24).frame(width: 480)
        .background(Color(nsColor: .windowBackgroundColor))
        .onAppear { controller.refreshHostPermissions() }
        .onReceive(refresh) { _ in controller.refreshHostPermissions() }
        .onDisappear { if controller.phase == .starting { controller.stop() } }
    }

    private func permissionRow(_ title: String, detail: String, symbol: String, granted: Bool, request: @escaping () -> Void, pane: String) -> some View {
        HStack(spacing: 12) {
            Image(systemName: symbol).font(.system(size: 20)).frame(width: 26).foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(.system(size: 13, weight: .semibold))
                Text(detail).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if granted { Label("已授权", systemImage: "checkmark.circle.fill").font(.caption).foregroundStyle(.green) }
            else {
                Button("授权", action: request)
                Button("打开设置") {
                    guard let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(pane)"),
                          NSWorkspace.shared.open(url) else { message = "无法打开系统设置，请手动前往隐私与安全性。"; return }
                }
            }
        }.padding(14)
    }
}

struct SystemControlPage: View {
    @ObservedObject var controller: SystemControlController
    @ObservedObject var mcp: YTrayMCPController
    let navigation: ManagerNavigation
    @State private var showToken = false
    @State private var tokenCopied = false
    @State private var copied = false
    @State private var showPermissions = false
    @State private var showTools = false
    @State private var confirmAuthorizationRefresh = false
    @State private var refreshingAuthorization = false
    @State private var authorizationRefreshed = false
    @State private var authorizationError = ""

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    LibraryHeading(title: "电脑控制", note: "允许 MCP 客户端读取窗口与控件、截图，并在当前桌面点击和输入。")
                    Spacer()
                    Button("MCP 接入") { navigation.open(.mcp) }
                }
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 12) {
                        Image(systemName: "desktopcomputer").font(.title2).foregroundStyle(Brand.orange)
                            .frame(width: 46, height: 46).background(Brand.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 12))
                        VStack(alignment: .leading, spacing: 5) {
                            Text(controller.busy ? "正在操作，请留意屏幕提示" : controller.statusText).font(.title3.bold())
                            Text("http://127.0.0.1:\(mcp.configuredPort)/system/mcp")
                                .font(.caption.monospaced()).foregroundStyle(.secondary).textSelection(.enabled)
                        }
                        Spacer()
                        if controller.isActive {
                            Button("停止控制", role: .destructive) { controller.stop() }.buttonStyle(.borderedProminent)
                        } else {
                            Button("授权开启") {
                                controller.refreshHostPermissions()
                                if controller.hostPermissions.isGranted { Task { _ = await controller.enableIfAuthorized() } }
                                else { showPermissions = true }
                            }.buttonStyle(ManagerButtonStyle(emphasis: .primary))
                        }
                    }
                    if controller.phase == .running, let start = controller.startedAt {
                        HStack {
                            Text("已开启")
                            Text(start, style: .timer).monospacedDigit().frame(width: 80)
                            Text("本次保留 \(controller.recentActivity.count) 条操作")
                            if let last = controller.recentActivity.first { Text(last.timestamp, style: .relative) }
                        }.foregroundStyle(.secondary)
                    } else if !controller.isActive {
                        Toggle("允许切换应用与使用鼠标、键盘", isOn: $controller.allowForegroundDraft)
                            .font(.callout).tint(Brand.orange)
                    }
                }.workspaceCard()
                Grid(alignment: .topLeading, horizontalSpacing: 14, verticalSpacing: 14) {
                    GridRow {
                        readiness
                        credentials
                    }
                    GridRow {
                        recentOperations
                        connectionOptions
                    }
                }
                if !controller.lastError.isEmpty { Text(controller.lastError).foregroundStyle(.red).textSelection(.enabled) }
            }.padding(WorkspaceStyle.inset)
        }
        .background(Color(nsColor: .windowBackgroundColor))
        .onAppear { controller.refreshHostPermissions() }
        .sheet(isPresented: $confirmAuthorizationRefresh) {
            ManagerConfirmation(title: "刷新电脑控制授权", icon: "key",
                                message: "旧 MCP 配置会立即失效。请复制新配置并更新已接入的客户端。", action: "刷新授权") {
                refreshAuthorization()
            }
        }
        .sheet(isPresented: $showPermissions) { ComputerControlPermissionView(controller: controller) }
        .sheet(isPresented: $showTools) {
            MCPToolCatalog(service: .computer, groups: [
                (.identity, MCPServer.tools), (.browser, mcp.toolDefinitions), (.computer, controller.mcpToolDefinitions)
            ])
        }
        .onDisappear { resetCredentialDisplay() }
        .onChange(of: controller.sessionID) { resetCredentialDisplay() }
        .onChange(of: mcp.configuredPort) { resetCredentialDisplay() }
        .onChange(of: mcp.phase) { resetCredentialDisplay() }
        .onChange(of: controller.phase) { resetCredentialDisplay() }
    }

    private func resetCredentialDisplay() {
        copied = false
        tokenCopied = false
        showToken = false
    }

    private var readiness: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("就绪检查").font(.headline)
                Spacer()
                Button("重新检查") { controller.refreshHostPermissions() }
            }
            Divider()
            Label(controller.hostPermissions.accessibility ? "辅助功能已授权" : "需要辅助功能权限",
                  systemImage: controller.hostPermissions.accessibility ? "checkmark.circle.fill" : "exclamationmark.circle")
                .foregroundStyle(controller.hostPermissions.accessibility ? Color.green : .orange)
            Label(controller.hostPermissions.screenRecording ? "屏幕录制已授权" : "需要屏幕录制权限",
                  systemImage: controller.hostPermissions.screenRecording ? "checkmark.circle.fill" : "exclamationmark.circle")
                .foregroundStyle(controller.hostPermissions.screenRecording ? Color.green : .orange)
            Button("管理权限") { showPermissions = true }
        }.workspaceCard()
    }

    private var credentials: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("接入凭据 · Bearer").font(.headline)
            if let token = controller.activeToken, mcp.phase == .running {
                Text(showToken ? token : String(token.prefix(4)) + "••••••••" + String(token.suffix(4)))
                    .font(.caption.monospaced()).textSelection(.enabled)
                HStack {
                    Button(showToken ? "隐藏" : "显示") { showToken.toggle() }
                    Button(tokenCopied ? "已复制" : "复制令牌") { tokenCopied = copy(token) }
                }
            } else {
                Text("开启控制和接入服务后可复制凭据。").foregroundStyle(.secondary)
            }
            HStack {
                Button(copied ? "已复制" : "复制 MCP 配置") {
                    do {
                        if let text = try controller.configurationJSON(port: mcp.configuredPort) { copied = copy(text) }
                    } catch { authorizationError = error.localizedDescription }
                }.disabled(refreshingAuthorization || controller.phase != .running || mcp.phase != .running)
                Button("刷新授权") { confirmAuthorizationRefresh = true }
                    .disabled(refreshingAuthorization || controller.phase == .starting)
            }
            if authorizationRefreshed { Text("授权已刷新，请更新客户端配置。").font(.caption) }
            if !authorizationError.isEmpty { Text(authorizationError).font(.callout).foregroundStyle(.red) }
        }.workspaceCard()
    }

    private func copy(_ text: String) -> Bool {
        NSPasteboard.general.clearContents()
        let success = NSPasteboard.general.setString(text, forType: .string)
        authorizationError = success ? "" : "无法写入剪贴板，请重试。"
        return success
    }

    private var recentOperations: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("最近操作").font(.headline)
            if let activity = controller.activity {
                activityRow(activity)
            } else {
                HStack(spacing: 12) {
                    Image(systemName: "paperplane").font(.title2).foregroundStyle(Brand.orange)
                    VStack(alignment: .leading, spacing: 4) {
                        Text("操作时，屏幕边缘会亮起陶土红氛围灯。")
                        Text("飞镖光标标出位置，顶部显示动作与结果。输入内容只显示字符数。")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                }.padding(.vertical, 5)
            }
            let recent = controller.recentActivity.filter { $0.id != controller.activity?.id }
            if !recent.isEmpty {
                Divider()
                ForEach(recent.prefix(5)) { activityRow($0) }
            }
        }.workspaceCard()
    }

    private var connectionOptions: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("权限与连接设置").font(.headline)
            Button("查看 MCP 工具（\(controller.mcpToolDefinitions.count)）") { showTools = true }
            if mcp.phase != .running {
                Button("启动接入服务") { mcp.setEnabled(true); mcp.startIfEnabled() }
            }
            TextField("允许的网页来源（留空仅限本机 AI）", text: $controller.allowedOriginDraft)
                .textFieldStyle(.roundedBorder).disabled(controller.isActive)
            Text("如需接入网页，请先停止控制，再填写完整来源。").font(.caption).foregroundStyle(.secondary)
            if let expiry = controller.expiresAt, controller.isActive {
                Text("自动暂停时间 \(expiry.formatted(date: .omitted, time: .shortened))").font(.caption)
            }
            ApplicationRestartButton()
        }.workspaceCard()
    }

    private func refreshAuthorization() {
        refreshingAuthorization = true
        authorizationRefreshed = false
        authorizationError = ""
        Task {
            defer { refreshingAuthorization = false }
            do {
                try await controller.refreshAuthorization()
                resetCredentialDisplay()
                authorizationRefreshed = true
            } catch {
                authorizationError = error.localizedDescription
            }
        }
    }

    private func activityRow(_ feedback: DesktopOperationFeedback) -> some View {
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: feedback.phase == .completed ? "checkmark.circle.fill" : feedback.phase.isWorking ? "paperplane.fill" : "exclamationmark.circle.fill")
                .foregroundStyle(Brand.orange).font(.system(size: 18)).frame(width: 24)
            VStack(alignment: .leading, spacing: 4) {
                Text(feedback.summary).font(.callout.weight(.medium))
                Text(feedback.note.isEmpty ? feedback.context : feedback.note).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            Text(feedback.phase.label).font(.caption).foregroundStyle(.secondary)
        }
    }

}
