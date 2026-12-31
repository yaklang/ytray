import Foundation

extension InstanceStore {
    func updatePresetProxyScheme(_ value: ProxyScheme) {
        settings.presetProxyScheme = value
        syncPresetProxyServer()
    }

    func updatePresetProxyHost(_ value: String) {
        settings.presetProxyHost = value
        syncPresetProxyServer()
    }

    func updatePresetProxyPort(_ value: Int) {
        settings.presetProxyPort = value
        syncPresetProxyServer()
    }

    func updatePresetProxyUsername(_ value: String) {
        settings.presetProxyUsername = value
        resetProxyCheck()
        save()
    }

    func updatePresetProxyPassword(_ value: String) {
        settings.presetProxyPassword = value
        resetProxyCheck()
        save()
    }

    func updatePresetProxyRemark(_ value: String) {
        settings.presetProxyRemark = value
        save()
    }

    var currentProxyPreset: ProxyPreset? {
        settings.recentProxyPresets.first {
            $0.server == settings.presetProxyServer && $0.username == settings.presetProxyUsername &&
            $0.password == settings.presetProxyPassword
        }
    }

    func proxyReport(for snapshot: LaunchSettings) -> ProxyCheckReport? {
        guard !snapshot.proxyServer.isEmpty else { return nil }
        let preset = settings.recentProxyPresets.first {
            $0.server == snapshot.proxyServer && $0.username == snapshot.proxyUsername && $0.password == snapshot.proxyPassword
        }
        if let preset { return proxyReports[preset.id] }
        guard snapshot.proxyServer == settings.presetProxyServer, snapshot.proxyUsername == settings.presetProxyUsername,
              snapshot.proxyPassword == settings.presetProxyPassword else { return nil }
        return proxyCheckReport
    }

    func cacheProxyReport(_ report: ProxyCheckReport, for preset: ProxyPreset, target: String) {
        guard target == settings.presetProxyCheckTarget, settings.recentProxyPresets.contains(where: {
            $0.id == preset.id && $0.server == preset.server && $0.username == preset.username && $0.password == preset.password
        }) else { return }
        proxyReports[preset.id] = report
        if currentProxyPreset?.id == preset.id { applyProxyReport(report) }
    }

    private func applyProxyReport(_ report: ProxyCheckReport) {
        proxyCheckReport = report
        proxyCheckPhase = report.isSuccess ? .success : .failure
        proxyCheckMessage = report.message
    }

    func setNewIdentityNetwork(_ mode: IdentityNetwork, proxyID: UUID? = nil) {
        if mode == .proxy {
            guard let proxy = settings.recentProxyPresets.first(where: { $0.id == proxyID }) else {
                errorMessage = "请选择已保存的代理。"
                return
            }
            do { _ = try HTTPProxyAddress.split(proxy.server) }
            catch { report(error); return }
        }
        settings.newIdentityProxyID = mode == .proxy ? proxyID : nil
        settings.newIdentityNetwork = mode
        saveSettings()
    }

    func launchWithProxy(_ id: UUID) {
        guard let proxy = settings.recentProxyPresets.first(where: { $0.id == id }) else {
            errorMessage = "代理已移除，请重新选择。"
            return
        }
        var configuration = settings
        configuration.applyProxy(proxy)
        launch(mode: .quick, customSettings: configuration, launchUsesProxy: true)
    }

    func removeProxyPreset(_ id: UUID) {
        if settings.newIdentityProxyID == id {
            settings.newIdentityProxyID = nil
            settings.newIdentityNetwork = .ask
        }
        if currentProxyPreset?.id == id {
            resetProxyCheck()
            settings.presetProxyServer = ""
            settings.presetProxyHost = ""
            settings.presetProxyRemark = ""
            settings.presetProxyUsername = ""
            settings.presetProxyPassword = ""
        }
        proxyReports.removeValue(forKey: id)
        settings.recentProxyPresets.removeAll { $0.id == id }
        save()
    }

    func updatePresetProxyCheckTarget(_ value: String) {
        if value != settings.presetProxyCheckTarget { proxyReports.removeAll() }
        settings.presetProxyCheckTarget = value
        resetProxyCheck()
        save()
    }

    func hasDuplicateProxy(_ proxy: ProxyPreset) -> Bool {
        settings.recentProxyPresets.contains {
            $0.id != proxy.id && $0.server.caseInsensitiveCompare(proxy.server) == .orderedSame && $0.username == proxy.username
        }
    }

