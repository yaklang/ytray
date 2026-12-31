import AppKit
import SwiftUI

@MainActor
struct TemplatesPage: View {
    @ObservedObject var store: InstanceStore
    let create: (IdentityTemplate) -> Void
    @State private var selection: UUID?
    @State private var editing: IdentityTemplate?
    @State private var removing: IdentityTemplate?

    var body: some View {
        VStack(spacing: 14) {
            if store.templates.isEmpty {
                LibraryEmptyCard(title: "环境模板", symbol: "square.3.layers.3d",
                                 detail: "保存地区、显示和网站权限，新建身份时一键套用。",
                                 button: "新建模板") { editing = IdentityTemplate() }
                Spacer()
            } else {
                HStack {
                    LibraryHeading(title: "环境模板", note: "管理浏览器、网络、地区与显示偏好。修改只影响新身份。")
                    Spacer()
                    Button("＋ 新建模板") { editing = IdentityTemplate() }.buttonStyle(ManagerButtonStyle(emphasis: .primary))
                }
                HStack(alignment: .top, spacing: 14) {
                    let current = store.templates.first { $0.id == selection } ?? store.templates.first
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 8) {
                            Text("已保存的模板  \(store.templates.count)").font(.headline)
                            ForEach(store.templates) { template in
                                Button { selection = template.id } label: {
                                    VStack(alignment: .leading, spacing: 7) {
                                        HStack {
                                            Text(template.name).fontWeight(.semibold).lineLimit(1)
                                            Spacer()
                                            StatusBadge(text: template.randomize == true ? "随机" : "固定", color: Brand.orange)
                                        }
                                        Text(template.summaryText).font(.caption).lineLimit(2).foregroundStyle(.secondary)
                                        if let issue = template.missingReference(runtimes: store.runtimes, proxies: store.settings.recentProxyPresets) {
                                            Text(issue).font(.caption).foregroundStyle(.red)
                                        }
                                    }.padding(10).frame(maxWidth: .infinity, alignment: .leading)
                                        .background(Brand.orange.opacity(current?.id == template.id ? 0.14 : 0), in: RoundedRectangle(cornerRadius: 8))
                                        .contentShape(Rectangle())
                                }.buttonStyle(.plain)
                            }
                        }
                    }.workspaceCard().frame(minWidth: 190, idealWidth: 240, maxWidth: 264)
                    if let current { ScrollView { details(current) }.frame(maxWidth: .infinity) }
                }
            }
        }.padding(WorkspaceStyle.inset)
        .onChange(of: store.templates.map(\.id)) { previous, ids in
            if let created = ids.first(where: { !previous.contains($0) }) { selection = created }
        }
        .sheet(item: $editing) { template in
            TemplateEditor(store: store, draft: template)
        }
        .sheet(item: $removing) { template in
            ManagerConfirmation(title: "删除环境模板？", icon: "trash", message: "已使用此模板创建的身份不受影响。", action: "删除模板") {
                store.removeTemplate(template)
            }
        }
    }

    private func details(_ template: IdentityTemplate) -> some View {
        let runtime = store.runtimes.first { $0.id == template.runtimeID }
        let proxy = store.settings.recentProxyPresets.first { $0.id == template.proxyID }
        let issue = template.missingReference(runtimes: store.runtimes, proxies: store.settings.recentProxyPresets)
        let values = template.fixedValues
        let random = template.randomize == true
        let region = BrowserEnvironment.regions.first { $0.language == values.language && $0.zone == values.timeZone }
        let network = template.network == .saved ? proxy?.menuTitle ?? "代理已移除" : template.network.rawValue
        let fields: [(String, String)] = [
            ("地区", random ? "\(template.regionPool?.count ?? 0) 个地区" : region?.title ?? "自定义或默认"),
            ("语言", random ? "随地区" : values.language.isEmpty ? "浏览器默认" : values.language),
            ("时区", random ? "随地区" : values.timeZone.isEmpty ? "系统" : values.timeZone),
            ("视口", random ? "\(template.windowPool?.count ?? 0) 组尺寸" : values.viewport.isEmpty ? "随窗口" : values.viewport),
            ("网络", network), ("浏览器", runtime?.displayTitle ?? (template.runtimeID == nil ? "启动时选择" : "浏览器已移除"))
        ]
        return VStack(alignment: .leading, spacing: 16) {
            HStack {
                Image(systemName: "square.3.layers.3d").foregroundStyle(Brand.orange)
                Text(template.name).font(.title3.bold())
                Spacer()
                Button("使用模板") { create(template) }.disabled(issue != nil).buttonStyle(ManagerButtonStyle(emphasis: .primary))
            }
            if let issue { Label(issue, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
            LazyVGrid(columns: Array(repeating: GridItem(.flexible()), count: 3), spacing: 10) {
                ForEach(fields.indices, id: \.self) { index in
                    VStack(alignment: .leading, spacing: 6) {
                        Text(fields[index].0).font(.caption).foregroundStyle(.secondary)
                        Text(fields[index].1).fontWeight(.medium).lineLimit(2).help(fields[index].1)
                    }.padding(12).frame(maxWidth: .infinity, minHeight: 76, alignment: .topLeading)
                        .background(Color.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 8))
                }
            }
            Text(random ? "每个新身份随机抽取地区和配套尺寸，恢复时沿用原配置。" : "窗口尺寸 · " + (values.window.isEmpty ? "浏览器默认" : values.window))
                .font(.callout).foregroundStyle(.secondary)
            Divider()
            HStack {
                Button("编辑") { editing = template }
                Button("另存为副本") {
                    var copy = template
                    copy.id = UUID()
                    copy.name += " 副本"
                    editing = copy
                }
                Spacer()
                Button("删除", role: .destructive) { removing = template }
            }
        }.workspaceCard()
    }
}
