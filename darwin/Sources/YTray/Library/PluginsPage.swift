import AppKit
import SwiftUI

@MainActor
struct PluginsPage: View {
    @ObservedObject var store: InstanceStore
    @State private var query = ""
    private enum Filter: String, CaseIterable {
        case all = "全部", enabled = "默认加载", pinned = "已固定", managed = "内置", issues = "需处理"
    }
    @State private var filter = Filter.all
    @State private var selectedID: UUID?
    @State private var manifests: [UUID: Result<[String], Error>] = [:]
    @State private var reloadID = UUID()
    private func invalid(_ plugin: BrowserPlugin) -> Bool {
        if case .failure? = manifests[plugin.id] { return true }
        return false
    }
    private func canEdit(_ plugin: BrowserPlugin) -> Bool {
        if case .success? = manifests[plugin.id] { return true }
        return false
    }
    @State private var grid = false

    private func matches(_ plugin: BrowserPlugin, _ key: Filter) -> Bool {
        switch key {
        case .enabled: return plugin.enabled
        case .pinned: return plugin.pinToToolbar == true
        case .managed: return plugin.id == store.managedExtension?.id
        case .issues: return invalid(plugin) || plugin.manifestVersion < 3
        case .all: return true
        }
    }

    private var visible: [BrowserPlugin] {
        sortedPlugins.filter { matches($0, filter) && (query.isEmpty || ($0.name + $0.path).localizedCaseInsensitiveContains(query)) }
    }

    var body: some View {
        WorkspacePage(layout: .plugins) { _, split in
            HStack {
                LibraryHeading(title: "插件", note: "管理已解压的 Chrome 扩展。加载与固定将在下次启动时生效。")
                Button("添加或扫描目录…", action: choosePlugin).buttonStyle(ManagerButtonStyle(emphasis: .primary))
            }
            HStack {
                TextField("搜索插件", text: $query).textFieldStyle(ManagerTextFieldStyle()).frame(maxWidth: 190)
                ManagerSegments(title: "筛选", selection: $filter, options: Filter.allCases) { key in
                    "\(key.rawValue) \(store.plugins.filter { matches($0, key) }.count)"
                }
                Spacer(minLength: 0)
                Button { grid.toggle() } label: { Image(systemName: grid ? "list.bullet" : "square.grid.2x2") }
            }
            if !store.pluginUndo.isEmpty {
                HStack {
                    Label("\(store.pluginUndo.count) 个插件已保存，下次启动生效", systemImage: "clock")
                    Spacer()
                    Button("撤销", action: store.undoPluginOptions)
                }.padding(10).background(Color.yellow.opacity(0.14), in: RoundedRectangle(cornerRadius: 9))
            }
            let selection = visible.first { $0.id == selectedID } ?? visible.first
            if split {
                HStack(alignment: .top, spacing: 14) {
                    pluginList(selection, split: true)
                    if let selection {
                        details(selection).workspaceScroll(true).workspaceCard().frame(width: 292).id(selection.id)
                    }
                }
            } else {
                pluginList(selection, split: false)
                if let selection { details(selection).workspaceCard() }
            }
        }
        .task(id: ManifestRequest(plugins: store.plugins, reload: reloadID)) {
            let plugins = store.plugins
            let results = await Task.detached(priority: .utility) {
                var values: [UUID: Result<[String], Error>] = [:]
                for plugin in plugins {
                    values[plugin.id] = Result { try PluginPermissions.read(URL(fileURLWithPath: plugin.path)) }
                }
                return values
            }.value
            if !Task.isCancelled { manifests = results }
        }
        .dropDestination(for: URL.self) { urls, _ in
            let directories = urls.filter(\.isFileURL)
            return !directories.isEmpty && store.addPlugins(directories: directories) > 0
        }
    }

    private struct ManifestRequest: Equatable {
        let plugins: [BrowserPlugin]
        let reload: UUID
    }