    func saveProxyPreset(_ preset: ProxyPreset, target: String) {
        var saved = preset
        saved.saved = true
        let index = settings.recentProxyPresets.firstIndex { $0.id == saved.id }
        let wasCurrent = index.map { settings.recentProxyPresets[$0] }.map {
            $0.server == settings.presetProxyServer && $0.username == settings.presetProxyUsername
        } ?? false
        if let index {
            let old = settings.recentProxyPresets[index]
            if old.server != saved.server || old.username != saved.username || old.password != saved.password {
                proxyReports.removeValue(forKey: saved.id)
            }
            settings.recentProxyPresets[index] = saved
        }
        else { settings.recentProxyPresets.insert(saved, at: 0) }
        if target != settings.presetProxyCheckTarget {
            settings.presetProxyCheckTarget = target
            proxyReports.removeAll()
            resetProxyCheck()
        }
        if wasCurrent { selectProxyPreset(saved) }
        else { save() }
    }

    func selectProxyPreset(_ preset: ProxyPreset) {
        let endpoint: ProxyEndpoint
        do { endpoint = try HTTPProxyAddress.split(preset.server) }
        catch { report(error); return }
        settings.presetProxyServer = endpoint.server
        settings.presetProxyScheme = endpoint.scheme
        settings.presetProxyHost = endpoint.host
        settings.presetProxyPort = endpoint.port
        settings.presetProxyUsername = preset.username
        settings.presetProxyPassword = preset.password
        settings.presetProxyRemark = preset.remark
        resetProxyCheck()
        if let report = proxyReports[preset.id] { applyProxyReport(report) }
        save()
    }

    @discardableResult
    func rememberPresetProxy() -> String? {
        do {
            let normalized = try HTTPProxyAddress.build(
                scheme: settings.presetProxyScheme,
                host: settings.presetProxyHost,
                port: settings.presetProxyPort
            )
            let remark = settings.presetProxyRemark.trimmingCharacters(in: .whitespacesAndNewlines)
            let username = settings.presetProxyUsername.trimmingCharacters(in: .whitespacesAndNewlines)
            let password = settings.presetProxyPassword
            settings.presetProxyServer = normalized
            settings.presetProxyHost = try HTTPProxyAddress.split(normalized).host
            settings.presetProxyUsername = username
            settings.presetProxyRemark = remark
            settings.rememberProxy(
                ProxyPreset(server: normalized, remark: remark, username: username, password: password),
                templates: templates, pending: instances.compactMap(\.pendingProxyID) + instances.compactMap { $0.settingsSnapshot?.proxyPresetID }
            )
            let activeIDs = Set(settings.recentProxyPresets.map(\.id))
            proxyReports = proxyReports.filter { activeIDs.contains($0.key) }
            if let current = currentProxyPreset { proxyReports[current.id] = proxyCheckReport }
            save()
            return normalized
        } catch {
            report(error)
            return nil
        }
    }

    func checkPresetProxy() {
        guard proxyCheckPhase != .checking else { return }
        let endpoint: ProxyEndpoint
        do {
            let server = try HTTPProxyAddress.build(
                scheme: settings.presetProxyScheme,
                host: settings.presetProxyHost,
                port: settings.presetProxyPort
            )
            endpoint = try HTTPProxyAddress.split(server)
        } catch {
            proxyCheckPhase = .failure
            proxyCheckMessage = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
            return
        }
        let token = UUID()
        proxyCheckToken = token
        proxyCheckPhase = .checking
        proxyCheckMessage = "检测中 · 最多 10 秒"
        proxyCheckReport = nil
        let username = settings.presetProxyUsername.trimmingCharacters(in: .whitespacesAndNewlines)
        let password = settings.presetProxyPassword
        let customTarget = settings.presetProxyCheckTarget
        if !customTarget.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            let normalized: URL
            do { normalized = try ProxyConnectivityChecker.normalizeTarget(customTarget) }
            catch {
                proxyCheckPhase = .failure
                proxyCheckMessage = error.localizedDescription
                return
            }
            if normalized.absoluteString != customTarget { proxyReports.removeAll() }
            settings.presetProxyCheckTarget = normalized.absoluteString
            save()
        }
        Task { [weak self] in
            let report = await ProxyConnectivityChecker.checkDefaultTargets(
                endpoint: endpoint,
                username: username,
                password: password,
                customTarget: customTarget,
                timeout: ProxyConnectivityChecker.defaultTimeout
            )
            guard let self, self.proxyCheckToken == token else { return }
            self.recordProxyCheck(report.isSuccess)
            self.applyProxyReport(report)
            if let current = self.currentProxyPreset { self.proxyReports[current.id] = report }
        }
    }

    private func syncPresetProxyServer() {
        resetProxyCheck()
        do {
            settings.presetProxyServer = try HTTPProxyAddress.build(
                scheme: settings.presetProxyScheme,
                host: settings.presetProxyHost,
                port: settings.presetProxyPort
            )
            save(deferred: true)
        } catch {
            proxyCheckPhase = .failure
            proxyCheckMessage = error.localizedDescription
        }
    }

    private func resetProxyCheck() {
        proxyCheckToken = nil
        proxyCheckPhase = .idle
        proxyCheckMessage = ""
        proxyCheckReport = nil
    }
}
