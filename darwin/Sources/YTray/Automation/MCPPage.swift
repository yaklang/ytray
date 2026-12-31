import AppKit
import SwiftUI

@MainActor
struct MCPPage: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    @ObservedObject var mcp: YTrayMCPController
    @State private var copied = ""

    @ObservedObject var computer: SystemControlController
    @State private var client = MCPClientConfig.Client.cursor
    @State private var catalogPresented = false
    @State private var catalogService: MCPClientConfig.Kind?

    private var guide: String {
        switch client {
        case .cursor: return "将服务合并到 ~/.cursor/mcp.json"
        case .vsCode: return "将服务合并到工作区的 .vscode/mcp.json"
        case .codexCLI: return "将服务合并到 ~/.codex/config.toml"
        case .claudeDesktop: return "下方为 HTTP 服务参数。仅支持本地 stdio 的客户端需要另配适配器。"
        default: return "将配置合并到支持 Streamable HTTP 的客户端。"
        }
    }

    private var browserOn: Bool { mcp.isEnabled && mcp.phase == .running }
    private var computerOn: Bool { computer.phase == .running && mcp.phase == .running }
    private var services: [MCPClientConfig.Service] {
        mcp.runningServices(computer: computer)
    }

    var body: some View {
        GeometryReader { bounds in
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    HStack {
                        LibraryHeading(title: "MCP 接入", note: "让本机 AI 客户端管理身份、操作网页或控制电脑。")
                        Text("\(services.count) / 3 项服务运行中").foregroundStyle(.secondary)
                        Button("工具清单") { openCatalog(nil) }
                        Button(copied == "all" ? "已复制" : "复制 MCP 配置") {
                            copyConfig(services, key: "all")
                        }.disabled(services.isEmpty).buttonStyle(ManagerButtonStyle(emphasis: .primary))
                    }
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 12), count: bounds.size.width >= 805 ? 3 : 1), spacing: 12) {
                        card(.identity, "person.2", MCPServer.endpoint, MCPServer.tools.count, store.isMCPAvailable) {
                            Toggle("身份管理", isOn: Binding(get: { store.isMCPAvailable }, set: { enabled in
                                if enabled { _ = store.startMCPService() } else { store.stopMCPService() }
                            })).labelsHidden()
                        }
                        card(.browser, "globe", mcp.endpoint, mcp.toolDefinitions.count, browserOn) {
                            Toggle("浏览器控制", isOn: Binding(get: { mcp.isEnabled }, set: { mcp.setEnabled($0) })).labelsHidden()
                        }
                        card(.computer, "desktopcomputer", "http://127.0.0.1:\(mcp.configuredPort)/system/mcp",
                             computer.mcpToolDefinitions.count, computerOn) {
                            ComputerControlSwitch(controller: computer)
                        }
                    }
                    HStack {
                        Toggle("随 YTray 启动身份管理服务", isOn: Binding(
                            get: { store.settings.mcpAutoStart }, set: { store.setMCPAutoStart($0) }
                        ))
                        Spacer()
                        Text(store.mcpStatusMessage).lineLimit(1)
                        Text(mcp.statusText).lineLimit(1)
                        Button("电脑控制设置") { navigation.open(.system) }
                    }.font(.caption).foregroundStyle(.secondary)
                    HStack {
                        Text("浏览器与电脑控制端口")
                        Text(YTrayMCPController.host).font(.callout.monospaced())
                        TextField("端口", text: $mcp.draftPort)
                            .frame(width: 76).onSubmit { mcp.applyPort() }
                        Button("应用端口") { mcp.applyPort() }
                        if let message = mcp.validationMessage {
                            Text(message).foregroundStyle(.red)
                        } else {
                            Text("修改后请重新复制连接配置").foregroundStyle(.secondary)
                        }
                    }.font(.callout)
                    if bounds.size.width >= 870 {
                        HStack(alignment: .top, spacing: 14) { connection; controls.frame(width: bounds.size.width * 0.36) }
                    } else {
                        connection
                        controls
                    }
                }.padding(WorkspaceStyle.inset)
            }
        }
        .sheet(isPresented: $catalogPresented) {
            MCPToolCatalog(service: catalogService, groups: [
                (.identity, MCPServer.tools), (.browser, mcp.toolDefinitions), (.computer, computer.mcpToolDefinitions)
            ])
        }
    }

    private func openCatalog(_ service: MCPClientConfig.Kind?) {
        catalogService = service
        catalogPresented = true
    }

    private func card<Switch: View>(_ kind: MCPClientConfig.Kind, _ icon: String, _ url: String,
                                    _ count: Int, _ on: Bool, @ViewBuilder toggle: () -> Switch) -> some View {
        let name = kind.rawValue
        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                Label(kind.title, systemImage: icon).font(.headline)
                Spacer()
                toggle().toggleStyle(.switch).tint(Brand.orange)
            }
            StatusBadge(text: "\(on ? "运行中" : "未接入")  ·  \(count) 个工具", color: on ? .green : .secondary)
            Text(url).font(.caption.monospaced()).textSelection(.enabled).lineLimit(1).minimumScaleFactor(0.8)
                .padding(8).frame(maxWidth: .infinity, alignment: .leading)
                .background(Color.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 7))
            HStack {
                Button(copied == name ? "已复制" : "复制配置") {
                    let entries = services.filter { $0.name == name }
                    if !entries.isEmpty { copyConfig(entries, key: name) }
                }.disabled(!on)
                Button { copy(url, key: url) } label: {
                    Image(systemName: copied == url ? "checkmark" : "doc.on.doc")
                }.help("复制地址")
                Button("查看工具") { openCatalog(kind) }
            }
        }.workspaceCard()
    }

    private var configurationPreview: String {
        guard !services.isEmpty else { return "请先在上方开启需要接入的服务。" }
        do { return try MCPClientConfig.render(services, client: client, preview: true) }
        catch { return error.localizedDescription }
    }

    private func copyConfig(_ entries: [MCPClientConfig.Service], key: String) {
        do { copy(try MCPClientConfig.render(entries, client: client, preview: false), key: key) }
        catch { NSAlert(error: error).runModal() }
    }

    private var connection: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("接入客户端").font(.headline)
            Picker("客户端", selection: $client) {
                ForEach(MCPClientConfig.Client.allCases, id: \.self) { Text($0.rawValue).tag($0) }
            }.labelsHidden().pickerStyle(.segmented)
            Text(guide).font(.callout).foregroundStyle(.secondary)
            ScrollView([.horizontal, .vertical]) {
                Text(configurationPreview)
                    .font(.caption.monospaced()).foregroundStyle(.primary).padding(12)
            }.frame(height: 150).background(WorkspaceStyle.insetSurface, in: RoundedRectangle(cornerRadius: 8))
            Text("预览已隐藏凭据。复制的配置包含完整授权信息，请仅导入可信客户端。").font(.caption).foregroundStyle(.secondary)
        }.workspaceCard()
    }

    private var controls: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("活跃会话").font(.headline)
            TimelineView(.periodic(from: .now, by: 5)) { context in
                let sessions = activeSessions(at: context.date)
                if sessions.isEmpty {
                    Text("最近一分钟没有身份操作").foregroundStyle(.secondary).frame(minHeight: 38)
                }
                ForEach(sessions) { event in
                    if let instance = store.runningInstances.first(where: { $0.id == event.instanceID }) {
                        HStack(spacing: 10) {
                            Image(systemName: "desktopcomputer").font(.title3).foregroundStyle(Brand.orange)
                            VStack(alignment: .leading, spacing: 3) {
                                Text(event.clientName).fontWeight(.semibold)
                                Text("\(instance.name) · 第 \(event.step) 步 · \(event.action)").font(.caption).foregroundStyle(.secondary)
                            }.lineLimit(1)
                            Spacer()
                            Button("轨迹") {
                                navigation.open(.activity)
                                navigation.activityIdentity = instance
                            }
                        }.padding(10).background(Color.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 8))
                    }
                }
            }
            Button("查看全部活动") { navigation.open(.activity) }
        }.workspaceCard()
    }

    private func activeSessions(at date: Date) -> [BrowserActivitySession] {
        var clients = Set<UUID>()
        return store.recentBrowserSessions(at: date).filter { clients.insert($0.clientID).inserted }
    }

    private func copy(_ value: String, key: String) {
        NSPasteboard.general.clearContents()
        copied = NSPasteboard.general.setString(value, forType: .string) ? key : ""
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) {
            if copied == key { copied = "" }
        }
    }
}