    private func pluginList(_ selection: BrowserPlugin?, split: Bool) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("工具栏预览").foregroundStyle(.secondary)
                Text("  example.com").font(.caption).padding(5).frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color.primary.opacity(0.05), in: Capsule())
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack {
                        ForEach(sortedPlugins.filter { canEdit($0) && $0.enabled && $0.pinToToolbar == true }) { plugin in
                            PluginArtwork(plugin: plugin).help(plugin.name)
                        }
                    }
                }.frame(maxWidth: 155).frame(height: ManagerMetrics.controlHeight)
                Image(systemName: "puzzlepiece.extension")
            }
            Divider()
            if !grid {
                HStack {
                    Text("插件与版本")
                    Spacer()
                    Text("默认加载").frame(width: 64)
                    Text("固定").frame(width: 36)
                }.font(.caption.weight(.medium)).foregroundStyle(.secondary).padding(.horizontal, 9)
            }
            VStack(alignment: .leading) {
                if visible.isEmpty { Text(store.plugins.isEmpty ? "尚未添加插件" : "没有匹配的插件").foregroundStyle(.secondary).padding() }
                LazyVGrid(columns: grid ? [GridItem(.adaptive(minimum: 218))] : [GridItem(.flexible())], spacing: 6) {
                    ForEach(visible) { plugin in
                        HStack {
                            PluginArtwork(plugin: plugin)
                            VStack(alignment: .leading, spacing: 3) {
                                Text(plugin.name).fontWeight(.semibold)
                                Text(invalid(plugin) ? "清单读取失败" : "v\(plugin.version) · MV\(plugin.manifestVersion)")
                                    .foregroundStyle(matches(plugin, .issues) ? Color.orange : .secondary).font(.caption)
                            }.lineLimit(1)
                            Spacer()
                            Toggle("默认加载", isOn: setting(plugin, pin: false)).labelsHidden().toggleStyle(.switch)
                                .tint(Brand.orange).help("默认加载").disabled(!canEdit(plugin))
                            Toggle(isOn: setting(plugin, pin: true)) {
                                Image(systemName: plugin.pinToToolbar == true ? "pin.fill" : "pin")
                            }.toggleStyle(.button).help("固定到工具栏").disabled(!canEdit(plugin))
                        }.padding(9).background(Brand.orange.opacity(selection?.id == plugin.id ? 0.12 : 0),
                                                  in: RoundedRectangle(cornerRadius: 8))
                            .contentShape(Rectangle()).onTapGesture { selectedID = plugin.id }
                    }
                }
            }.workspaceScroll(split)
            Button(action: choosePlugin) {
                Label("拖入已解压的扩展目录，或点击扫描根目录", systemImage: "arrow.down.to.line")
                    .frame(maxWidth: .infinity, minHeight: 62)
                    .overlay(RoundedRectangle(cornerRadius: 9).stroke(Color.secondary.opacity(0.4), style: StrokeStyle(dash: [4])))
            }.buttonStyle(.plain).foregroundStyle(.secondary)
        }.workspaceCard()
    }

    private func setting(_ plugin: BrowserPlugin, pin: Bool) -> Binding<Bool> {
        Binding(get: { pin ? plugin.pinToToolbar == true : plugin.enabled }, set: { value in
            store.setPluginOption(plugin, pin: pin, enabled: value)
        })
    }

    private func details(_ plugin: BrowserPlugin) -> some View {
        let users = store.runningInstances.filter { $0.pluginIDs?.contains(plugin.id) == true }.map(\.name)
        let directory = URL(fileURLWithPath: plugin.path)
        let permissions = manifests[plugin.id]
        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                PluginArtwork(plugin: plugin)
                Text(plugin.name).font(.headline)
                if plugin.id == store.managedExtension?.id { StatusBadge(text: "内置", color: Brand.orange) }
            }
            Divider()
            Group {
                Toggle("新身份默认加载", isOn: setting(plugin, pin: false))
                Toggle("固定到工具栏", isOn: setting(plugin, pin: true))
            }.disabled(!canEdit(plugin))
            Divider()
            Text("正在使用").font(.headline)
            Text(users.isEmpty ? "暂无运行中的身份使用" : users.joined(separator: " · ")).foregroundStyle(.secondary)
            Text("权限").font(.headline)
            switch permissions {
            case .none: ProgressView().controlSize(.small)
            case .failure(let error)?:
                Label("无法读取 manifest.json · \(error.localizedDescription)", systemImage: "exclamationmark.triangle")
                    .font(.callout).foregroundStyle(.red)
            case .success(let values)?:
                if values.isEmpty { Text("未声明权限").foregroundStyle(.secondary) }
                PermissionTags {
                    ForEach(values, id: \.self) { name in
                        let sensitive = PluginPermissions.sensitive(name)
                        Text(name).font(.caption.monospaced()).lineLimit(2).help(name)
                            .foregroundStyle(sensitive ? Color.orange : Color.secondary)
                            .padding(.horizontal, 7).padding(.vertical, 4)
                            .background((sensitive ? Color.orange : Color.secondary).opacity(0.12), in: Capsule())
                    }
                }
                if values.contains(where: PluginPermissions.sensitive) {
                    Text("高亮权限可能访问浏览记录、站点数据或代理设置，请确认来源可信。").font(.caption).foregroundStyle(.secondary)
                }
            }
            if plugin.manifestVersion < 3 { Text("旧版扩展可能无法加载，请检查是否有 MV3 版本。").foregroundStyle(.orange) }
            Divider()
            Text("扩展 ID 与目录").font(.headline)
            Text(ExtensionInstaller.chromiumExtensionID(for: plugin) ?? "无法确定").font(.caption.monospaced()).textSelection(.enabled)
            Text(plugin.path).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            HStack {
                Button("打开目录") { NSWorkspace.shared.open(directory) }
                Button("重新载入") { store.addPlugin(directory: directory); reloadID = UUID() }
                if plugin.id != store.managedExtension?.id {
                    Button("移除", role: .destructive) {
                        store.removePlugin(plugin)
                    }.help("仅移除记录，保留本地目录")
                }
            }.disabled(plugin.id == store.managedExtension?.id)
        }.toggleStyle(.switch).tint(Brand.orange)
    }

    private var sortedPlugins: [BrowserPlugin] {
        store.plugins.sorted { left, right in
            let managedID = store.managedExtension?.id
            let leftIsManaged = left.id == managedID
            let rightIsManaged = right.id == managedID
            if leftIsManaged != rightIsManaged { return leftIsManaged }
            return left.createdAt < right.createdAt
        }
    }

    private func choosePlugin() {
        let panel = NSOpenPanel()
        panel.title = "选择插件目录或浏览器扩展根目录"
        panel.message = "可以多选；根目录下包含的有效 Chrome 插件会被自动识别。"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = true
        if panel.runModal() == .OK { store.addPlugins(directories: panel.urls) }
    }
}

