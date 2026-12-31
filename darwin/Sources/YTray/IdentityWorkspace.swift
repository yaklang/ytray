import AppKit
import SwiftUI

extension BrowserInstance {
    var workspaceBadge: String { dockBadge.flatMap { $0.isEmpty ? nil : $0 } ?? "–" }
    var workspaceState: String { status.title }
    var usesProxy: Bool { settingsSnapshot?.proxyServer.isEmpty == false }
    var pageAddress: String { lastPageURL.flatMap { $0.isEmpty ? nil : $0 } ?? startURL }
    var pageSummary: String { lastPageTitle.flatMap { $0.isEmpty ? nil : $0 } ?? pageAddress }
    var networkTitle: String {
        guard let proxy = settingsSnapshot?.proxyServer else { return "未记录" }
        return proxy.isEmpty ? "直连" : "HTTP 代理"
    }

    func matches(_ text: String) -> Bool {
        let query = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return query.isEmpty || ([name, workspaceBadge, pageSummary, pageAddress, runtimeName, networkTitle] + (tags ?? []))
            .contains(where: { $0.localizedCaseInsensitiveContains(query) })
    }
}

struct IdentityBadge: View {
    let value: String
    var size: CGFloat = 36
    var status: InstanceStatus?

    var body: some View {
        let color = BrowserIdentityColor.color(for: String(value.prefix(2)))
        Text(value).font(.system(size: size * 0.43, weight: .bold, design: .rounded))
            .lineLimit(1).minimumScaleFactor(0.65)
            .foregroundStyle(Color(nsColor: color.foreground))
            .frame(width: size, height: size)
            .background(Color(nsColor: color.nsColor), in: RoundedRectangle(cornerRadius: size * 0.27))
            .overlay(alignment: .bottomTrailing) {
                if let status {
                    Circle().fill(status == .failed ? Color.red : status == .running ? .green : .gray)
                        .frame(width: 9, height: 9)
                        .overlay(Circle().stroke(Color(nsColor: .windowBackgroundColor), lineWidth: 2))
                }
            }
    }
}

@MainActor
struct IdentityWorkspace: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    let create: () -> Void
    @State private var clearHistory = false

    private func matches(_ item: BrowserInstance) -> Bool {
        guard item.matches(navigation.query) else { return false }
        guard let label = navigation.selection.identityTag else { return true }
        return item.tags?.contains(label) == true
    }

    private var running: [BrowserInstance] {
        navigation.selection == .sleeping ? [] : store.runningInstances.filter(matches)
    }
    private var history: [BrowserInstance] {
        navigation.selection == .running ? [] : store.historyInstances.filter(matches)
    }

    var body: some View {
        let current = running
        let archived = history
        let items = current + archived
        let selected = items.first { $0.id == navigation.selectedID } ?? items.first
        GeometryReader { geometry in
            let compact = geometry.size.width < 779
            HStack(spacing: 0) {
                if !compact || !navigation.showDetail || selected == nil {
                    VStack(spacing: 0) {
                        HStack {
                            Menu {
                                Button("全部标签") { navigation.open(.instances) }
                                Button("生产") { navigation.open(.production) }
                                Button("测试") { navigation.open(.testing) }
                            } label: { Image(systemName: "slider.horizontal.3") }
                            .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("筛选标签")
                            Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                            TextField("筛选身份…", text: $navigation.query).textFieldStyle(.plain)
                            if !navigation.query.isEmpty {
                                Button { navigation.query = "" } label: { Image(systemName: "xmark.circle.fill") }
                                    .buttonStyle(.plain).help("清空筛选")
                            }
                        }.padding(9).background(Color.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 7))
                            .padding(14)
                        if items.isEmpty {
                            ContentUnavailableView {
                                Label(navigation.query.isEmpty ? "暂无身份" : "没有匹配的身份", systemImage: "person.2")
                            } actions: {
                                if navigation.query.isEmpty { Button("新建身份", action: create) }
                                else { Button("清空筛选") { navigation.query = "" } }
                            }
                        } else {
                            ScrollViewReader { scroll in
                                ScrollView {
                                    LazyVStack(spacing: 3) {
                                        rows(current, group: .running, selectedID: selected?.id)
                                        rows(archived, group: .archived, selectedID: selected?.id)
                                    }.padding(.horizontal, 12).padding(.bottom, 16)
                                }
                                .onChange(of: selected?.id, initial: true) {
                                    if let selected { scroll.scrollTo(selected.id) }
                                }
                            }
                        }
                    }
                    .frame(width: compact ? nil : geometry.size.width < 1019 ? 300 : 340)
                    .frame(maxWidth: compact ? .infinity : nil)
                    .frame(maxHeight: .infinity, alignment: .top)
                    .background(Color(nsColor: .controlBackgroundColor))
                }
                if !compact { Divider() }
                if let selected, !compact || navigation.showDetail {
                    IdentityDetail(store: store, navigation: navigation, instance: selected, compact: compact) {
                        navigation.showDetail = false
                    }.id(selected.id)
                } else if !compact {
                    ContentUnavailableView("选择一个身份", systemImage: "rectangle.split.2x1")
                }
            }
        }
        .sheet(isPresented: $clearHistory) {
            ManagerConfirmation(title: "移除全部休眠身份？", icon: "trash", message: "保留本地用户目录，运行中的浏览器不受影响。", action: "全部移除") {
                store.removeAllHistory()
            }
        }
    }

    private enum IdentityGroup: String { case running = "运行中", archived = "休眠" }

    @ViewBuilder private func rows(_ items: [BrowserInstance], group: IdentityGroup, selectedID: UUID?) -> some View {
        if !items.isEmpty {
            HStack {
                Text("\(group.rawValue)  ·  \(items.count)").fontWeight(.semibold)
                Spacer()
                if group == .archived && navigation.query.isEmpty && navigation.selection.identityTag == nil {
                    Menu {
                        Button("移除全部休眠身份…", role: .destructive) { clearHistory = true }
                    } label: { Text("清理…") }
                    .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("休眠身份管理")
                }
            }.font(.caption).foregroundStyle(.secondary).padding(.horizontal, 6).padding(.vertical, 6)
            ForEach(items) { item in
                let activity = store.recentBrowserSessions().first { $0.instanceID == item.id }
                IdentityRow(instance: item, selected: selectedID == item.id, lastAction: activity?.timestamp) {
                    navigation.selectedID = item.id
                    navigation.showDetail = true
                }.id(item.id)
            }
        }
    }
}

