import AppKit
import SwiftUI

@MainActor
struct WorkspaceCommands: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    @ObservedObject var mcp: YTrayMCPController
    let create: () -> Void
    @Environment(\.dismiss) private var dismiss
    @FocusState private var focused: Bool
    @State private var query = ""
    @State private var cursor = 0

    private struct Command {
        let title: String
        let hint: String
        let icon: String
        var badge: String? = nil
        let action: () -> Void
    }

    private var results: [Command] {
        var links = [
            Command(title: "新建身份", hint: "⌘ N", icon: "plus", action: create),
            Command(title: "以直连启动", hint: "新身份", icon: "globe") { store.launchConfigured(usePresetProxy: false) },
            Command(title: "以预设代理启动", hint: "新身份", icon: "shield") { store.launchConfigured(usePresetProxy: true) },
            Command(title: "打开诊断日志", hint: "查看", icon: "doc.text.magnifyingglass", action: store.openDiagnosticLog)
        ]
        if store.isMCPAvailable || mcp.phase == .running {
            links.append(Command(title: "复制运行中的 MCP 配置", hint: "复制", icon: "doc.on.doc") {
                let entries = mcp.runningServices(computer: store.systemControl)
                guard !entries.isEmpty else { return }
                do {
                    let text = try MCPClientConfig.render(entries, client: .json, preview: false)
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(text, forType: .string)
                } catch { NSAlert(error: error).runModal() }
            })
        }
        for proxy in store.settings.recentProxyPresets {
            links.append(Command(title: "切换预设代理 · " + proxy.menuTitle, hint: "网络", icon: "shield") {
                store.selectProxyPreset(proxy)
            })
        }
        if !store.runningInstances.isEmpty {
            links.append(Command(title: "停止全部运行中的身份", hint: "需要确认", icon: "stop.circle") {
                let items = store.runningInstances
                let alert = NSAlert()
                alert.messageText = "停止 \(items.count) 个运行中的身份？"
                alert.informativeText = "窗口将关闭，未保存的页面内容可能丢失。"
                alert.addButton(withTitle: "取消")
                alert.addButton(withTitle: "全部停止")
                if alert.runModal() == .alertSecondButtonReturn { items.forEach { store.stop($0) } }
            })
        }
        for section in ManagerSection.allCases {
            links.append(Command(title: section.rawValue, hint: section == .settings ? "⌘ ," : "前往",
                                 icon: section.icon) { navigation.open(section) })
        }
        let matches = store.instances.filter { $0.matches(query) }.map { instance in
            Command(title: instance.name, hint: instance.status == .running ? "聚焦窗口" : "恢复身份",
                    icon: "person", badge: instance.workspaceBadge) {
                guard let current = store.instances.first(where: { $0.id == instance.id }) else { return }
                if current.status == .running { store.focus(current) }
                else { store.restoreHistory(current) }
            }
        }
        if query.isEmpty { return links + matches }
        return matches + links.filter { $0.title.localizedCaseInsensitiveContains(query) }
    }

    private func run(_ item: Command) {
        dismiss()
        DispatchQueue.main.async { item.action() }
    }

    var body: some View {
        let items = results
        VStack(spacing: 0) {
            HStack {
                Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                TextField("搜索身份、页面或命令…", text: $query).textFieldStyle(.plain).focused($focused)
                    .onSubmit { if items.indices.contains(cursor) { run(items[cursor]) } }
                    .onChange(of: query) { cursor = 0 }
                    .onKeyPress(.upArrow) { cursor = max(0, cursor - 1); return .handled }
                    .onKeyPress(.downArrow) { cursor = max(0, min(items.count - 1, cursor + 1)); return .handled }
                Button("取消") { dismiss() }.keyboardShortcut(.cancelAction)
            }.padding(14)
            Divider()
            ScrollViewReader { scroll in
                ScrollView {
                    LazyVStack(spacing: 3) {
                        if items.isEmpty { Text("没有匹配的身份或命令").foregroundStyle(.secondary).padding() }
                        ForEach(items.indices, id: \.self) { index in
                            let item = items[index]
                            Button { run(item) } label: {
                                HStack {
                                    if let badge = item.badge { IdentityBadge(value: badge, size: 22) }
                                    else { Image(systemName: item.icon).frame(width: 22) }
                                    Text(item.title)
                                    Spacer()
                                    Text(item.hint).foregroundStyle(.secondary).font(.caption).frame(maxWidth: 235, alignment: .trailing)
                                }.lineLimit(1).padding(9).contentShape(Rectangle())
                                    .background(cursor == index ? Brand.orange.opacity(0.14) : .clear,
                                                in: RoundedRectangle(cornerRadius: 7))
                            }.buttonStyle(.plain).id(index)
                        }
                    }.padding(8)
                }.onChange(of: cursor) { scroll.scrollTo(cursor) }
            }
        }.frame(width: 540, height: 392).onAppear { focused = true }
    }
}

