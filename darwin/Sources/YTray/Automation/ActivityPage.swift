import AppKit
import SwiftUI

@MainActor
struct ActivityPage: View {
    @ObservedObject var store: InstanceStore
    @ObservedObject var navigation: ManagerNavigation
    @ObservedObject var computer: SystemControlController
    @State private var expanded: UUID?
    @State private var query = ""
    @State private var source: ActivitySource?
    @State private var category = Filter.all

    private enum Filter: Hashable {
        case all, category(ActivityCategory), failed

        func includes(_ event: Entry) -> Bool {
            switch self {
            case .all: return true
            case .category(let value): return value == event.category
            case .failed: return event.failed
            }
        }
    }
    @State private var failure = ""

    struct Entry: Identifiable, Encodable {
        let id: UUID
        let timestamp: Date
        let identity: UUID?
        let name: String
        let badge: String
        let title: String
        let source: ActivitySource
        let client: String
        let category: ActivityCategory
        let detail: String
        let failed: Bool
        var clientID: UUID?
        var step: Int = 0

        enum CodingKeys: String, CodingKey {
            case id, identity, name, badge, source, client, category, detail, failed, clientID, step
            case timestamp = "time"
            case title = "action"
        }

        var symbol: String {
            switch category {
            case .systemControl: return "desktopcomputer"
            case .browser: return "globe"
            case .screenshot: return "camera"
            case .sleep: return "moon"
            case .network: return "shield"
            case .launch: return "play"
            default: return "pencil"
            }
        }
    }

    private var entries: [Entry] {
        let names = Dictionary(store.instances.map { ($0.id, $0.name) }, uniquingKeysWith: { first, _ in first })
        let actions = store.activities.map { event in
            let name = event.instanceID.map { names[$0] ?? "已移除的身份" } ?? event.category.title
            return Entry(id: event.id, timestamp: event.timestamp, identity: event.instanceID,
                         name: name, badge: event.badge, title: event.action, source: event.source,
                         client: event.clientName ?? event.source.title, category: event.category,
                         detail: event.step > 0 ? "第 \(event.step) 步" : event.category.title, failed: !event.succeeded,
                         clientID: event.clientID, step: event.step)
        }
        let desktop = computer.recentActivity.map { event in
            Entry(id: event.id, timestamp: event.timestamp, identity: nil, name: "电脑控制", badge: "",
                  title: "电脑控制 · " + event.phase.label, source: event.source,
                  client: event.source == .mcp ? "MCP" : "本地诊断", category: .systemControl,
                  detail: event.summary, failed: event.phase == .failed)
        }
        return Array((actions + desktop).sorted { $0.timestamp > $1.timestamp }.prefix(500))
    }

    var body: some View {
        let all = entries
        let events = all.filter { event in
            (navigation.activityIdentity == nil || event.identity == navigation.activityIdentity?.id) &&
            (source == nil || event.source == source) &&
            category.includes(event) &&
            (query.isEmpty || (event.name + event.title + event.client + event.detail).localizedCaseInsensitiveContains(query))
        }
        let groups = Dictionary(grouping: events) { Calendar.current.startOfDay(for: $0.timestamp) }
        return VStack(alignment: .leading, spacing: 14) {
            HStack {
                LibraryHeading(title: "活动", note: "最近 500 条记录。电脑控制仅显示当前会话保留的操作。")
                Button("导出") { export(events) }.disabled(events.isEmpty)
            }
            metrics(all.filter { Calendar.current.isDateInToday($0.timestamp) })
            HStack {
                TextField("搜索操作或身份", text: $query).textFieldStyle(ManagerTextFieldStyle())
                Picker("来源", selection: $source) {
                    Text("全部").tag(ActivitySource?.none)
                    ForEach(ActivitySource.allCases, id: \.self) { Text($0.title).tag(Optional($0)) }
                }.labelsHidden().pickerStyle(.segmented).frame(width: 190)
                Picker("类型", selection: $category) {
                    Text("全部类型").tag(Filter.all)
                    ForEach(ActivityCategory.allCases, id: \.self) { Text($0.title).tag(Filter.category($0)) }
                    Text("失败").tag(Filter.failed)
                }.labelsHidden().frame(width: 116)
                Menu(navigation.activityIdentity?.name ?? "全部身份") {
                    Button("全部身份") { navigation.activityIdentity = nil }
                    ForEach(store.instances) { item in Button(item.name) { navigation.activityIdentity = item } }
                }.frame(width: 136)
            }
            if !failure.isEmpty { Text(failure).foregroundStyle(.red) }
            ScrollView {
                if events.isEmpty { ContentUnavailableView("暂无匹配活动", systemImage: "clock").workspaceCard() }
                LazyVStack(alignment: .leading, spacing: 8) {
                    ForEach(groups.keys.sorted(by: >), id: \.self) { day in
                        Text(Calendar.current.isDateInToday(day) ? "今天" : day.formatted(date: .abbreviated, time: .omitted))
                            .font(.caption.bold()).foregroundStyle(.secondary)
                        VStack(spacing: 0) {
                            ForEach(groups[day] ?? []) { event in
                                row(event)
                            }
                        }.workspaceCard()
                    }
                }
            }
        }.padding(WorkspaceStyle.inset)
    }