private struct IdentityRow: View {
    let instance: BrowserInstance
    let selected: Bool
    let lastAction: Date?
    let select: () -> Void
    @State private var hovered = false

    var body: some View {
        Button(action: select) {
            HStack(spacing: 11) {
                IdentityBadge(value: instance.workspaceBadge, status: instance.status)
                VStack(alignment: .leading, spacing: 5) {
                    HStack(spacing: 6) {
                        Text(instance.name).fontWeight(.semibold)
                        if instance.status == .running, let lastAction {
                            TimelineView(.periodic(from: .now, by: 5)) { time in
                                if time.date.timeIntervalSince(lastAction) < 60 {
                                    Image(systemName: "cpu").font(.caption).foregroundStyle(Brand.orange).help("最近有 MCP 操作")
                                }
                            }
                        }
                    }
                    Text(instance.pageSummary).font(.callout).foregroundStyle(.secondary)
                }.frame(maxWidth: .infinity, alignment: .leading)
                VStack(alignment: .trailing, spacing: 4) {
                    if instance.status == .running {
                        Text(instance.startedAt, style: .timer).monospacedDigit()
                            .multilineTextAlignment(.trailing).frame(width: 62)
                    } else {
                        Text(instance.startedAt, style: .relative)
                    }
                    Text(instance.status == .failed ? "启动失败" : instance.networkTitle)
                        .padding(.horizontal, 6).padding(.vertical, 2)
                        .background(instance.usesProxy ? Color.orange.opacity(0.16) : Color.primary.opacity(0.06),
                                    in: RoundedRectangle(cornerRadius: 4))
                }.font(.caption).foregroundStyle(.secondary).fixedSize()
            }.lineLimit(1).padding(10).contentShape(Rectangle())
                .background(selected ? Brand.orange.opacity(0.11) : Color.primary.opacity(hovered ? 0.045 : 0),
                            in: RoundedRectangle(cornerRadius: 9))
                .overlay(RoundedRectangle(cornerRadius: 9).stroke(selected ? Brand.orange : Color.clear))
        }.buttonStyle(.plain).onHover { hovered = $0 }
            .accessibilityValue(instance.workspaceState).accessibilityAddTraits(selected ? .isSelected : [])
    }
}

