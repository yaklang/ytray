import AppKit
import SwiftUI

@MainActor
struct NetworkPage: View {
    @ObservedObject var store: InstanceStore
    @State private var selected: ProxyPreset?
    @State private var draft = LaunchSettings()
    @State private var original = LaunchSettings()
    @State private var authentication = false
    @State private var port = ""
    @State private var query = ""
    @State private var validation = ""
    @State private var checking = false
    private var reports: [UUID: ProxyCheckReport] { store.proxyReports }
    @State private var test: ProxyCheckReport?
    @State private var exitText = ""
    @State private var exitRequest: UUID?
    @State private var discardChanges = false
    @State private var pendingSelection: ProxyPreset?
    @State private var removing = false

    private var proxies: [ProxyPreset] { store.settings.recentProxyPresets }
    @State private var addingDefault = false
    private var current: ProxyPreset? { store.settings.newIdentityProxy }
    private func isDefault(_ proxy: ProxyPreset?) -> Bool {
        guard let proxy else { return store.settings.newIdentityNetwork == .direct }
        return current?.id == proxy.id
    }
    private func compactTitle(_ proxy: ProxyPreset?) -> String {
        title(proxy) + (isDefault(proxy) ? " · 默认" : "")
    }
    private var isNew: Bool { selected != nil && !proxies.contains { $0.id == selected?.id } }
    private var dirty: Bool {
        selected != nil && (isNew || draft != original || port != String(original.presetProxyPort) ||
            authentication != (!original.presetProxyUsername.isEmpty || !original.presetProxyPassword.isEmpty))
    }

    var body: some View {
        WorkspacePage(layout: .network) { _, split in
            HStack {
                LibraryHeading(title: "网络与代理", note: "设置新身份使用的网络。环境模板指定的网络优先，运行中的身份不受影响。")
                Button(checking ? "检测中…" : "全部检测") { Task { await check(proxies) } }
                    .disabled(checking || proxies.isEmpty)
                Button("＋ 添加代理") { select(ProxyPreset(server: "", remark: "")) }
                    .buttonStyle(ManagerButtonStyle(emphasis: .primary))
            }
            policy(compact: !split).fixedSize(horizontal: false, vertical: true)
            if split {
                HStack(alignment: .top, spacing: 14) {
                    library.frame(width: 264)
                    editor.workspaceScroll(true).workspaceCard().id(selected?.id)
                }
            } else {
                Menu(compactTitle(selected)) {
                    Button(compactTitle(nil)) { select(nil) }
                    ForEach(proxies) { proxy in Button(compactTitle(proxy)) { select(proxy) } }
                }
                editor.workspaceCard()
            }
        }
        .onAppear { if !dirty { select(current, force: true) } }
        .onChange(of: draft) { clearResult() }
        .onChange(of: port) { clearResult() }
        .onChange(of: authentication) { clearResult() }
        .sheet(isPresented: $addingDefault) {
            AddProxySheet(store: store) { applyDefault(.proxy, proxy: $0) }
        }
        .sheet(isPresented: $discardChanges) {
            ManagerConfirmation(title: "放弃未保存的更改？", icon: "arrow.triangle.swap",
                                message: "切换网络后，当前编辑的代理参数将丢失。", action: "放弃更改") {
                select(pendingSelection, force: true)
            }
        }
        .sheet(isPresented: $removing) {
            ManagerConfirmation(title: "移除这个代理？", icon: "trash", message: "引用此代理的模板需要重新选择网络。已启动的身份不受影响。", action: "移除代理") {
                if let selected { store.removeProxyPreset(selected.id) }
                select(current, force: true)
            }
        }
    }

    private func applyDefault(_ mode: IdentityNetwork, proxy: ProxyPreset? = nil) {
        store.setNewIdentityNetwork(mode, proxyID: proxy?.id)
        if !dirty && mode != .ask { select(proxy, force: true) }
    }