extension ProxyPreset {
    var menuTitle: String { remark.isEmpty ? server : "\(remark) · \(server)" }
}

@MainActor
struct RuntimeSelection: View {
    let choices: [BrowserRuntime]
    @Binding var selection: UUID?
    var includeDefault = false

    var body: some View {
        Menu {
            if includeDefault { Button("跟随默认浏览器") { selection = nil } }
            ForEach(choices) { runtime in
                Button { selection = runtime.id } label: {
                    RuntimeArtwork(runtime: runtime, size: 18)
                    Text("\(runtime.displayTitle) \(runtime.versionLabel) · \(runtime.source.title)")
                }
            }
        } label: {
            HStack {
                if let runtime = choices.first(where: { $0.id == selection }) {
                    RuntimeArtwork(runtime: runtime, size: 19)
                    Text(runtime.displayTitle).lineLimit(1)
                } else {
                    Text(selection == nil && includeDefault ? "跟随默认浏览器" : "请选择浏览器").foregroundStyle(.secondary)
                }
                Spacer()
                Image(systemName: "chevron.down").font(.caption)
            }.padding(.horizontal, 9).frame(height: 32)
                .background(Color.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 7))
                .contentShape(Rectangle())
        }.menuStyle(.borderlessButton).menuIndicator(.hidden)
    }
}

@MainActor
struct NewIdentityPanel: View {
    enum Action { case advanced(LaunchWizardInput), browsers, started, cancel }
    private enum Network: Hashable { case ask, direct, preset, saved(UUID) }
    @ObservedObject var store: InstanceStore
    let initial: IdentityTemplate?
    let finish: (Action) -> Void
    @State private var name = ""
    @State private var templateID: UUID?
    @State private var runtimeID: UUID?
    @State private var network = Network.direct
    @State private var production = false
    @State private var testing = false
    @State private var home = ""
    @FocusState private var focusName: Bool