/// Keep a permission together whenever it fits on a fresh line.
private struct PermissionTags: Layout {
    private let spacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let width = proposal.width ?? subviews.reduce(CGFloat.zero) { $0 + $1.sizeThatFits(.unspecified).width + spacing }
        return CGSize(width: width, height: arrange(subviews, width: width))
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        _ = arrange(subviews, width: bounds.width, origin: bounds.origin)
    }

    private func arrange(_ subviews: Subviews, width: CGFloat, origin: CGPoint? = nil) -> CGFloat {
        var x: CGFloat = 0, y: CGFloat = 0, rowHeight: CGFloat = 0
        for tag in subviews {
            let size = tag.sizeThatFits(ProposedViewSize(width: width, height: nil))
            if x > 0 && x + size.width > width {
                x = 0
                y += rowHeight + spacing
                rowHeight = 0
            }
            if let origin {
                tag.place(at: CGPoint(x: origin.x + x, y: origin.y + y), anchor: .topLeading, proposal: ProposedViewSize(size))
            }
            rowHeight = max(rowHeight, size.height)
            x += size.width + spacing
        }
        return y + rowHeight
    }
}

enum PluginPermissions {
    static func read(_ directory: URL) throws -> [String] {
        let data = try Data(contentsOf: directory.appendingPathComponent("manifest.json"))
        guard let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw YTrayError.invalidPlugin(directory.path)
        }
        var names = Set<String>()
        for key in ["permissions", "host_permissions", "optional_permissions", "optional_host_permissions"] {
            guard let field = object[key] else { continue }
            guard let values = field as? [String] else { throw YTrayError.invalidPlugin(key) }
            names.formUnion(values)
        }
        return names.sorted()
    }

    static func sensitive(_ name: String) -> Bool {
        ["<all_urls>", "cookies", "debugger", "history", "nativeMessaging", "proxy", "webRequest", "clipboardRead"].contains(name)
            || name.contains("://*")
    }
}