    private var defaultNetwork: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("新身份默认网络").foregroundStyle(.secondary)
            ManagerSegments(title: "默认网络", selection: Binding(get: { store.settings.newIdentityNetwork }, set: { mode in
                if mode == .proxy {
                    if let proxy = current ?? proxies.first(where: { $0.id == selected?.id }) ?? proxies.first {
                        applyDefault(.proxy, proxy: proxy)
                    } else { addingDefault = true }
                } else { applyDefault(mode) }
            }), options: [.direct, .proxy, .ask]) { mode in
                switch mode {
                case .direct: return "直连"
                case .proxy: return "使用代理"
                case .ask: return "每次询问"
                }
            }
            if let current {
                ManagerPicker(title: "新身份使用的代理", selectedTitle: current.menuTitle,
                              selection: Binding(get: { current.id }, set: { id in
                    if let proxy = proxies.first(where: { $0.id == id }) { applyDefault(.proxy, proxy: proxy) }
                })) {
                    ForEach(proxies) { Text($0.menuTitle).tag($0.id) }
                }
            } else {
                Text(store.settings.newIdentityNetwork == .ask ? "新建时选择直连或具体代理。" : "新建时可改用代理。")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    private var networkStatus: some View {
        HStack(spacing: 16) {
            Toggle("WebRTC 泄漏防护", isOn: $store.settings.restrictWebRTC)
                .toggleStyle(.switch).tint(Brand.orange).onChange(of: store.settings.restrictWebRTC) { store.saveSettings() }
            Divider()
            VStack(alignment: .leading) {
                Text("代理健康度").foregroundStyle(.secondary)
                let ok = proxies.filter { reports[$0.id]?.isSuccess == true }.count
                let pending = proxies.filter { reports[$0.id] == nil }.count
                Text("\(ok) / \(proxies.count) 可用 · \(pending) 未检测").fontWeight(.semibold)
            }
        }
    }

    @ViewBuilder private func policy(compact: Bool) -> some View {
        if compact {
            VStack(alignment: .leading, spacing: 12) {
                defaultNetwork
                Divider()
                networkStatus
            }.workspaceCard()
        } else {
            HStack(spacing: 18) {
                defaultNetwork.frame(maxWidth: .infinity, alignment: .leading)
                Divider()
                networkStatus
            }.workspaceCard()
        }
    }

    private var library: some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField("搜索名称、主机或备注", text: $query).textFieldStyle(ManagerTextFieldStyle())
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 8) {
                    networkRow(nil)
                    Divider()
                    Text("代理 · \(proxies.count)").font(.caption).foregroundStyle(.secondary)
                    ForEach(proxies.filter { query.isEmpty || $0.menuTitle.localizedCaseInsensitiveContains(query) }) { proxy in
                        networkRow(proxy)
                    }
                }
            }.scrollBounceBehavior(.basedOnSize)
        }.workspaceCard()
    }

    private func networkRow(_ proxy: ProxyPreset?) -> some View {
        Button { select(proxy) } label: {
            HStack {
                Image(systemName: proxy == nil ? "globe" : "shield").foregroundStyle(Brand.orange)
                VStack(alignment: .leading, spacing: 4) {
                    Text(title(proxy)).fontWeight(.semibold)
                    if let proxy {
                        if !proxy.remark.isEmpty { Text(proxy.server).font(.caption.monospaced()).foregroundStyle(.secondary) }
                    } else { Text("不使用代理").font(.caption).foregroundStyle(.secondary) }
                }.lineLimit(1)
                Spacer()
                if isDefault(proxy) {
                    Text("默认").font(.caption.weight(.medium)).foregroundStyle(Brand.orange)
                        .padding(.horizontal, 6).padding(.vertical, 3)
                        .background(Brand.orange.opacity(0.1), in: RoundedRectangle(cornerRadius: 4)).fixedSize()
                }
                if let proxy, let result = reports[proxy.id] {
                    Image(systemName: result.isSuccess ? "checkmark.circle.fill" : "exclamationmark.circle")
                        .foregroundStyle(result.isSuccess ? Color.green : .red)
                }
            }.padding(9).background(Brand.orange.opacity(selected?.id == proxy?.id ? 0.13 : 0),
                                     in: RoundedRectangle(cornerRadius: 8)).contentShape(Rectangle())
        }.buttonStyle(.plain)
    }

    private func title(_ proxy: ProxyPreset?) -> String {
        guard let proxy else { return "直连" }
        return proxy.server.isEmpty ? "添加代理" : proxy.remark.isEmpty ? proxy.server : proxy.remark
    }

    private var editor: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Label(title(selected), systemImage: selected == nil ? "globe" : "shield").font(.title3.bold()).lineLimit(1)
                Spacer()
                Button(selected == nil ? "以直连启动" : "用此代理启动") {
                    if let selected { store.launchWithProxy(selected.id) }
                    else { store.launchConfigured(usePresetProxy: false) }
                }.disabled(dirty || store.isLaunching)
                if selected != nil && !isNew {
                    Button("移除", role: .destructive) { removing = true }.disabled(dirty)
                }
            }
            Divider()
            if selected != nil {
                connection
                diagnostics
                Divider()
            }
            HStack {
                VStack(alignment: .leading, spacing: 5) {
                    Text("出口 IP").font(.headline)
                    Text(selected == nil ? "点击后直连 IP.SB，查询 IP、地区和运营商。" : "点击后通过当前输入的代理访问 IP.SB，查询 IP、地区和运营商。")
                        .font(.caption).foregroundStyle(.secondary)
                    if !exitText.isEmpty { Text(exitText).textSelection(.enabled) }
                }
                Spacer()
                Button(exitRequest == nil ? "检测出口" : "查询中…", action: checkExit).disabled(exitRequest != nil)
            }
            Divider()
            usage
            if selected != nil || !isDefault(selected) {
                Divider()
                HStack {
                    if dirty { Text("有未保存的更改").foregroundStyle(Brand.orange) }
                    Spacer()
                    if !isDefault(selected) {
                        Button(dirty ? "保存并设为默认" : "设为默认") {
                            if dirty { save(makeDefault: true) }
                            else { applyDefault(selected == nil ? .direct : .proxy, proxy: selected) }
                        }
                    }
                    if selected != nil {
                        Button("放弃更改") { select(isNew ? current : selected, force: true) }.disabled(!dirty)
                        Button("保存") { save() }.buttonStyle(ManagerButtonStyle(emphasis: .primary)).disabled(!dirty)
                    }
                }
            }
        }.textFieldStyle(ManagerTextFieldStyle())
    }

    private var connection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("连接").font(.headline)
                Spacer()
                Button("粘贴代理地址并拆分", action: paste)
            }
            HStack {
                Picker("协议", selection: $draft.presetProxyScheme) {
                    ForEach(ProxyScheme.allCases) { Text($0.rawValue.uppercased()).tag($0) }
                }.labelsHidden().frame(width: 94)
                TextField("主机", text: $draft.presetProxyHost)
                TextField("端口", text: $port).frame(width: 78)
            }
            TextField("名称或备注", text: $draft.presetProxyRemark)
            Toggle("认证", isOn: $authentication).toggleStyle(.switch).tint(Brand.orange)
            if authentication {
                HStack {
                    TextField("用户名", text: $draft.presetProxyUsername)
                    SecureField("密码", text: $draft.presetProxyPassword)
                }
            }
        }
    }

    private var usage: some View {
        let users = store.instances.filter { instance in
            let settings = instance.settingsSnapshot
            guard let selected else { return settings?.proxyServer.isEmpty ?? true }
            return settings?.proxyServer == selected.server && settings?.proxyUsername == selected.username
        }.map(\.name)
        let templates = store.templates.filter {
            selected == nil ? $0.network == .direct : $0.network == .saved && $0.proxyID == selected?.id
        }.map(\.name)
        return VStack(alignment: .leading, spacing: 7) {
            Text("使用情况").font(.headline)
            Text("身份    " + (users.isEmpty || isNew ? "暂无" : users.joined(separator: " · ")))
            Text("模板    " + (templates.isEmpty ? "暂无" : templates.joined(separator: " · ")))
        }.foregroundStyle(.secondary)
    }

    private var diagnostics: some View {
        let report = test ?? (dirty ? nil : selected.flatMap { reports[$0.id] })
        return VStack(alignment: .leading, spacing: 8) {
            Text("连通性诊断").font(.headline)
            HStack {
                TextField("附加检测目标（全局）", text: $draft.presetProxyCheckTarget)
                Button("检测连接") {
                    if let preset = value() { Task { await check([preset], editing: true) } }
                }.disabled(checking)
            }
            if !validation.isEmpty { Text(validation).foregroundStyle(.red) }
            if let report {
                let partial = report.isSuccess && report.successCount < report.details.count
                Text(partial ? "部分可达 · \(report.successCount)/\(report.details.count) 个目标可访问" : report.message).font(.caption)
                if let detail = report.details.first(where: { $0.isSuccess }) ?? report.details.first,
                   let tunnel = detail.tunnel {
                    HStack(alignment: .top) {
                        stage(draft.presetProxyScheme == .https ? "TCP + TLS" : "TCP 连接",
                              tunnel.connectionMS.map { "\($0) ms" } ?? "未连接")
                        stage("代理握手", tunnel.connectStatus.map { "\($0) · \(tunnel.connectMS ?? 0) ms" } ?? "未建立")
                        stage("认证", tunnel.connectStatus == 407 ? (tunnel.sentCredentials ? "认证失败" : "需要认证") :
                                !tunnel.isSuccess ? "未确认" : tunnel.sentCredentials ? "已提交 Basic" : "无需认证")
                        stage("目标响应", detail.targetStatus.map { "\($0) · \(detail.targetMS ?? 0) ms" } ?? "无响应")
                    }
                    Text("分段结果 · " + detail.target + (detail.isSuccess ? "" : " · " + detail.message)).font(.caption).foregroundStyle(.secondary)
                }
                ForEach(report.details) { detail in
                    HStack {
                        Image(systemName: detail.isSuccess ? "checkmark.circle.fill" : "exclamationmark.circle")
                            .foregroundStyle(detail.isSuccess ? Color.green : .orange)
                        Text(detail.target).lineLimit(1).help(detail.message)
                        ProgressView(value: min(1, Double(detail.elapsedMilliseconds) / 1500)).frame(maxWidth: 110)
                        if let status = detail.targetStatus { Text("HTTP \(status)").font(.caption) }
                        Text("\(detail.elapsedMilliseconds) ms").monospacedDigit()
                    }
                }
            }
        }
    }

    private func stage(_ title: String, _ status: String) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(title).fontWeight(.semibold)
            Text(status).foregroundStyle(.secondary)
        }.font(.caption).frame(maxWidth: .infinity, alignment: .leading)
            .padding(9).background(Color.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 8))
    }

    private func checkExit() {
        let preset = selected == nil ? nil : value()
        guard selected == nil || preset != nil else { return }
        let token = UUID()
        exitRequest = token
        exitText = ""
        Task {
            let text: String
            do {
                text = try await ProxyConnectivityChecker.exitInfo(server: preset?.server ?? "", username: preset?.username ?? "",
                                                                    password: preset?.password ?? "")
            } catch { text = "出口查询失败 · \(error.localizedDescription)" }
            guard exitRequest == token else { return }
            exitRequest = nil
            exitText = text
        }
    }

    private func select(_ proxy: ProxyPreset?, force: Bool = false) {
        if dirty && !force {
            pendingSelection = proxy
            discardChanges = true
            return
        }
        selected = proxy
        var value = LaunchSettings()
        value.presetProxyCheckTarget = store.settings.presetProxyCheckTarget
        value.presetProxyHost = ""
        var issue = ""
        if let proxy {
            do {
                let endpoint = try HTTPProxyAddress.split(proxy.server)
                value.presetProxyScheme = endpoint.scheme
                value.presetProxyHost = endpoint.host
                value.presetProxyPort = endpoint.port
            } catch { issue = error.localizedDescription }
            value.presetProxyRemark = proxy.remark
            value.presetProxyUsername = proxy.username
            value.presetProxyPassword = proxy.password
        }
        draft = value
        original = value
        authentication = !value.presetProxyUsername.isEmpty || !value.presetProxyPassword.isEmpty
        port = String(value.presetProxyPort)
        clearResult()
        validation = issue
    }

    private func clearResult() {
        test = nil
        validation = ""
        exitRequest = nil
        exitText = ""
    }

    private func paste() {
        guard let text = NSPasteboard.general.string(forType: .string),
              let url = URLComponents(string: text.trimmingCharacters(in: .whitespacesAndNewlines)),
              let scheme = ProxyScheme(rawValue: url.scheme?.lowercased() ?? ""), let host = url.host,
              url.query == nil, url.fragment == nil, url.path.isEmpty || url.path == "/" else {
            validation = "请复制有效的 HTTP 或 HTTPS 代理地址。"
            return
        }
        draft.presetProxyScheme = scheme
        draft.presetProxyHost = host
        port = String(url.port ?? (scheme == .https ? 443 : 80))
        authentication = url.user != nil || url.password != nil
        draft.presetProxyUsername = url.user ?? ""
        draft.presetProxyPassword = url.password ?? ""
    }

    private func value() -> ProxyPreset? {
        guard let selected, let number = Int(port) else { validation = "请输入有效主机和 1–65535 之间的端口。"; return nil }
        let server: String
        do { server = try HTTPProxyAddress.build(scheme: draft.presetProxyScheme, host: draft.presetProxyHost, port: number) }
        catch { validation = error.localizedDescription; return nil }
        return ProxyPreset(id: selected.id, server: server, remark: draft.presetProxyRemark,
                           username: authentication ? draft.presetProxyUsername : "",
                           password: authentication ? draft.presetProxyPassword : "")
    }

    private func save(makeDefault: Bool = false) {
        guard let preset = value() else { return }
        let target = draft.presetProxyCheckTarget.trimmingCharacters(in: .whitespacesAndNewlines)
        if !target.isEmpty {
            do { _ = try ProxyConnectivityChecker.normalizeTarget(target) }
            catch { validation = error.localizedDescription; return }
        }
        guard !store.hasDuplicateProxy(preset) else { validation = "地址和用户名已存在，请选择已有代理。"; return }
        store.saveProxyPreset(preset, target: target)
        if makeDefault { store.setNewIdentityNetwork(.proxy, proxyID: preset.id) }
        if let test { store.cacheProxyReport(test, for: preset, target: target) }
        select(preset, force: true)
    }

    private func check(_ items: [ProxyPreset], editing: Bool = false) async {
        guard !checking else { return }
        checking = true
        defer { checking = false }
        let target = editing ? draft.presetProxyCheckTarget : store.settings.presetProxyCheckTarget
        let snapshot = draft
        let originalPort = port
        let auth = authentication
        for proxy in items {
            let report: ProxyCheckReport
            do {
                let endpoint = try HTTPProxyAddress.split(proxy.server)
                report = await ProxyConnectivityChecker.checkDefaultTargets(
                    endpoint: endpoint, username: proxy.username, password: proxy.password, customTarget: target
                )
            } catch {
                report = ProxyCheckReport(details: [ProxyCheckDetail(target: proxy.menuTitle, isSuccess: false,
                    message: error.localizedDescription, elapsedMilliseconds: 0)])
            }
            guard !Task.isCancelled else { return }
            store.recordProxyCheck(report.isSuccess)
            if editing {
                guard proxy.id == selected?.id, draft == snapshot, auth == authentication, port == originalPort else { return }
                if dirty { test = report; return }
            }
            store.cacheProxyReport(report, for: proxy, target: target)
        }
    }
}
