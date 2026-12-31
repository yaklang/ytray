import XCTest
@testable import YTray

final class BrowserEnvironmentTests: XCTestCase {
    func testPairedPoolsResolveOnceAndSurviveRestart() throws {
        var template = IdentityTemplate(name: "伦敦", randomize: true)
        template.regionPool = ["Europe/London"]
        template.windowPool = ["1440×900"]
        template.environment = BrowserEnvironment(pixelRatio: 1.25, scheme: .dark, motion: .reduced, camera: .block)
        XCTAssertNil(template.environmentIssue)
        let saved = try JSONDecoder().decode(IdentityTemplate.self, from: JSONEncoder().encode(template))
        XCTAssertEqual(template, saved)
        var settings = LaunchSettings()
        saved.apply(to: &settings)
        let env = try XCTUnwrap(settings.environment)
        XCTAssertEqual(env.templateID, saved.id)
        XCTAssertTrue(env.sampled)
        XCTAssertEqual(env.language, "en-GB")
        XCTAssertEqual(env.timeZone, "Europe/London")
        XCTAssertEqual(env.window, "1440×900")
        XCTAssertEqual(env.viewport, "1360×780")
        XCTAssertEqual(env.camera, .block)
        template.regionPool = ["Asia/Shanghai"]
        let snapshot = try JSONDecoder().decode(LaunchSettings.self, from: JSONEncoder().encode(settings))
        XCTAssertEqual(snapshot.environment, env)
        XCTAssertEqual(snapshot.additionalFlags, "--lang=en-GB\n--window-size=1440,900")
        XCTAssertEqual(template.resolvedEnvironment().timeZone, "Asia/Shanghai")
    }

    func testCustomDimensionsAndInvalidInput() {
        var value = BrowserEnvironment(language: "zh-Hant-HK", timeZone: "Asia/Hong_Kong", window: "1440 x 900",
                                       viewport: "1200,680", pixelRatio: 1.5)
        XCTAssertNil(value.issue)
        XCTAssertEqual(BrowserEnvironment.normalizedSize(value.window), "1440×900")
        XCTAssertEqual(BrowserEnvironment.normalizedSize(value.viewport), "1200×680")
        for invalid in ["239×768", "1280", "2000×", "400×8193", "0×0", "-200×300"] {
            XCTAssertNil(BrowserEnvironment.size(invalid))
        }
        value.timeZone = "Nowhere/Invalid"
        XCTAssertNotNil(value.issue)
        value.timeZone = "UTC"
        value.language = "en-US\n--new-window"
        XCTAssertNotNil(value.issue)
        value.language = "en-US"
        value.pixelRatio = 0.5
        XCTAssertNotNil(value.issue)
        var template = IdentityTemplate(name: "无候选", randomize: true)
        template.regionPool = []
        template.windowPool = ["1280×800"]
        XCTAssertNotNil(template.environmentIssue)
        template.regionPool = ["Asia/Shanghai"]
        template.windowPool = []
        XCTAssertNotNil(template.environmentIssue)
    }

    func testProfileMergesLanguageCookiesAndPermissionsWithoutReplacingExistingKeys() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let directory = root.appendingPathComponent("Default")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let file = directory.appendingPathComponent("Preferences")
        let existing = #"{"extensions":{"pinned_extensions":["aaa"]},"profile":{"default_content_setting_values":{"notifications":2}}}"#
        try Data(existing.utf8).write(to: file)
        let env = BrowserEnvironment(language: "fr-FR", timeZone: "Europe/Paris", webRTC: .publicOnly,
                                     blockThirdPartyCookies: true, location: .ask, camera: .block, microphone: .block)
        try env.prepareProfile(root)
        let prefs = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual((prefs["intl"] as? [String: String])?["accept_languages"], "fr-FR,fr")
        XCTAssertEqual((prefs["extensions"] as? [String: [String]])?["pinned_extensions"], ["aaa"])
        XCTAssertEqual((prefs["webrtc"] as? [String: String])?["ip_handling_policy"], "default_public_interface_only")
        XCTAssertEqual((prefs["session"] as? [String: Int])?["restore_on_startup"], 5)
        let profile = try XCTUnwrap(prefs["profile"] as? [String: Any])
        XCTAssertEqual(profile["cookie_controls_mode"] as? Int, 1)
        let permissions = try XCTUnwrap(profile["default_content_setting_values"] as? [String: Int])
        XCTAssertEqual(permissions, ["notifications": 2, "geolocation": 3, "media_stream_camera": 2, "media_stream_mic": 2])
        try Data("invalid".utf8).write(to: file)
        XCTAssertThrowsError(try env.prepareProfile(root))
        XCTAssertEqual(try Data(contentsOf: file), Data("invalid".utf8))
    }

    func testCommandsAndReadbackComparison() throws {
        XCTAssertTrue(BrowserEnvironment().pageCommands.isEmpty)
        let env = BrowserEnvironment(language: "ja-JP", timeZone: "Asia/Tokyo", window: "1440×900", viewport: "960×640",
                                     pixelRatio: 1.25, scheme: .dark, motion: .reduced, camera: .block)
        let commands = env.pageCommands
        XCTAssertEqual(commands.map(\.method), ["Emulation.setTimezoneOverride", "Emulation.setDeviceMetricsOverride", "Emulation.setEmulatedMedia"])
        XCTAssertEqual(commands[1].params["width"] as? Int, 960)
        XCTAssertEqual(commands[1].params["deviceScaleFactor"] as? Double, 1.25)
        XCTAssertEqual((commands[2].params["features"] as? [[String: String]])?.count, 2)
        let observed = ObservedEnvironment(host: "localhost", language: "ja-JP", zone: "Asia/Tokyo", window: "1440×900",
                                           viewport: "960×640", ratio: 1.25, dark: false, reduced: true,
                                           location: nil, camera: "denied", microphone: "prompt")
        let rows = observed.compare(to: env)
        XCTAssertEqual(rows.filter { $0.matches == false }.map(\.id), ["网页配色"])
        XCTAssertEqual(rows.filter { $0.matches == nil }.map(\.id), ["网站定位", "麦克风"])
    }

    func testNavigationWaitsForEnvironmentIncludingRestore() throws {
        var settings = LaunchSettings()
        settings.homeURL = "https://example.test/"
        settings.environment = BrowserEnvironment(timeZone: "UTC", webRTC: .publicOnly)
        let args = try BrowserLauncher.buildArguments(mode: .quick, settings: settings, profilePath: "/tmp/ytray",
                                                       debugPort: 9223, plugins: [], restoreLastSession: true)
        XCTAssertEqual(args.last, "about:blank")
        XCTAssertFalse(args.contains("--restore-last-session"))
        XCTAssertFalse(args.contains(settings.homeURL))
        XCTAssertTrue(args.contains("--webrtc-ip-handling-policy=default_public_interface_only"))
        XCTAssertFalse(args.contains("--disable-webrtc"))
    }
}
