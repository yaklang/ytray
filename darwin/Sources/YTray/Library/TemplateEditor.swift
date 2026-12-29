import SwiftUI

extension IdentityTemplate {
    var summaryText: String {
        if randomize == true {
            return "\(regionPool?.count ?? 0) 个地区 · \(windowPool?.count ?? 0) 组尺寸"
        }
        let value = fixedValues
        return [value.language.isEmpty ? "默认语言" : value.language,
                value.timeZone.isEmpty ? "系统时区" : value.timeZone,
                value.viewport.isEmpty ? "视口随窗口" : value.viewport].joined(separator: " · ")
    }
}

@MainActor
struct TemplateEditor: View {
    private enum Page: String, CaseIterable {
        case basic = "基础绑定", region = "地区与语言", display = "显示", privacy = "隐私与权限", verify = "生效校验"
    }
    private enum Field: String {
        case region = "地区", language = "语言", zone = "时区", window = "窗口", viewport = "视口"
        case ratio = "像素比", scheme = "网页配色", motion = "网页动画", cookies = "第三方 Cookie"
        case webRTC = "WebRTC", location = "网站定位", camera = "摄像头", microphone = "麦克风", notifications = "通知"
        var page: Page {
            switch self {
            case .region, .language, .zone: return .region
            case .window, .viewport, .ratio, .scheme, .motion: return .display
            default: return .privacy
            }
        }
    }

    @ObservedObject var store: InstanceStore
    @Environment(\.dismiss) private var dismiss
    @State private var draft: IdentityTemplate
    @State private var values: BrowserEnvironment
    @State private var page = Page.basic
    @State private var advanced = false
    @State private var hover: Field?
    @FocusState private var focused: Field?

    init(store: InstanceStore, draft: IdentityTemplate) {
        self.store = store
        _draft = State(initialValue: draft)
        _values = State(initialValue: draft.fixedValues)
    }

    private var random: Bool { draft.randomize == true }
    private var updated: IdentityTemplate {
        var result = draft
        result.name = draft.name.trimmingCharacters(in: .whitespacesAndNewlines)
        result.homeURL = draft.homeURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if result.network != .saved { result.proxyID = nil }
        var settings = values
        settings.window = BrowserEnvironment.normalizedSize(values.window)
        settings.viewport = BrowserEnvironment.normalizedSize(values.viewport)
        result.environment = settings
        return result
    }
    private var issue: String? {
        updated.missingReference(runtimes: store.runtimes, proxies: store.settings.recentProxyPresets)
    }

