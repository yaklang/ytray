import Foundation

extension InstanceStore {
    var environmentSummaries: [[String: Any]] {
        templates.map { template in
            var item: [String: Any] = [
                "environment_id": template.id.uuidString, "name": template.name,
                "network_from_template": template.network != .choose,
                "randomize": template.randomize == true
            ]
            item["runtime_id"] = template.runtimeID?.uuidString
            return item
        }
    }

    // The caller may choose a runtime or network only if the template leaves it open.
    func automationConfiguration(environmentID: String?, runtimeID: String?, useProxy: Bool,
                                 url: String? = nil) throws -> LaunchSettings {
        var template: IdentityTemplate?
        if let environmentID {
            guard let id = UUID(uuidString: environmentID), let found = templates.first(where: { $0.id == id }) else {
                throw YTrayError.launchFailed("environment_id 无效或模板已移除")
            }
            if let issue = found.missingReference(runtimes: runtimes, proxies: settings.recentProxyPresets) {
                throw YTrayError.launchFailed(issue)
            }
            guard !useProxy || found.network == .choose else {
                throw YTrayError.launchFailed("模板已指定网络，不能再指定 use_proxy")
            }
            template = found
        }
        var selected = template?.runtimeID ?? defaultRuntime?.id
        if let runtimeID {
            guard let id = UUID(uuidString: runtimeID), runtimes.contains(where: { $0.id == id }) else {
                throw YTrayError.launchFailed("runtime_id 无效或浏览器已移除")
            }
            guard template?.runtimeID == nil || template?.runtimeID == id else {
                throw YTrayError.launchFailed("runtime_id 与模板指定的浏览器不一致")
            }
            selected = id
        }
        guard let selected else { throw YTrayError.launchFailed("没有找到可启动的浏览器") }
        let requestedURL = url ?? template.flatMap { $0.homeURL.isEmpty ? nil : $0.homeURL }
        if let requestedURL, !MCPServer.isAllowedStartURL(requestedURL) { throw YTrayError.invalidURL(requestedURL) }
        guard var configuration = quickLaunchConfiguration(usePresetProxy: useProxy) else {
            throw YTrayError.launchFailed(errorMessage ?? "预设代理不可用")
        }
        if let template, template.network == .saved {
            guard let proxy = settings.recentProxyPresets.first(where: { $0.id == template.proxyID }) else {
                throw YTrayError.launchFailed("原代理已移除")
            }
            _ = try HTTPProxyAddress.split(proxy.server)
            configuration.applyProxy(proxy)
        }
        configuration.defaultRuntimeID = selected
        if let requestedURL { configuration.homeURL = requestedURL }
        template?.apply(to: &configuration)
        return configuration
    }
}
