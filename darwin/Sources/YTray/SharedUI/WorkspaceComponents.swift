import AppKit
import SwiftUI

enum WorkspaceStyle {
    static let inset: CGFloat = 22
    static let success = Color(nsColor: .systemGreen)
    static let surface = Color(nsColor: .controlBackgroundColor)
    static let insetSurface = Color(nsColor: .textBackgroundColor)
}

enum WorkspaceLayout {
    case network, plugins, mcp

    func usesColumns(in size: CGSize) -> Bool {
        // Leave room below each page's non-scrolling controls for the two panes.
        switch self {
        case .network: return size.width >= 810 && size.height >= 480
        case .plugins: return size.width >= 790 && size.height >= 480
        case .mcp: return size.width >= 870 && size.height >= 620
        }
    }
}

/// A split workspace gives the remaining height to its scrollable panes.
/// A small window scrolls the whole stack, without nested vertical lists.
struct WorkspacePage<Content: View>: View {
    let layout: WorkspaceLayout
    @ViewBuilder let content: (CGSize, Bool) -> Content

    var body: some View {
        GeometryReader { bounds in
            let split = layout.usesColumns(in: bounds.size)
            VStack(alignment: .leading, spacing: 14) {
                content(bounds.size, split)
            }
            .padding(WorkspaceStyle.inset)
            .workspaceScroll(!split)
        }
    }
}

extension View {
    @ViewBuilder func workspaceScroll(_ enabled: Bool) -> some View {
        if enabled {
            ScrollView {
                self.frame(maxWidth: .infinity, alignment: .leading)
            }
            .scrollBounceBehavior(.basedOnSize)
        } else {
            self
        }
    }
}

struct LibraryEmptyCard: View {
    let title: String
    let symbol: String
    let detail: String
    let button: String
    let action: () -> Void

    var body: some View {
        VStack(spacing: 10) {
            Image(systemName: symbol).font(.system(size: 32, weight: .light)).foregroundStyle(.secondary)
            Text(title).font(.headline)
            Text(detail).foregroundStyle(.secondary).multilineTextAlignment(.center).frame(maxWidth: 400)
            Button(action: action) { Label(button, systemImage: "plus") }
                .buttonStyle(ManagerButtonStyle(emphasis: .primary)).padding(.top, 6)
        }.frame(maxWidth: .infinity, minHeight: 248).workspaceCard()
    }
}

struct LibraryHeading: View {
    let title: String
    let note: String

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title).font(.title2.bold())
            Text(note).font(.callout).foregroundStyle(.secondary)
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct DisableLoginSheet: View {
    @ObservedObject var manager: LaunchAtLoginManager

    var body: some View {
        ManagerConfirmation(title: "关闭开机启动？", icon: "power", message: "下次登录时需要手动启动 YTray。正在运行的浏览器不受影响。",
                            action: "关闭开机启动") { _ = manager.setEnabled(false) }
    }
}

struct ManagerConfirmation: View {
    let title: String
    let icon: String
    let message: String
    let action: String
    let confirm: () -> Void
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack {
                Label(title, systemImage: icon).font(.title3.bold())
                Spacer()
                Button { dismiss() } label: { Image(systemName: "xmark") }.buttonStyle(.plain).help("关闭")
            }
            Text(message)
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Divider()
            HStack {
                Spacer()
                Button("取消") { dismiss() }.keyboardShortcut(.cancelAction)
                Button(action) {
                    dismiss()
                    confirm()
                }.buttonStyle(ManagerButtonStyle(emphasis: .primary))
            }
        }.padding(22).frame(width: 400).buttonStyle(ManagerButtonStyle())
    }
}

struct RuntimeArtwork: View {
    let runtime: BrowserRuntime
    var size: CGFloat = 30

    var body: some View {
        Group {
            if FileManager.default.fileExists(atPath: runtime.executablePath) {
                Image(nsImage: icon).resizable().interpolation(.high)
            } else {
                Image(systemName: runtime.kind.symbol).resizable().scaledToFit().foregroundStyle(.secondary)
            }
        }.frame(width: size, height: size)
    }

    private var icon: NSImage {
        var url = URL(fileURLWithPath: runtime.executablePath)
        while url.path != "/" {
            if url.pathExtension.lowercased() == "app" {
                return NSWorkspace.shared.icon(forFile: url.path)
            }
            url.deleteLastPathComponent()
        }
        return NSWorkspace.shared.icon(forFile: runtime.executablePath)
    }
}

struct PluginArtwork: View {
    let plugin: BrowserPlugin

    @State private var artwork: NSImage?
    var body: some View {
        Group {
            if let image = artwork {
                Image(nsImage: image)
                    .resizable()
                    .interpolation(.high)
                    .scaledToFit()
                    .padding(2)
            } else {
                Image(systemName: "puzzlepiece.extension.fill")
                    .resizable()
                    .scaledToFit()
                    .padding(7)
                    .foregroundStyle(Brand.orange)
            }
        }
        .task(id: plugin) {
            let value = await Task.detached(priority: .utility) { [plugin] in PluginIconSource.image(for: plugin) }.value
            if !Task.isCancelled { artwork = value }
        }
        .frame(width: 34, height: 34)
        .background(Brand.orange.opacity(0.09), in: RoundedRectangle(cornerRadius: 8))
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }
}

extension View {
    func workspaceCard() -> some View {
        padding(14).frame(maxWidth: .infinity, alignment: .leading)
            .background(WorkspaceStyle.surface, in: RoundedRectangle(cornerRadius: 11))
            .overlay(RoundedRectangle(cornerRadius: 11).stroke(Color.primary.opacity(0.09)))
    }
}