/// Size the two overview cards from the scroll viewport. The screenshot's
/// pixel size and the ideal width of the profile path must not decide wrapping.
struct IdentityOverviewLayout: Layout {
    private let spacing: CGFloat = 12

    func frames(width: CGFloat, measure: (Int, CGFloat) -> CGFloat) -> [CGRect] {
        // Windows reserves 1.15* for the preview and 1* including the gutter
        // for details. Keep enough room for the field label, address and copy button.
        let previewWidth = (width * 1.15 / 2.15).rounded(.down)
        let infoWidth = width - previewWidth - spacing
        if infoWidth >= 264 {
            let height = max(measure(0, previewWidth), measure(1, infoWidth))
            return [
                CGRect(x: 0, y: 0, width: previewWidth, height: height),
                CGRect(x: previewWidth + spacing, y: 0, width: infoWidth, height: height),
            ]
        }
        let height = measure(0, width)
        return [
            CGRect(x: 0, y: 0, width: width, height: height),
            CGRect(x: 0, y: height + spacing, width: width, height: measure(1, width)),
        ]
    }

    private func frames(width: CGFloat, subviews: Subviews) -> [CGRect] {
        frames(width: width) { index, columnWidth in
            subviews[index].sizeThatFits(ProposedViewSize(width: columnWidth, height: nil)).height
        }
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let width = proposal.width.flatMap { $0.isFinite ? $0 : nil } ?? 600
        let cards = frames(width: width, subviews: subviews)
        return CGSize(width: width, height: cards[1].maxY)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let cards = frames(width: bounds.width, subviews: subviews)
        for (card, frame) in zip(subviews, cards) {
            card.place(at: CGPoint(x: bounds.minX + frame.minX, y: bounds.minY + frame.minY),
                       anchor: .topLeading, proposal: ProposedViewSize(frame.size))
        }
    }
}

