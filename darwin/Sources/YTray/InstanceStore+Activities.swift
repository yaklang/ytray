import Foundation

extension InstanceStore {
    func recentBrowserSessions(at date: Date = Date()) -> [BrowserActivitySession] {
        let running = runningInstances
        return sessions.values.filter { session in
            date.timeIntervalSince(session.timestamp) < 60 && running.contains {
                $0.id == session.instanceID && $0.startedAt <= session.timestamp
            }
        }.sorted { $0.timestamp > $1.timestamp }
    }

    func recordBrowserActivity(instanceID: UUID?, clientID: UUID, clientName: String, action: String, succeeded: Bool) {
        let instance = runningInstances.first { $0.id == instanceID }
        var entry = IdentityActivity(instanceID: instance?.id, badge: instance?.dockBadge ?? "", action: action,
                                     source: .mcp, category: .browser, succeeded: succeeded, clientID: clientID, clientName: clientName)
        sessions = Dictionary(uniqueKeysWithValues: recentBrowserSessions(at: entry.timestamp).map { ($0.id, $0) })
        if let instance {
            let key = BrowserActivitySession.Key(instanceID: instance.id, clientID: clientID)
            entry.step = (sessions[key]?.step ?? 0) + 1
            sessions[key] = BrowserActivitySession(id: key, clientName: clientName, action: action,
                                                   timestamp: entry.timestamp, step: entry.step)
        }
        publish(entry)
        save(deferred: true)
    }

    func recordIdentityTool(instanceID: UUID?, name: String, succeeded: Bool) {
        let instance = instances.first { $0.id == instanceID }
        let category: ActivityCategory
        switch name {
        case "open_browser_instance": category = .launch
        case "stop_browser_instance": category = .sleep
        default: category = .other
        }
        publish(IdentityActivity(instanceID: instance?.id, badge: instance?.dockBadge ?? "",
                                 action: MCPToolTitles.title(name), source: .mcp, category: category, succeeded: succeeded))
        save(deferred: true)
    }

    func recordProxyCheck(_ success: Bool) {
        publish(IdentityActivity(instanceID: nil, badge: "", action: success ? "代理检测成功" : "代理检测失败",
                                 category: .network, succeeded: success))
        save(deferred: true)
    }

    func record(_ action: String, for instance: BrowserInstance, category: ActivityCategory = .other,
                        source: ActivitySource = .user) {
        publish(IdentityActivity(instanceID: instance.id, badge: instance.dockBadge ?? "–", action: action,
                                 source: source, category: category))
    }

    private func publish(_ event: IdentityActivity) {
        activities.insert(event, at: 0)
        if activities.count > 500 { activities.removeLast() }
    }
}
