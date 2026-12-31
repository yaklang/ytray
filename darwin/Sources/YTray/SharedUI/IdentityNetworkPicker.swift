import SwiftUI

enum LaunchNetwork: Hashable {
    case ask
    case direct
    case proxy(UUID)

    init(settings: LaunchSettings, template: IdentityTemplate?) {
        switch template?.network {
        case .direct: self = .direct
        case .saved: self = (template?.proxyID).map { .proxy($0) } ?? .ask
        default:
            switch settings.newIdentityNetwork {
            case .direct: self = .direct
            case .ask: self = .ask
            case .proxy: self = settings.newIdentityProxy.map { .proxy($0.id) } ?? .ask
            }
        }
    }

    func proxy(in settings: LaunchSettings) -> ProxyPreset? {
        guard case .proxy(let id) = self else { return nil }
        return settings.recentProxyPresets.first { $0.id == id }
    }

    func issue(in settings: LaunchSettings) -> String? {
        if self == .ask { return "请选择本次使用的网络。" }
        if case .proxy = self, proxy(in: settings) == nil { return "代理已移除，请重新选择。" }
        return nil
    }

    func title(in settings: LaunchSettings) -> String {
        switch self {
        case .ask: return "请选择本次网络"
        case .direct: return "直连"
        case .proxy: return proxy(in: settings)?.menuTitle ?? "代理已移除"
        }
    }
}

@MainActor
struct IdentityNetworkPicker: View {
    @ObservedObject var store: InstanceStore
    @Binding var selection: LaunchNetwork
    @State private var adding = false

    var body: some View {
        Menu {
            Picker("网络", selection: $selection) {
                if selection == .ask { Text("请选择本次网络").tag(LaunchNetwork.ask).disabled(true) }
                Text("直连").tag(LaunchNetwork.direct)
                ForEach(store.settings.recentProxyPresets) { item in
                    Text(item.menuTitle).tag(LaunchNetwork.proxy(item.id))
                }
            }.labelsHidden().pickerStyle(.inline)
            Divider()
            Button("＋ 添加代理…") { adding = true }
        } label: {
            HStack {
                Text(selection.title(in: store.settings)).lineLimit(1).truncationMode(.middle)
                Spacer()
                Image(systemName: "chevron.up.chevron.down").font(.caption).foregroundStyle(.secondary)
            }.padding(.horizontal, 10).frame(height: ManagerMetrics.controlHeight)
                .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 7))
                .overlay(RoundedRectangle(cornerRadius: 7).stroke(Color.primary.opacity(0.16)))
                .contentShape(Rectangle())
        }
        .menuStyle(.borderlessButton).menuIndicator(.hidden)
        .accessibilityIdentifier("workspace.network.choice")
        .sheet(isPresented: $adding) {
            AddProxySheet(store: store) { selection = .proxy($0.id) }
        }
    }
}

@MainActor
struct AddProxySheet: View {
    @ObservedObject var store: InstanceStore
    let onSave: (ProxyPreset) -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var address = ""
    @State private var remark = ""
    @State private var authentication = false
    @State private var username = ""
    @State private var password = ""
    @State private var validation = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("添加代理").font(.title3.bold())
            TextField("代理地址，例如 127.0.0.1:8083", text: $address)
            Text("支持 HTTP 和 HTTPS").font(.caption).foregroundStyle(.secondary)
            TextField("名称（选填）", text: $remark)
            Toggle("需要用户名和密码", isOn: $authentication).toggleStyle(.checkbox)
            if authentication {
                TextField("用户名", text: $username)
                SecureField("密码", text: $password)
            }
            if !validation.isEmpty { Text(validation).foregroundStyle(.red) }
            HStack {
                Spacer()
                Button("取消") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("保存并选择", action: save)
                    .buttonStyle(ManagerButtonStyle(emphasis: .primary)).keyboardShortcut(.defaultAction)
            }
        }.padding(20).frame(width: 400).textFieldStyle(ManagerTextFieldStyle())
    }

    private func save() {
        let user = authentication ? username.trimmingCharacters(in: .whitespacesAndNewlines) : ""
        if authentication && (user.isEmpty || password.isEmpty) { validation = "请填写用户名和密码。"; return }
        let server: String
        do { server = try HTTPProxyAddress.normalize(address) }
        catch { validation = "请检查代理地址和端口，认证信息请单独填写。"; return }
        let proxy = ProxyPreset(server: server, remark: remark.trimmingCharacters(in: .whitespacesAndNewlines),
                                username: user, password: authentication ? password : "")
        guard !store.hasDuplicateProxy(proxy) else { validation = "地址和用户名已存在，请选择已有代理。"; return }
        store.saveProxyPreset(proxy, target: store.settings.presetProxyCheckTarget)
        onSave(proxy)
        dismiss()
    }
}
