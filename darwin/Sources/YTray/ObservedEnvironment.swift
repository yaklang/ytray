import Foundation

struct ObservedEnvironment: Decodable {
    let host: String
    let language: String
    let zone: String
    var window: String
    let viewport: String
    let ratio: Double
    let dark: Bool
    let reduced: Bool
    let location: String?
    let camera: String?
    let microphone: String?

    // Permission queries inspect state only and must not prompt for device access.
    static let expression = """
    (async () => {
      const permission = async name => {
        try { return (await navigator.permissions.query({name})).state } catch { return null }
      }
      const [location, camera, microphone] = await Promise.all(['geolocation','camera','microphone'].map(permission))
      return {host: window.location.host || window.location.protocol,
              language: navigator.language, zone: Intl.DateTimeFormat().resolvedOptions().timeZone,
              window: outerWidth + '×' + outerHeight, viewport: innerWidth + '×' + innerHeight,
              ratio: devicePixelRatio, dark: matchMedia('(prefers-color-scheme: dark)').matches,
              reduced: matchMedia('(prefers-reduced-motion: reduce)').matches, location, camera, microphone}
    })()
    """

    struct Row: Identifiable {
        let id: String
        let expected: String
        let actual: String
        var matches: Bool? {
            expected.isEmpty || actual.isEmpty ? nil : expected == actual
        }
        init(_ title: String, _ expected: String?, _ actual: String) {
            id = title
            self.expected = expected ?? ""
            self.actual = actual
        }
    }

    func compare(to value: BrowserEnvironment) -> [Row] {
        func permission(_ key: String, _ expected: BrowserEnvironment.Permission?, _ actual: String?) -> Row {
            let labels = ["granted": "已允许", "denied": "已阻止", "prompt": "询问"]
            return Row(key, expected.map { $0 == .block ? "已阻止" : "询问" }, actual.flatMap { labels[$0] } ?? "")
        }
        func scale(_ value: Double) -> String { String(format: "%.3g×", value) }
        return [
            Row("语言", value.language, language),
            Row("时区", value.timeZone, zone),
            Row("窗口", BrowserEnvironment.normalizedSize(value.window), window),
            Row("视口", BrowserEnvironment.normalizedSize(value.viewport), viewport),
            Row("设备像素比", value.pixelRatio.map(scale), scale(ratio)),
            Row("网页配色", value.scheme.map { $0 == .dark ? "深色" : "浅色" }, dark ? "深色" : "浅色"),
            Row("网页动画", value.motion.map { $0 == .reduced ? "减少动画" : "正常动画" }, reduced ? "减少动画" : "正常动画"),
            permission("网站定位", value.location, location),
            permission("摄像头", value.camera, camera),
            permission("麦克风", value.microphone, microphone)
        ]
    }
}