    private func metrics(_ today: [Entry]) -> some View {
        let grouped = Dictionary(grouping: today) { Calendar.current.component(.hour, from: $0.timestamp) }
        let maximum = max(grouped.values.map(\.count).max() ?? 0, 1)
        let share = today.isEmpty ? "—" : "\(100 * today.filter { $0.source == .mcp }.count / today.count)%"
        return HStack(spacing: 16) {
            metric("今天", String(today.count))
            metric("MCP 占比", share)
            metric("失败", String(today.filter(\.failed).count))
            metric("活跃身份", String(Set(today.compactMap(\.identity)).count))
            Divider()
            VStack(alignment: .leading, spacing: 4) {
                Text("按小时分布 · 橙色表示 MCP 操作").font(.caption).foregroundStyle(.secondary)
                HStack(alignment: .bottom, spacing: 3) {
                    ForEach(0..<24, id: \.self) { hour in
                        let events = grouped[hour] ?? []
                        let mcp = events.filter { $0.source == .mcp }.count
                        RoundedRectangle(cornerRadius: 2).fill(Color.secondary.opacity(0.35))
                            .frame(height: max(2, 32 * CGFloat(events.count) / CGFloat(maximum)))
                            .overlay(alignment: .bottom) {
                                RoundedRectangle(cornerRadius: 2).fill(Brand.orange)
                                    .frame(height: 32 * CGFloat(mcp) / CGFloat(maximum))
                            }.help("\(hour) 时 · \(events.count) 条 · MCP \(mcp) 条")
                    }
                }.frame(height: 32, alignment: .bottom)
            }
        }.workspaceCard()
    }

    private func metric(_ name: String, _ value: String) -> some View {
        VStack(alignment: .leading) {
            Text(name).font(.caption).foregroundStyle(.secondary)
            Text(value).font(.title2.bold()).monospacedDigit()
        }
    }

    private func row(_ event: Entry) -> some View {
        VStack(alignment: .leading) {
            Button { expanded = expanded == event.id ? nil : event.id } label: {
                HStack(spacing: 12) {
                    Text(event.timestamp, format: .dateTime.hour(.twoDigits(amPM: .omitted)).minute().second())
                        .font(.caption.monospaced()).foregroundStyle(.secondary)
                    Image(systemName: event.symbol).foregroundStyle(event.failed ? Color.red : Brand.orange).frame(width: 22)
                    Text(event.title).fontWeight(.semibold)
                    if event.identity != nil { IdentityBadge(value: event.badge, size: 22) }
                    Text(event.name).foregroundStyle(.secondary)
                    Spacer()
                    Text(event.client).font(.caption).foregroundStyle(.secondary)
                    Image(systemName: expanded == event.id ? "chevron.up" : "chevron.down").font(.caption)
                }.lineLimit(1).frame(height: 40).contentShape(Rectangle())
            }.buttonStyle(.plain)
            if expanded == event.id {
                HStack {
                    Text(event.timestamp.formatted() + " · " + event.detail).foregroundStyle(.secondary)
                    Spacer()
                    if let item = store.instances.first(where: { $0.id == event.identity }) {
                        Button("只看此身份") { navigation.activityIdentity = item }
                        Button("查看身份") { navigation.reveal(item.id) }
                    }
                }.padding(.bottom, 10)
            }
        }
    }

    private func export(_ events: [Entry]) {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "YTray-activity.json"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            try encoder.encode(events).write(to: url, options: .atomic)
            failure = ""
        } catch { failure = error.localizedDescription }
    }
}
