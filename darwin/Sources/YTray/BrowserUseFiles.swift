import Darwin
import Foundation
import UniformTypeIdentifiers

enum BrowserUseFiles {
    static let maximumBytes = 8 * 1024 * 1024
    // Leave room for Base64 and JSON in a 256 KiB native frame.
    static let chunkBytes = 144 * 1024

    static func paths(_ value: Any?) throws -> [String] {
        guard let paths = value as? [String], (1...12).contains(paths.count), Set(paths).count == paths.count,
              paths.reduce(0, { $0 + $1.utf16.count }) <= 1200,
              paths.allSatisfy({ path in
                  path.hasPrefix("/") && !path.contains("\\") && !path.contains("//") && !path.hasSuffix("/")
                      && !path.split(separator: "/").contains(where: { $0 == ".." || $0 == "." })
                      && path.rangeOfCharacter(from: .controlCharacters.union(.newlines)) == nil
              }) else { throw MCPToolError.invalidArguments("请选择 1 至 12 个本机文件的绝对路径") }
        return paths
    }

    // Run off the UI thread, only after local approval. Don't follow a final
    // symlink, consume a device stream or trust a file's size after opening it.
    static func read(_ path: String, remaining: Int) throws -> (String, String, Data) {
        let error = MCPToolError.unavailable("请选择本地普通文件，文件不能为空，合计最多 8 MiB")
        let fd = open(path, O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { throw error }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_size > 0, info.st_size <= remaining,
              let data = try? handle.read(upToCount: Int(info.st_size)), data.count == info.st_size else { throw error }
        let url = URL(fileURLWithPath: path)
        let mime = UTType(filenameExtension: url.pathExtension)?.preferredMIMEType ?? "application/octet-stream"
        return (url.lastPathComponent, mime.lowercased(), data)
    }
}
