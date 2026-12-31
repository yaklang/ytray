import AppKit
import SwiftUI

struct MCPToolCatalog: View {
    private struct Tool: Identifiable {
        let service: MCPClientConfig.Kind
        let name: String
        let summary: String
        let description: String
        let properties: [String: Any]
        let required: [String]
        var id: String { service.rawValue + ":" + name }
    }

    @Environment(\.dismiss) private var dismiss
    @State private var service: MCPClientConfig.Kind?
    @State private var query = ""
    @State private var selection: String?
    @State private var copied: String?
    @FocusState private var searching: Bool
    private let services: [MCPClientConfig.Kind?]
    private let tools: [Tool]

    init(service: MCPClientConfig.Kind?, groups: [(MCPClientConfig.Kind, [[String: Any]])]) {
        _service = State(initialValue: service)
        services = [nil] + groups.map { Optional($0.0) }
        tools = groups.flatMap { group, definitions in
            definitions.compactMap { entry -> Tool? in
                guard let name = entry["name"] as? String else { return nil }
                let schema = entry["inputSchema"] as? [String: Any]
                let description = MCPToolTitles.summary(name, fallback: entry["description"] as? String ?? "")
                let summary = MCPToolTitles.title(name)
                return Tool(service: group, name: name, summary: summary,
                            description: description, properties: schema?["properties"] as? [String: Any] ?? [:],
                            required: schema?["required"] as? [String] ?? [])
            }
        }
    }

    private var results: [Tool] {
        let text = query.trimmingCharacters(in: .whitespacesAndNewlines)
        return tools.filter { tool in
            (service == nil || service == tool.service) &&
                (text.isEmpty || [tool.service.title, tool.name, tool.summary, tool.description]
                    .contains { $0.localizedCaseInsensitiveContains(text) })
        }
    }

    var body: some View {
        let rows = results
        let selected = rows.first { $0.id == selection } ?? rows.first
        VStack(spacing: 0) {
            VStack(spacing: 16) {
                HStack {
                    Label("MCP 工具清单", systemImage: "wrench.and.screwdriver").font(.title2.bold())
                    Text("\(rows.count) 个工具").foregroundStyle(.secondary)
                    Spacer()
                    Button { dismiss() } label: { Image(systemName: "xmark") }
                        .buttonStyle(.plain).keyboardShortcut(.cancelAction).help("关闭")
                }
                HStack(spacing: 20) {
                    Picker("服务", selection: $service) {
                        ForEach(services, id: \.self) { group in
                            let count = tools.filter { group == nil || group == $0.service }.count
                            Text("\(group?.title ?? "全部")  \(count)").tag(group)
                        }
                    }.pickerStyle(.segmented).labelsHidden()
                    TextField("搜索工具名或说明", text: $query).focused($searching)
                        .textFieldStyle(ManagerTextFieldStyle()).frame(width: 230)
                }
            }.padding(20)
            Divider()
            if let selected {
                HStack(spacing: 0) {
                    ScrollView {
                        LazyVStack(spacing: 3) {
                            ForEach(rows) { tool in
                                Button { selection = tool.id } label: {
                                    VStack(alignment: .leading, spacing: 4) {
                                        Text(tool.name).font(.body.monospaced().weight(.semibold))
                                        Text(tool.summary).font(.caption).foregroundStyle(.secondary)
                                    }.lineLimit(1).padding(10).frame(maxWidth: .infinity, alignment: .leading)
                                        .background(Brand.orange.opacity(tool.id == selected.id ? 0.14 : 0), in: RoundedRectangle(cornerRadius: 8))
                                        .contentShape(Rectangle())
                                }.buttonStyle(.plain)
                            }
                        }.padding(10)
                    }.frame(width: 294).id(rows.map(\.id))
                    Divider()
                    ScrollView { detail(selected).padding(22) }
                        .id(selected.id).frame(maxWidth: .infinity).background(Color(nsColor: .controlBackgroundColor))
                }
            } else {
                ContentUnavailableView("没有匹配的工具", systemImage: "magnifyingglass", description: Text("请更换关键词或切换服务"))
            }
        }.frame(width: 770, height: 518).tint(Brand.orange)
            .onAppear { searching = true }
            .onChange(of: query) { selection = nil }
            .onChange(of: service) { selection = nil }
    }

    private func detail(_ tool: Tool) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                StatusBadge(text: tool.service.title, color: Brand.orange)
                Spacer()
                Button(copied == tool.id ? "已复制" : "复制名称") {
                    NSPasteboard.general.clearContents()
                    copied = NSPasteboard.general.setString(tool.name, forType: .string) ? tool.id : nil
                }.buttonStyle(ManagerButtonStyle())
            }
            Text(tool.name).font(.title3.monospaced().bold())
            Text(tool.description).foregroundStyle(.secondary)
            Divider().padding(.vertical, 5)
            Text(tool.properties.isEmpty ? "无输入参数" : "输入参数").font(.headline)
            ForEach(tool.properties.keys.sorted(), id: \.self) { name in
                let parameter = tool.properties[name] as? [String: Any]
                HStack {
                    Text(name).monospaced().bold()
                    Text(parameter?["type"] as? String ?? "").foregroundStyle(.secondary)
                    Spacer()
                    Text(tool.required.contains(name) ? "必填" : "可选").font(.caption).foregroundStyle(.secondary)
                }
                if let description = parameter?["description"] as? String {
                    Text(description).font(.callout).foregroundStyle(.secondary)
                }
            }
        }.textSelection(.enabled)
    }
}
