import Foundation

/// The serial queue owns the latest value snapshot. Explicit saves and shutdown
/// drain it synchronously, including any earlier write already in progress.
final class StateWriter {
    private let queue = DispatchQueue(label: "YTray.persistence", qos: .utility)
    private var pending: (PersistedState, URL)?
    private var scheduled = false

    func submit(_ state: PersistedState, to url: URL, deferred: Bool) {
        if deferred {
            queue.async { [self] in
                pending = (state, url)
                guard !scheduled else { return }
                scheduled = true
                queue.asyncAfter(deadline: .now() + .milliseconds(450)) { [self] in
                    scheduled = false
                    drain()
                }
            }
        } else {
            queue.sync {
                pending = (state, url)
                drain()
            }
        }
    }

    func flush() { queue.sync { drain() } }

    private func drain() {
        guard let (state, stateURL) = pending else { return }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        do {
            let data = try encoder.encode(state)
            try data.write(to: stateURL, options: .atomic)
            try FileManager.default.setAttributes(
                [.posixPermissions: NSNumber(value: Int16(0o600))],
                ofItemAtPath: stateURL.path
            )
            pending = nil
        } catch {
            DiagnosticLog.error("state.save", error)
        }
    }
}