@MainActor
private struct IdentityDetail: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    let instance: BrowserInstance
    let compact: Bool
    let back: () -> Void
    @Environment(\.controlActiveState) private var activeState
    @State private var rename = false
    @State private var draft = ""
    @State private var copiedAddress = false
    @State private var exitText = ""
    @State private var checkingExit = false
    @State private var remove = false
    @State private var tab = Tab.overview
    @State private var pages: [BrowserDevTools.Target] = []
    @State private var pageCount: Int?
    @State private var flagDraft = ""
    @State private var pageMessage = "正在读取标签页…"

    private enum Tab: String, CaseIterable { case overview = "概览", pages = "标签页", plugins = "插件", flags = "启动参数" }
    private var running: Bool { instance.status == .running }
    private var runtime: BrowserRuntime? { store.runtime(for: instance) }
    private var browser: String { runtime?.displayTitle ?? instance.runtimeName }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if compact {
                Button(action: back) { Label("身份", systemImage: "chevron.left") }.buttonStyle(.plain)
            }
            HStack(spacing: 10) {
                IdentityBadge(value: instance.workspaceBadge, size: 48)
                ViewThatFits(in: .horizontal) {
                    VStack(alignment: .leading, spacing: 4) {
                        HStack(spacing: 8) {
                            Text(instance.name).font(.title2.bold()).lineLimit(1).help(instance.name)
                            badges
                        }
                        Text("独立用户目录 · Cookie、缓存、插件完全隔离")
                            .font(.callout).foregroundStyle(.secondary).fixedSize()
                    }
                    VStack(alignment: .leading, spacing: 4) {
                        Text(instance.name).font(.title2.bold()).lineLimit(1).help(instance.name)
                        badges
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
                if running {
                    Button { store.focus(instance) } label: {
                        ViewThatFits(in: .horizontal) {
                            Label("聚焦窗口", systemImage: "arrow.up.forward.square").fixedSize()
                            Image(systemName: "arrow.up.forward.square")
                        }
                    }.help("聚焦窗口")
                    Button { Task { await store.capture(instance) } } label: { Image(systemName: "camera") }
                        .buttonStyle(ManagerButtonStyle(iconOnly: true)).help("截图并在访达中显示")
                }
                Menu {
                    Button("在访达中显示") { store.revealProfile(instance) }
                    if !running {
                        Button("重命名…") { draft = instance.name; rename = true }
                        Button("移除身份…", role: .destructive) { remove = true }
                    }
                } label: { Image(systemName: "ellipsis").frame(width: 30, height: 30) }
                .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("更多操作")
                .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 6))
                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.primary.opacity(0.1)))
                if running {
                    Button { store.stop(instance) } label: { Label("停止", systemImage: "stop").foregroundStyle(.red) }
                } else {
                    Button("启动身份") { store.restoreHistory(instance) }
                        .buttonStyle(ManagerButtonStyle(emphasis: .primary)).disabled(store.isLaunching)
                }
            }
            if running, let event = store.recentBrowserSessions().first(where: { $0.instanceID == instance.id }) {
                TimelineView(.periodic(from: .now, by: 2)) { time in
                    if time.date.timeIntervalSince(event.timestamp) < 60 {
                        HStack(spacing: 12) {
                            Image(systemName: "cpu").foregroundStyle(Brand.orange)
                            VStack(alignment: .leading, spacing: 3) {
                                Text("\(event.clientName) 最近通过 MCP 操作了此身份").fontWeight(.semibold)
                                Text("最近动作  \(event.action) · \(event.timestamp, style: .relative)前 · 已执行 \(event.step) 步")
                                    .font(.callout).foregroundStyle(.secondary)
                            }.lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                            Button("查看轨迹", action: showActivity)
                        }.padding(.horizontal, 14).padding(.vertical, 9)
                            .background(Brand.orange.opacity(0.11), in: RoundedRectangle(cornerRadius: 10))
                            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.orange.opacity(0.35)))
                    }
                }
            }
            HStack(spacing: 20) {
                ForEach(Tab.allCases, id: \.self) { item in
                    Button { tab = item } label: {
                        Text(tabTitle(item)).fontWeight(tab == item ? .semibold : .regular)
                            .foregroundStyle(tab == item ? Color.primary : Color.secondary)
                            .padding(.vertical, 9)
                            .overlay(alignment: .bottom) { if tab == item { Brand.orange.frame(height: 2) } }
                    }.buttonStyle(.plain)
                }
            }.frame(maxWidth: .infinity, alignment: .leading).overlay(alignment: .bottom) { Divider() }
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    switch tab {
                    case .overview: overview
                    case .pages: pageList
                    case .plugins: pluginList
                    case .flags:
                        VStack(alignment: .leading, spacing: 6) {
                            Text("起始地址").fontWeight(.semibold)
                            Text(instance.startURL).textSelection(.enabled)
                        }.workspaceCard()
                        Text("附加启动参数").fontWeight(.semibold)
                        let flags = instance.settingsSnapshot?.additionalFlags ?? ""
                        Text(flags.isEmpty ? "没有附加启动参数" : flags).font(.body.monospaced()).textSelection(.enabled)
                        if instance.mode != .isolated {
                            VStack(alignment: .leading, spacing: 10) {
                                Text("下次启动的附加参数").fontWeight(.semibold)
                                TextEditor(text: $flagDraft).font(.body.monospaced()).frame(height: 95)
                                HStack {
                                    Text("每行一项，以 -- 开头。调试端口、代理和插件由 YTray 管理。")
                                        .foregroundStyle(LaunchSettings.validFlags(flagDraft) ? Color.secondary : .red)
                                    Spacer()
                                    Button("恢复当前值") { flagDraft = flags; store.setNextFlags(flags, for: instance) }
                                    Button("保存") { store.setNextFlags(flagDraft, for: instance) }
                                        .disabled(!LaunchSettings.validFlags(flagDraft) || flagDraft == (instance.nextFlags ?? flags))
                                }
                            }.workspaceCard()
                        }
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
        }.padding(18).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .onChange(of: instance.id, initial: true) {
            flagDraft = instance.nextFlags ?? instance.settingsSnapshot?.additionalFlags ?? ""
        }
        .task(id: running && activeState == .key && tab == .pages ? instance.id : nil) {
            guard running, activeState == .key, tab == .pages else { return }
            await readPages()
        }
        .alert("修改身份名称", isPresented: $rename) {
            TextField("名称", text: $draft)
            Button("取消", role: .cancel) {}
            Button("保存") { store.renameHistory(instance, name: draft) }
                .disabled(draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        }
        .sheet(isPresented: $remove) {
            ManagerConfirmation(title: "移除“\(instance.name)”？", icon: "trash", message: "将移除身份记录并保留本地用户目录。", action: "移除记录") {
                store.removeHistory(instance)
            }
        }
    }

    private var badges: some View {
        HStack(spacing: 7) {
            Text("● \(instance.workspaceState)").foregroundStyle(running ? Color.green : .secondary)
                .padding(.horizontal, 6).padding(.vertical, 3)
                .background((running ? Color.green : .gray).opacity(0.12), in: RoundedRectangle(cornerRadius: 4))
            let proxy = instance.settingsSnapshot?.proxyServer.isEmpty == false
            HStack(spacing: 4) {
                if proxy { Image(systemName: "shield") }
                Text(instance.networkTitle)
            }.foregroundStyle(proxy ? Color.orange : .secondary)
                .padding(.horizontal, 6).padding(.vertical, 3)
                .background((proxy ? Color.orange : .gray).opacity(0.12), in: RoundedRectangle(cornerRadius: 4))
        }.font(.caption.weight(.semibold)).fixedSize()
    }

    private func tabTitle(_ item: Tab) -> String {
        if item == .pages, running, let pageCount { return "标签页 \(pageCount)" }
        if item == .plugins { return "插件 \(instance.pluginIDs?.count ?? instance.settingsSnapshot?.defaultPluginIDs.count ?? 0)" }
        return item.rawValue
    }

    private func showActivity() {
        navigation.open(.activity)
        navigation.activityIdentity = instance
    }

    @ViewBuilder private var overview: some View {
        IdentityOverviewLayout {
            preview
            information
        }
        networkPath
    }

    private var version: String { instance.runtimeVersion ?? runtime?.versionLabel ?? "版本未知" }
    private var nextUsesProxy: Bool {
        switch instance.nextNetwork {
        case .direct: return false
        case .proxy: return true
        case nil: return instance.settingsSnapshot?.proxyServer.isEmpty == false
        }
    }

    private var networkPath: some View {
        let proxy = instance.settingsSnapshot?.proxyServer ?? ""
        let next = store.settings.recentProxyPresets.first { $0.id == instance.pendingProxyID }
        let report = instance.settingsSnapshot.flatMap { store.proxyReport(for: $0) }
        let latency = running ? report?.details.first(where: { $0.isSuccess }) : nil
        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("网络路径").fontWeight(.semibold)
                if instance.nextNetwork != nil {
                    Text("下次启动 · " + (nextUsesProxy ? next?.server ?? "代理已移除" : "直连"))
                        .font(.caption).lineLimit(1).foregroundStyle(.secondary)
                }
                Spacer()
                Picker("下次启动网络", selection: Binding(get: { nextUsesProxy }, set: { store.setNextNetwork(proxy: $0, for: instance) })) {
                    Text("直连").tag(false)
                    Text("HTTP 代理").tag(true)
                }.labelsHidden().pickerStyle(.segmented).frame(width: 140).disabled(instance.mode == .isolated)
                    .help("下次启动生效 · \(next?.server ?? store.settings.presetProxyServer)")
            }
            HStack(spacing: 8) {
                node(browser, version) {
                    if let runtime { RuntimeArtwork(runtime: runtime, size: 22) }
                    else { Image(systemName: "globe") }
                }
                VStack(spacing: 2) {
                    if let latency {
                        Text("\(latency.elapsedMilliseconds) ms").font(.caption2).help("上次代理检测 · " + latency.target)
                    } else if proxy.isEmpty { Text(instance.networkTitle).font(.caption2) }
                    Image(systemName: "arrow.right").foregroundStyle(running ? Color.green : .secondary)
                }
                if !proxy.isEmpty {
                    node(instance.networkTitle, HTTPProxyAddress.displayAddress(proxy)) {
                        Image(systemName: "shield").foregroundStyle(.orange)
                    }
                    Image(systemName: "arrow.right").foregroundStyle(running ? Color.green : .secondary)
                }
                if let settings = instance.settingsSnapshot, instance.mode != .isolated {
                    Button {
                        checkingExit = true
                        Task {
                            defer { checkingExit = false }
                            do {
                                exitText = try await ProxyConnectivityChecker.exitInfo(server: settings.proxyServer,
                                    username: settings.proxyUsername, password: settings.proxyPassword)
                            } catch { exitText = "出口查询失败 · \(error.localizedDescription)" }
                        }
                    } label: {
                        node("出口 IP", checkingExit ? "查询中…" : "检测出口 ›") { Image(systemName: "globe").foregroundStyle(.green) }
                    }.buttonStyle(.plain).disabled(checkingExit).help("按此身份的启动配置访问 IP.SB 查询出口")
                } else {
                    node("出口 IP", "默认网络") { Image(systemName: "globe").foregroundStyle(.secondary) }
                }
            }
            if !exitText.isEmpty { Text(exitText).font(.caption).textSelection(.enabled) }
        }.workspaceCard()
    }

    private func node<Icon: View>(_ title: String, _ detail: String, @ViewBuilder icon: () -> Icon) -> some View {
        HStack {
            icon()
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.callout.bold())
                Text(detail).font(.caption.monospaced()).foregroundStyle(.secondary)
            }.lineLimit(1)
        }.padding(.horizontal, 10).frame(maxWidth: .infinity, minHeight: 46, alignment: .leading)
            .background(Color.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 8)).help(title + " · " + detail)
    }

    private var preview: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack {
                Text(running ? "实时预览" : "最后画面").fontWeight(.semibold)
                Spacer()
                if let updated = instance.thumbnailUpdatedAt {
                    TimelineView(.periodic(from: .now, by: 2)) { time in
                        HStack(spacing: 4) {
                            if running && time.date.timeIntervalSince(updated) < 10 {
                                Circle().fill(.green).frame(width: 6, height: 6)
                            }
                            Text("\(updated, style: .relative)前更新").font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
            }
            Group {
                if let path = instance.thumbnailPath ?? instance.lastScreenshotPath {
                    CachedThumbnail(path: path, updated: instance.thumbnailUpdatedAt)
                        .opacity(running ? 1 : 0.55)
                } else {
                    RoundedRectangle(cornerRadius: 8).fill(Color.primary.opacity(0.045))
                        .aspectRatio(16.0 / 9, contentMode: .fit)
                        .overlay {
                            if running {
                                VStack(spacing: 10) {
                                    if let runtime { RuntimeArtwork(runtime: runtime, size: 44) }
                                    Text("等待页面预览").foregroundStyle(.secondary)
                                }
                            }
                        }
                }
            }
            .frame(maxHeight: 480)
            .clipShape(RoundedRectangle(cornerRadius: 8))
            .frame(maxWidth: .infinity)
            .overlay {
                if !running {
                    Button { store.restoreHistory(instance) } label: { Label("启动身份", systemImage: "play") }
                        .disabled(store.isLaunching)
                }
            }
            Text(instance.pageSummary).lineLimit(1).fontWeight(.semibold)
            Text(instance.pageAddress).font(.caption.monospaced()).foregroundStyle(.secondary).lineLimit(1).textSelection(.enabled)
        }.frame(maxHeight: .infinity, alignment: .top).workspaceCard()
    }

    private func field<Value: View>(_ name: String, @ViewBuilder value: () -> Value) -> some View {
        HStack(spacing: 8) {
            Text(name).font(.callout).foregroundStyle(.secondary).frame(width: 66, alignment: .leading)
            value()
        }.lineLimit(1).frame(maxWidth: .infinity, minHeight: 37, alignment: .leading)
    }

    private var information: some View {
        VStack(alignment: .leading, spacing: 12) {
            VStack(spacing: 0) {
                field("调试端口") {
                    if running {
                        let address = "127.0.0.1:\(instance.debugPort)"
                        Text(address).font(.callout.monospaced()).textSelection(.enabled)
                        Spacer()
                        Button {
                            NSPasteboard.general.clearContents()
                            copiedAddress = NSPasteboard.general.setString(address, forType: .string)
                        } label: { Image(systemName: copiedAddress ? "checkmark" : "doc.on.doc") }
                            .buttonStyle(.plain).help("复制调试地址")
                    } else { Text("未连接") }
                }
                Divider()
                field("进程") {
                    if running {
                        Text("PID \(String(instance.processID)) · \(instance.startedAt, style: .timer)").font(.callout.monospaced())
                    } else { Text(instance.workspaceState) }
                }
                Divider()
                field("浏览器") {
                    if let runtime { RuntimeArtwork(runtime: runtime, size: 16) }
                    Text(browser + " " + String(version.prefix(while: { $0 != "." }))).help(version)
                }
                Divider()
                field("用户目录") {
                    Text(instance.profilePath).font(.caption.monospaced()).truncationMode(.middle).help(instance.profilePath).textSelection(.enabled)
                    Spacer()
                    Button { store.revealProfile(instance) } label: { Image(systemName: "folder") }
                        .buttonStyle(.plain).help("打开用户目录")
                }
                Divider()
                field("标签") {
                    let tags = instance.tags ?? []
                    Menu {
                        ForEach(["生产", "测试"], id: \.self) { label in
                            Toggle(label, isOn: Binding(get: { tags.contains(label) }, set: { _ in store.toggleTag(label, for: instance) }))
                        }
                    } label: {
                        Text(tags.isEmpty ? "＋ 添加标签" : tags.joined(separator: " · ")).font(.caption)
                            .padding(.horizontal, 7).padding(.vertical, 3).background(Color.primary.opacity(0.06), in: RoundedRectangle(cornerRadius: 4))
                    }.menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("编辑标签")
                }
            }.padding(.vertical, -9).workspaceCard()
            recentActivity
        }
    }

    private var recentActivity: some View {
        let recent = store.activities.filter { $0.instanceID == instance.id }.prefix(2)
        return VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text("最近活动").fontWeight(.semibold)
                Spacer()
                Button("全部", action: showActivity).buttonStyle(.plain).font(.caption).foregroundStyle(.secondary)
            }
            if recent.isEmpty { Text("暂无身份活动").foregroundStyle(.secondary) }
            ForEach(recent) { event in
                HStack {
                    Text(event.timestamp, style: .time).monospacedDigit().foregroundStyle(.secondary).frame(width: 62, alignment: .leading)
                    Text(event.action).lineLimit(1)
                }.font(.callout)
            }
        }.frame(minHeight: 62, maxHeight: .infinity, alignment: .top).workspaceCard()
    }

    private func readPages() async {
        do {
            let latest = try await BrowserDevTools.targets(debugPort: instance.debugPort)
            guard !Task.isCancelled else { return }
            pages = latest.filter { $0.type == "page" }
            pageCount = pages.count
            pageMessage = "暂无打开的标签页"
        } catch {
            guard !Task.isCancelled else { return }
            pages = []
            pageCount = nil
            pageMessage = error.localizedDescription
        }
    }

    @ViewBuilder private var pageList: some View {
        if running {
            Button("刷新标签页") { Task { await readPages() } }
            if pages.isEmpty { Text(pageMessage).foregroundStyle(.secondary) }
            ForEach(Array(pages.enumerated()), id: \.offset) { _, page in
                HStack {
                    VStack(alignment: .leading, spacing: 5) {
                        Text(page.title ?? "未命名页面").fontWeight(.medium)
                        Text(page.url ?? "").foregroundStyle(.secondary).textSelection(.enabled)
                    }.lineLimit(1)
                    Spacer()
                    if let id = page.id {
                        Button("切换") { Task { await store.activate(instance, targetID: id) } }
                        Button("截图") { Task { await store.capture(instance, targetID: id) } }
                    }
                }.workspaceCard()
            }
        } else {
            Text(instance.pageSummary).fontWeight(.semibold)
            Text(instance.pageAddress).textSelection(.enabled)
        }
    }

    @ViewBuilder private var pluginList: some View {
        let ids = instance.pluginIDs ?? instance.settingsSnapshot?.defaultPluginIDs ?? []
        Text(instance.mode == .isolated ? "隔离启动不加载插件" : store.plugins.isEmpty ? "插件库为空" : "仅影响此身份，下次启动时生效。")
            .foregroundStyle(.secondary)
        ForEach(store.plugins) { plugin in
            let next = (instance.nextPluginIDs ?? ids).contains(plugin.id) && plugin.enabled
            let loaded = ids.contains(plugin.id)
            HStack {
                PluginArtwork(plugin: plugin)
                VStack(alignment: .leading) {
                    Text(plugin.name)
                    Text(plugin.version).font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                Text(!plugin.enabled ? "插件库已停用" : loaded != next ? (next ? "下次加载" : "下次停用") :
                     loaded ? (running ? "已加载" : "上次加载") : "未加载").foregroundStyle(.secondary)
                Toggle("下次加载", isOn: Binding(get: { next }, set: { store.setNextPlugin(plugin, enabled: $0, for: instance) }))
                    .toggleStyle(.switch).tint(Brand.orange).labelsHidden().disabled(!plugin.enabled || instance.mode == .isolated)
            }.workspaceCard()
        }
    }
}