    private var template: IdentityTemplate? { store.templates.first { $0.id == templateID } }
    private var badge: String? { store.nextAvailableDockBadge() }
    private var issue: String? {
        if badge == nil { return "身份角标已用完" }
        if templateID != nil && template == nil { return "模板已移除，请重新选择。" }
        if let reason = template?.missingReference(runtimes: store.runtimes, proxies: store.settings.recentProxyPresets) {
            return reason
        }
        if network == .ask { return "请选择本次使用的网络" }
        if case .saved(let id) = network, !store.settings.recentProxyPresets.contains(where: { $0.id == id }) {
            return "代理已移除，请重新选择。"
        }
        if name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return "请填写身份名称" }
        if home.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return "请填写起始地址" }
        return nil
    }

    private func apply(_ chosen: IdentityTemplate?) {
        runtimeID = chosen?.runtimeID ?? store.defaultRuntime?.id
        if chosen?.network == .saved, let proxyID = chosen?.proxyID {
            network = .saved(proxyID)
        } else if chosen?.network == .direct {
            network = .direct
        } else {
            switch store.settings.newIdentityNetwork {
            case .proxy: network = .preset
            case .ask: network = .ask
            default: network = .direct
            }
        }
        home = chosen.flatMap { $0.homeURL.isEmpty ? nil : $0.homeURL } ?? store.settings.homeURL
    }

    private func launch() {
        if store.runtimes.isEmpty { finish(.browsers); return }
        guard issue == nil, !store.isLaunching, let runtimeID, store.runtimes.contains(where: { $0.id == runtimeID }),
              var settings = store.quickLaunchConfiguration(usePresetProxy: network == .preset) else { return }
        if case .saved(let id) = network {
            guard let proxy = settings.recentProxyPresets.first(where: { $0.id == id }) else { return }
            settings.applyProxy(proxy)
        }
        settings.homeURL = home.trimmingCharacters(in: .whitespacesAndNewlines)
        settings.defaultRuntimeID = runtimeID
        settings.dockBadge = ""
        template?.apply(to: &settings)
        finish(.started)
        store.launch(mode: .quick, customSettings: settings, launchUsesProxy: network != .direct, identityName: name,
                     tags: [production ? "生产" : nil, testing ? "测试" : nil].compactMap { $0 })
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack(spacing: 12) {
                IdentityBadge(value: badge ?? "–", size: 42)
                TextField("身份名称", text: $name).fontWeight(.semibold).focused($focusName)
            }
            HStack(alignment: .top, spacing: 12) {
                VStack(alignment: .leading) {
                    Text("浏览器").font(.callout.weight(.medium))
                    RuntimeSelection(choices: store.runtimes, selection: $runtimeID)
                        .disabled(template?.runtimeID != nil)
                }.frame(width: 198)
                VStack(alignment: .leading) {
                    Text("环境模板").font(.callout.weight(.medium))
                    ManagerPicker(title: "环境模板", selectedTitle: template?.name ?? "默认设置", selection: $templateID) {
                        Text("默认设置").tag(nil as UUID?)
                        ForEach(store.templates) { Text($0.name).tag(Optional($0.id)) }
                    }
                }
            }
            VStack(alignment: .leading) {
                HStack(spacing: 18) {
                    Text("标签")
                    Toggle("生产", isOn: $production)
                    Toggle("测试", isOn: $testing)
                }.toggleStyle(.checkbox).padding(.bottom, 8)
                Text("网络").font(.callout.weight(.medium))
                Picker("网络", selection: Binding(get: {
                    switch network {
                    case .ask: return -1
                    case .direct: return 0
                    case .preset: return 1
                    case .saved: return 2
                    }
                }, set: { value in
                    if value == 0 { network = .direct }
                    else if value == 1 { network = .preset }
                    else if let first = store.settings.recentProxyPresets.first { network = .saved(first.id) }
                })) {
                    if network == .ask { Text("请选择").tag(-1).disabled(true) }
                    Text("直连").tag(0)
                    Text("预设代理").tag(1)
                    if !store.settings.recentProxyPresets.isEmpty { Text("已保存代理").tag(2) }
                }.labelsHidden().pickerStyle(.segmented).controlSize(.large)
                    .disabled(template != nil && template?.network != .choose)
                    .help(store.settings.presetProxyServer)
                if case .saved = network {
                    Picker("选择已保存代理", selection: $network) {
                        ForEach(store.settings.recentProxyPresets) { Text($0.menuTitle).tag(Network.saved($0.id)) }
                    }.labelsHidden().disabled(template?.network == .saved)
                }
            }
            VStack(alignment: .leading) {
                Text("起始地址").font(.callout.weight(.medium))
                TextField("chrome://newtab", text: $home)
            }
            Text(issue ?? store.errorMessage ?? "自动分配颜色和角标，使用独立用户目录")
                .font(.callout).foregroundStyle(issue == nil ? Color.secondary : .red)
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("高级向导…") {
                    var input = LaunchWizardInput(name: name, templateID: templateID, runtimeID: runtimeID,
                                                  home: home, production: production, testing: testing)
                    switch network {
                    case .saved(let id): input.proxyID = id; input.useProxy = true
                    case .preset: input.useProxy = true
                    case .direct: input.useProxy = false
                    case .ask: break
                    }
                    finish(.advanced(input))
                }.accessibilityIdentifier("workspace.newIdentity.advanced")
                Spacer()
                Button("取消") { finish(.cancel) }.keyboardShortcut(.cancelAction)
                Button(store.runtimes.isEmpty ? "添加浏览器" : "启动身份", action: launch)
                    .buttonStyle(ManagerButtonStyle(emphasis: .primary)).keyboardShortcut(.defaultAction)
                    .disabled(!store.runtimes.isEmpty && (issue != nil || store.isLaunching || runtimeID == nil))
            }
        }.textFieldStyle(ManagerTextFieldStyle()).padding(18).frame(width: 424)
            .onAppear {
                name = "新身份 \(badge ?? "")"
                templateID = initial?.id
                apply(initial)
                focusName = true
            }
            .onChange(of: templateID) { apply(template) }
    }
}