    private func usePools() {
        draft.regionPool = IdentityTemplate.zoneOptions
        draft.windowPool = IdentityTemplate.sizeOptions
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Label("环境模板", systemImage: "square.3.layers.3d").font(.title2.bold())
                Spacer()
                Button("随机填充") {
                    values.sample(regions: IdentityTemplate.zoneOptions, windows: IdentityTemplate.sizeOptions)
                }.buttonStyle(ManagerButtonStyle()).disabled(random)
            }
            HStack(spacing: 12) {
                TextField("模板名称", text: $draft.name)
                Picker("生成方式", selection: Binding(get: { random }, set: { enabled in
                    if enabled && draft.regionPool == nil && draft.windowPool == nil {
                        usePools()
                    }
                    draft.randomize = enabled
                })) {
                    Text("固定配置").tag(false)
                    Text("每次随机").tag(true)
                }.pickerStyle(.segmented).labelsHidden().frame(width: 200)
            }
            Picker("编辑", selection: $page) {
                ForEach(Page.allCases, id: \.self) { Text($0.rawValue).tag($0) }
            }.labelsHidden().pickerStyle(.segmented)
            ScrollViewReader { proxy in
                ScrollView {
                    VStack(alignment: .leading, spacing: 14) {
                        switch page {
                        case .basic: basic
                        case .region: region
                        case .display: display
                        case .privacy: privacy
                        case .verify: EnvironmentVerification(store: store, template: updated)
                        }
                    }.frame(maxWidth: .infinity, alignment: .leading).padding(3)
                }
                .onChange(of: page) { _, next in
                    if focused?.page != next { focused = nil }
                }
                .onChange(of: focused) { _, field in
                    if let field { proxy.scrollTo(field, anchor: .center) }
                }
            }
            Divider()
            HStack {
                if let issue { Text(issue).foregroundStyle(.red).lineLimit(2).help(issue) }
                else { Text("修改只影响之后新建的身份。").foregroundStyle(.secondary) }
                Spacer()
                Button("取消") { dismiss() }.keyboardShortcut(.cancelAction).buttonStyle(ManagerButtonStyle())
                Button("保存模板") {
                    store.saveTemplate(updated)
                    dismiss()
                }.keyboardShortcut(.defaultAction).buttonStyle(ManagerButtonStyle(emphasis: .primary))
                    .disabled(updated.name.isEmpty || issue != nil)
            }
        }.textFieldStyle(ManagerTextFieldStyle()).padding(20).frame(width: 752, height: 570)
    }

    private var basic: some View {
        Group {
            HStack(alignment: .top, spacing: 14) {
                VStack(alignment: .leading, spacing: 6) {
                    Text("绑定浏览器运行时").font(.callout.weight(.medium))
                    RuntimeSelection(choices: store.runtimes, selection: $draft.runtimeID, includeDefault: true)
                }
                VStack(alignment: .leading, spacing: 6) {
                    Text("绑定网络路径").font(.callout.weight(.medium))
                    ManagerPicker(title: "网络", selectedTitle: draft.network.rawValue, selection: $draft.network) {
                        ForEach(IdentityTemplate.Network.allCases, id: \.self) { Text($0.rawValue).tag($0) }
                    }
                    if draft.network == .saved {
                        Picker("代理", selection: $draft.proxyID) {
                            Text("选择已保存的代理").tag(nil as UUID?)
                            ForEach(store.settings.recentProxyPresets) { Text($0.menuTitle).tag(Optional($0.id)) }
                        }.labelsHidden()
                    }
                }
            }
            Divider()
            HStack {
                Text("配置概览").font(.headline)
                Text(random ? "创建时抽取，恢复时沿用原值。" : "点击设置项可直接编辑。").foregroundStyle(.secondary)
                Spacer()
                Button { page = .verify } label: {
                    Label("生效校验", systemImage: "checkmark.circle")
                }.buttonStyle(.plain).foregroundStyle(Brand.orange)
            }
            HStack(alignment: .top, spacing: 10) {
                VStack(spacing: 10) {
                    card(.region, "globe", [.region, .language, .zone])
                    Button { jump(.notifications) } label: {
                        HStack {
                            Image(systemName: "bell").foregroundStyle(Brand.orange)
                            Text("通知")
                            Spacer()
                            Text(label(.notifications)).foregroundStyle(.secondary)
                            Image(systemName: "chevron.right").font(.caption)
                        }.font(.callout).padding(12).contentShape(Rectangle())
                    }.buttonStyle(.plain).background(Color.primary.opacity(0.04), in: RoundedRectangle(cornerRadius: 10))
                }.frame(maxWidth: .infinity)
                card(.display, "macwindow", [.window, .viewport, .ratio, .scheme, .motion])
                card(.privacy, "shield", [.cookies, .webRTC, .location, .camera, .microphone])
            }
            DisclosureGroup("起始地址与附加参数", isExpanded: $advanced) {
                VStack(alignment: .leading) {
                    TextField("起始地址（留空跟随默认设置）", text: $draft.homeURL)
                    Text("附加参数 · 每行一个，留空跟随默认设置").font(.callout).foregroundStyle(.secondary)
                    TextEditor(text: $draft.additionalFlags).font(.callout.monospaced()).frame(height: 72)
                }.padding(.top, 6)
            }
        }
    }

    private func jump(_ field: Field) {
        page = field.page
        let target: Field
        if random && field.page == .region { target = .region }
        else if random && (field == .window || field == .viewport) { target = .window }
        else { target = field }
        DispatchQueue.main.async { focused = target }
    }

    private func card(_ section: Page, _ icon: String, _ fields: [Field]) -> some View {
        VStack(spacing: 1) {
            Button { if let field = fields.first { jump(field) } } label: {
                HStack {
                    Image(systemName: icon).foregroundStyle(Brand.orange).frame(width: 25, height: 25)
                        .background(Brand.orange.opacity(0.13), in: RoundedRectangle(cornerRadius: 7))
                    Text(section.rawValue).fontWeight(.semibold)
                    Spacer()
                    Image(systemName: "chevron.right").font(.caption).foregroundStyle(.secondary)
                }.padding(5).contentShape(Rectangle())
            }.buttonStyle(.plain)
            ForEach(fields, id: \.self) { field in
                Button { jump(field) } label: {
                    HStack(spacing: 6) {
                        Text(field.rawValue).foregroundStyle(.secondary).fixedSize()
                        Spacer(minLength: 0)
                        Text(label(field)).fontWeight(.medium).lineLimit(1)
                    }.font(.callout).padding(.horizontal, 7).frame(height: 28)
                        .background(hover == field ? Brand.orange.opacity(0.13) : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                        .contentShape(Rectangle())
                }.buttonStyle(.plain).help("\(field.rawValue) · \(label(field))")
                    .onHover { inside in
                        if inside { hover = field } else if hover == field { hover = nil }
                    }
            }
        }.padding(7).frame(maxWidth: .infinity)
            .background(Color.primary.opacity(0.03), in: RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color.primary.opacity(0.11)))
    }

    private func label(_ field: Field) -> String {
        func count(_ n: Int?, _ unit: String) -> String { (n ?? 0) == 0 ? "待选择" : "\(n ?? 0) \(unit)" }
        func permission(_ value: BrowserEnvironment.Permission?) -> String {
            value.map { $0 == .block ? "阻止" : "访问时询问" } ?? "浏览器默认"
        }
        switch field {
        case .region:
            if random { return count(draft.regionPool?.count, "个地区") }
            return values.region?.title ?? (values.language.isEmpty && values.timeZone.isEmpty ? "默认" : "自定义")
        case .language:
            return random ? "随地区" : (values.language.isEmpty ? "浏览器默认" : values.language)
        case .zone:
            return random ? "随地区" : (values.timeZone.isEmpty ? "系统时区" : values.timeZone)
        case .window:
            return random ? count(draft.windowPool?.count, "组候选") : (values.window.isEmpty ? "浏览器默认" : values.window)
        case .viewport:
            return random ? "与窗口配对" : (values.viewport.isEmpty ? "随窗口" : values.viewport)
        case .ratio: return values.pixelRatio.map { String(format: "%.3g×", $0) } ?? "浏览器默认"
        case .scheme: return values.scheme.map { $0 == .light ? "浅色" : "深色" } ?? "浏览器默认"
        case .motion: return values.motion.map { $0 == .normal ? "正常动画" : "减少动画" } ?? "浏览器默认"
        case .cookies: return values.blockThirdPartyCookies ? "阻止" : "浏览器默认"
        case .webRTC:
            switch values.webRTC {
            case .restricted: return "禁用非代理 UDP"
            case .publicOnly: return "仅默认公网接口"
            case .browser: return "浏览器默认"
            case nil: return "跟随默认设置"
            }
        case .location: return permission(values.location)
        case .camera: return permission(values.camera)
        case .microphone: return permission(values.microphone)
        case .notifications: return draft.blockNotifications.map { $0 ? "阻止" : "浏览器默认" } ?? "跟随默认设置"
        }
    }

    private func fieldBox<Content: View>(_ field: Field, @ViewBuilder _ content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(field.rawValue).font(.callout.weight(.medium))
            content()
        }.frame(maxWidth: .infinity, alignment: .leading).padding(6)
            .overlay(RoundedRectangle(cornerRadius: 9).stroke(focused == field ? Brand.orange : Color.clear))
            .id(field)
    }

    private func choice<T: Hashable>(_ field: Field, _ selection: Binding<T>, _ options: [(T, String)]) -> some View {
        fieldBox(field) {
            ManagerPicker(title: field.rawValue, selectedTitle: label(field), selection: selection) {
                ForEach(options.indices, id: \.self) { i in Text(options[i].1).tag(options[i].0) }
            }.focused($focused, equals: field)
        }
    }

    private func editable(_ field: Field, _ binding: Binding<String>, _ placeholder: String, _ options: [String]) -> some View {
        fieldBox(field) {
            HStack(spacing: 6) {
                TextField(placeholder, text: binding).focused($focused, equals: field)
                Menu("预设") {
                    Button("清除自定义值") { binding.wrappedValue = "" }
                    Divider()
                    ForEach(options, id: \.self) { option in Button(option) { binding.wrappedValue = option } }
                }.fixedSize()
            }
        }
    }

    private func pool(_ field: Field, _ items: [String], selection: Binding<[String]?>,
                      title: @escaping (String) -> String) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(field == .region ? "地区候选池" : "尺寸候选池").font(.headline)
                Text("已选 \(selection.wrappedValue?.count ?? 0) / \(items.count)").foregroundStyle(.secondary)
                Spacer()
                Button("全选") { selection.wrappedValue = items }
                Button("清空") { selection.wrappedValue = [] }
            }
            LazyVGrid(columns: [GridItem(.adaptive(minimum: field == .window ? 205 : 154))], spacing: 9) {
                ForEach(items, id: \.self) { item in
                    let active = selection.wrappedValue?.contains(item) == true
                    let tile = Button {
                        var selected = selection.wrappedValue ?? []
                        if active { selected.removeAll { $0 == item } } else { selected.append(item) }
                        selection.wrappedValue = selected
                    } label: {
                        Label(title(item), systemImage: active ? "checkmark.circle.fill" : "circle")
                            .font(.callout).frame(maxWidth: .infinity, alignment: .leading).padding(9)
                            .background(Brand.orange.opacity(active ? 0.15 : 0.04), in: RoundedRectangle(cornerRadius: 7))
                    }.buttonStyle(.plain)
                    if item == items.first { tile.focused($focused, equals: field) } else { tile }
                }
            }
        }.padding(10).overlay(RoundedRectangle(cornerRadius: 10).stroke(focused == field ? Brand.orange : Color.primary.opacity(0.12)))
            .id(field)
    }

    @ViewBuilder private var region: some View {
        if random {
            pool(.region, IdentityTemplate.zoneOptions, selection: $draft.regionPool) { zone in
                BrowserEnvironment.regions.first { $0.zone == zone }?.title ?? zone
            }
            Text("新身份从勾选的地区中抽取一项，同时设置浏览器语言和时区。").foregroundStyle(.secondary)
        } else {
            fieldBox(.region) {
                ManagerPicker(title: "地区", selectedTitle: label(.region), selection: Binding(
                    get: { values.region?.zone ?? "" },
                    set: { zone in
                        if let region = BrowserEnvironment.regions.first(where: { $0.zone == zone }) {
                            values.select(region)
                        } else {
                            values.language = ""
                            values.timeZone = ""
                        }
                    })) {
                    Text("恢复默认语言和时区").tag("")
                    ForEach(BrowserEnvironment.regions, id: \.zone) { region in
                        Text("\(region.title) · \(region.language) · \(region.zone)").tag(region.zone)
                    }
                }.focused($focused, equals: .region)
            }
            HStack {
                editable(.language, $values.language, "浏览器默认", IdentityTemplate.languageOptions)
                editable(.zone, $values.timeZone, "系统时区", ["UTC"] + IdentityTemplate.zoneOptions)
            }
            Text("可单独输入语言和 IANA 时区，例如 en-GB 和 Europe/London。留空跟随默认设置。").foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private var display: some View {
        if random {
            pool(.window, IdentityTemplate.sizeOptions, selection: $draft.windowPool) { window in
                let viewport = BrowserEnvironment.displays.first { $0.window == window }?.viewport ?? ""
                return "\(window)   ·   \(viewport)"
            }
            Text("每组依次为窗口和页面视口，创建身份时成对抽取。").foregroundStyle(.secondary)
        } else {
            HStack {
                editable(.window, $values.window, "浏览器默认", IdentityTemplate.sizeOptions)
                editable(.viewport, $values.viewport, "随窗口变化", BrowserEnvironment.displays.map(\.viewport))
            }
            Text("窗口包含浏览器工具栏。视口指网页的可用尺寸，按宽 × 高填写，例如 1360×780。").foregroundStyle(.secondary)
        }
        HStack {
            choice(.ratio, $values.pixelRatio, [(nil, "浏览器默认"), (1, "1×"), (1.25, "1.25×"), (1.5, "1.5×"), (2, "2×"), (3, "3×")])
            choice(.scheme, $values.scheme, [(nil, "浏览器默认"), (.light, "浅色"), (.dark, "深色")])
            choice(.motion, $values.motion, [(nil, "浏览器默认"), (.normal, "正常动画"), (.reduced, "减少动画")])
        }
    }

    private var privacy: some View {
        let permissions: [(BrowserEnvironment.Permission?, String)] = [(nil, "浏览器默认"), (.ask, "访问时询问"), (.block, "阻止")]
        return VStack(alignment: .leading, spacing: 14) {
            HStack {
                choice(.cookies, $values.blockThirdPartyCookies, [(false, "浏览器默认"), (true, "阻止")])
                choice(.webRTC, $values.webRTC, [(nil, "跟随默认设置"), (.browser, "浏览器默认"),
                                                (.publicOnly, "仅默认公网接口"), (.restricted, "禁用非代理 UDP")])
                choice(.notifications, $draft.blockNotifications, [(nil, "跟随默认设置"), (true, "阻止"), (false, "浏览器默认")])
            }
            Divider()
            HStack {
                choice(.location, $values.location, permissions)
                choice(.camera, $values.camera, permissions)
                choice(.microphone, $values.microphone, permissions)
            }
            Text("网站单独授权和 macOS 系统权限仍然有效。可在「生效校验」查看当前网站返回的权限状态。")
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }
}

@MainActor
private struct EnvironmentVerification: View {
    @ObservedObject var store: InstanceStore
    let template: IdentityTemplate
    @State private var selection: UUID?
    @State private var observation: ObservedEnvironment?
    @State private var failure: String?
    @State private var request: UUID?

    private var instance: BrowserInstance? { store.runningInstances.first { $0.id == selection } }
    private var expected: BrowserEnvironment {
        var value = template.fixedValues
        if template.randomize == true {
            let snapshot = instance?.settingsSnapshot?.environment
            let sampled = snapshot?.templateID == template.id && snapshot?.sampled == true ? snapshot : nil
            value.language = sampled?.language ?? ""
            value.timeZone = sampled?.timeZone ?? ""
            value.window = sampled?.window ?? ""
            value.viewport = sampled?.viewport ?? ""
        }
        return value
    }

    private func selectCurrent() {
        if instance == nil {
            let running = store.runningInstances
            selection = running.first { $0.settingsSnapshot?.environment?.templateID == template.id }?.id ?? running.first?.id
        }
    }

    private func read() {
        guard let current = instance, request == nil else { return }
        let token = UUID()
        request = token
        failure = nil
        observation = nil
        Task {
            defer { if request == token { request = nil } }
            do {
                let result = try await BrowserDevTools.readEnvironment(debugPort: current.debugPort)
                guard request == token, instance?.id == current.id, instance?.processID == current.processID else { return }
                observation = result
            } catch {
                if request == token { failure = error.localizedDescription }
            }
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Picker("运行中的身份", selection: $selection) {
                    if store.runningInstances.isEmpty { Text("暂无运行中的身份").tag(nil as UUID?) }
                    ForEach(store.runningInstances) { item in
                        Text("\(item.dockBadge ?? "–") · \(item.name) · \(item.settingsSnapshot?.environment?.templateName ?? "默认环境")")
                            .tag(Optional(item.id))
                    }
                }
                Button(request == nil ? "读取当前标签页" : "正在读取…", action: read)
                    .buttonStyle(ManagerButtonStyle(emphasis: .primary))
                    .disabled(instance == nil || request != nil)
            }
            if let instance, !store.environmentConnected(instance) {
                Label("页面环境连接已断开，请重启该身份。", systemImage: "exclamationmark.triangle").foregroundStyle(.orange)
            }
            if let failure { Text(failure).foregroundStyle(.red) }
            if let observation {
                Text("\(observation.host)   ·   \(instance?.networkTitle ?? "")").font(.callout).lineLimit(1)
                if template.randomize == true {
                    Text(expected.language.isEmpty && expected.window.isEmpty
                         ? "此身份没有该模板的抽样记录，抽样项仅展示实测值。"
                         : "地区和尺寸按该身份创建时的抽样值对比。").foregroundStyle(.secondary)
                }
                Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 7) {
                    GridRow {
                        Text("项目")
                        Text("期望值")
                        Text("实际值")
                        Text("结果")
                    }.fontWeight(.semibold)
                    Divider()
                    ForEach(observation.compare(to: expected)) { row in
                        GridRow {
                            Text(row.id)
                            Text(row.expected.isEmpty ? "—" : row.expected).frame(maxWidth: .infinity, alignment: .leading)
                            Text(row.actual.isEmpty ? "无法读取" : row.actual).frame(maxWidth: .infinity, alignment: .leading)
                            if let matches = row.matches {
                                Text(matches ? "一致" : "不一致").foregroundStyle(matches ? Color.green : Color.orange)
                            } else {
                                Text(row.expected.isEmpty ? "未指定" : "未知").foregroundStyle(.secondary)
                            }
                        }
                    }
                }.font(.callout).textSelection(.enabled)
            } else {
                Label(instance == nil ? "请先用模板新建身份，打开要校验的网页。" : "先在浏览器中选中网页，再点击「读取当前标签页」。",
                      systemImage: "rectangle.and.text.magnifyingglass")
                    .frame(maxWidth: .infinity).padding(.vertical, 48)
                    .background(Color.primary.opacity(0.04), in: RoundedRectangle(cornerRadius: 10))
            }
            Text("校验只读取当前网页可见的值。窗口调整、系统设置及网站单独授权都可能影响结果。")
                .font(.callout).foregroundStyle(.secondary)
        }
        .onAppear(perform: selectCurrent)
        .onChange(of: store.runningInstances.map(\.id)) { _, _ in selectCurrent() }
        .onChange(of: selection) { _, _ in clear() }
        .onChange(of: instance?.processID) { _, _ in clear() }
        .onDisappear(perform: clear)
    }

    private func clear() {
        request = nil
        failure = nil
        observation = nil
    }
}
