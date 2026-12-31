import AppKit
import ImageIO
import SwiftUI

struct CachedThumbnail: View {
    let path: String
    let updated: Date?
    var contentMode: ContentMode = .fit
    @State private var image: NSImage?
    @State private var failed = false
    private static let cache: NSCache<NSString, NSImage> = {
        let cache = NSCache<NSString, NSImage>()
        cache.countLimit = 48
        return cache
    }()

    private var key: String { "\(path)|\(updated?.timeIntervalSinceReferenceDate ?? 0)" }

    var body: some View {
        Group {
            if let image { Image(nsImage: image).resizable().aspectRatio(contentMode: contentMode) }
            else if failed { Label("预览暂不可用", systemImage: "photo").foregroundStyle(.secondary) }
            else { ProgressView().controlSize(.small) }
        }
        .task(id: key) {
            let identifier = key as NSString
            failed = false
            if let cached = Self.cache.object(forKey: identifier) { image = cached; return }
            image = nil
            let file = URL(fileURLWithPath: path)
            let thumbnail = await Task.detached(priority: .utility) { () -> CGImage? in
                guard let source = CGImageSourceCreateWithURL(file as CFURL, nil) else { return nil }
                let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true,
                    kCGImageSourceThumbnailMaxPixelSize: 1024, kCGImageSourceShouldCacheImmediately: true]
                return CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
            }.value
            guard !Task.isCancelled else { return }
            guard let thumbnail else { image = nil; failed = true; return }
            let result = NSImage(cgImage: thumbnail, size: .zero)
            Self.cache.setObject(result, forKey: identifier)
            image = result
        }
    }
}
