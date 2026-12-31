import Foundation

/// Concrete settings saved with an identity. Candidate pools belong to the template only.
struct BrowserEnvironment: Codable, Equatable {
    struct Region {
        let title: String
        let language: String
        let zone: String

        init(_ title: String, _ language: String, _ zone: String) {
            self.title = title
            self.language = language
            self.zone = zone
        }
    }

    static let regions = [
        Region("美国 · 纽约", "en-US", "America/New_York"),
        Region("美国 · 洛杉矶", "en-US", "America/Los_Angeles"),
        Region("英国 · 伦敦", "en-GB", "Europe/London"),
        Region("法国 · 巴黎", "fr-FR", "Europe/Paris"),
        Region("德国 · 柏林", "de-DE", "Europe/Berlin"),
        Region("中国 · 上海", "zh-CN", "Asia/Shanghai"),
        Region("中国香港", "zh-HK", "Asia/Hong_Kong"),
        Region("日本 · 东京", "ja-JP", "Asia/Tokyo"),
        Region("韩国 · 首尔", "ko-KR", "Asia/Seoul"),
        Region("新加坡", "en-SG", "Asia/Singapore"),
        Region("澳大利亚 · 悉尼", "en-AU", "Australia/Sydney")
    ]
    static let displays: [(window: String, viewport: String)] = [
        (window: "1024×768", viewport: "960×640"), ("1280×800", "1200×680"),
        ("1366×768", "1280×648"), ("1440×900", "1360×780"),
        ("1600×900", "1520×780"), ("1920×1080", "1840×960")
    ]

    enum Permission: String, Codable { case ask, block }
    enum WebRTC: String, Codable { case browser, publicOnly, restricted }
    enum Scheme: String, Codable { case light, dark }
    enum Motion: String, Codable { case normal, reduced }

    var templateID: UUID?
    var templateName = ""
    var sampled = false
    var language = ""
    var timeZone = ""
    var window = ""
    var viewport = ""
    var pixelRatio: Double?
    var scheme: Scheme?
    var motion: Motion?
    var webRTC: WebRTC?
    var blockThirdPartyCookies = false
    var location: Permission?
    var camera: Permission?
    var microphone: Permission?

    var region: Region? {
        Self.regions.first { $0.zone == timeZone && $0.language == language }
    }

    var needsSession: Bool {
        !timeZone.isEmpty || !viewport.isEmpty || pixelRatio != nil || scheme != nil || motion != nil
    }

    static func size(_ input: String) -> (width: Int, height: Int)? {
        let parts = input.components(separatedBy: CharacterSet(charactersIn: "×xX,"))
        guard parts.count == 2, let w = Int(parts[0].trimmingCharacters(in: .whitespaces)),
              let h = Int(parts[1].trimmingCharacters(in: .whitespaces)),
              (240...8192).contains(w), (240...8192).contains(h) else { return nil }
        return (w, h)
    }

    static func normalizedSize(_ input: String) -> String {
        guard let size = size(input) else { return input }
        return "\(size.width)×\(size.height)"
    }

    var issue: String? {
        if !language.isEmpty && language.range(of: #"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}\z"#, options: .regularExpression) == nil {
            return "请输入单个浏览器语言，例如 zh-CN 或 en-US。"
        }
        if !timeZone.isEmpty && timeZone != "UTC" &&
            (!TimeZone.knownTimeZoneIdentifiers.contains(timeZone) && !Self.regions.contains(where: { $0.zone == timeZone })) {
            return "请选择或输入有效的 IANA 时区，例如 Asia/Shanghai。"
        }
        if !window.isEmpty && Self.size(window) == nil { return "窗口宽高须在 240–8192 之间，例如 1440×900。" }
        if !viewport.isEmpty && Self.size(viewport) == nil { return "视口宽高须在 240–8192 之间，例如 1360×780。" }
        if let pixelRatio, !(1...3).contains(pixelRatio) { return "设备像素比须在 1–3 之间。" }
        return nil
    }

    mutating func select(_ region: Region) {
        language = region.language
        timeZone = region.zone
    }

    mutating func sample(regions: [String], windows: [String]) {
        if let region = Self.regions.filter({ regions.contains($0.zone) }).randomElement() { select(region) }
        if let display = Self.displays.filter({ windows.contains($0.window) }).randomElement() {
            window = display.window
            viewport = display.viewport
        }
    }

    /// Merge only managed keys. Preserve existing per-site choices and pinned extensions.
    func prepareProfile(_ profile: URL) throws {
        if let issue { throw YTrayError.launchFailed(issue) }
        let directory = profile.appendingPathComponent("Default", isDirectory: true)
        let url = directory.appendingPathComponent("Preferences")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        var prefs: [String: Any] = [:]
        if FileManager.default.fileExists(atPath: url.path) {
            guard let existing = try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any] else {
                throw YTrayError.launchFailed("浏览器 Preferences 格式无效")
            }
            prefs = existing
        }
        func merge(_ section: String, _ fields: [String: Any]) {
            var values = prefs[section] as? [String: Any] ?? [:]
            values.merge(fields) { _, updated in updated }
            prefs[section] = values
        }
        if let primary = language.split(separator: "-").first {
            let languages = language == primary ? language : "\(language),\(primary)"
            merge("intl", ["accept_languages": languages, "selected_languages": languages])
        }
        if webRTC == .publicOnly || webRTC == .restricted {
            merge("webrtc", ["ip_handling_policy": webRTC == .publicOnly ? "default_public_interface_only" : "disable_non_proxied_udp"])
        }
        if blockThirdPartyCookies { merge("profile", ["cookie_controls_mode": 1]) }
        let profilePrefs = prefs["profile"] as? [String: Any]
        var permissions = profilePrefs?["default_content_setting_values"] as? [String: Any] ?? [:]
        for (key, setting) in [("geolocation", location), ("media_stream_camera", camera), ("media_stream_mic", microphone)] {
            if let setting { permissions[key] = setting == .block ? 2 : 3 }
        }
        if !permissions.isEmpty { merge("profile", ["default_content_setting_values": permissions]) }
        if needsSession { merge("session", ["restore_on_startup": 5]) }
        try JSONSerialization.data(withJSONObject: prefs).write(to: url, options: .atomic)
    }
}
