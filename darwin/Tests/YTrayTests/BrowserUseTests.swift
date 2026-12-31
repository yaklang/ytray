import Foundation
import XCTest
@testable import YTray

@MainActor
final class BrowserUseTests: XCTestCase {
    private typealias Object = [String: Any]

    func testDraftScopeIsBoundToClient() async throws {
        let client = BrowserUse.Client()
        var open: Object = ["new_draft": true]
        XCTAssertThrowsError(try BrowserUse.Client(persistent: false).protectDraft("open", &open, supported: true))
        open["new_draft"] = true
        try client.protectDraft("open", &open, supported: true)
        XCTAssertNil(open["new_draft"])
        var click: Object = ["draft_only": false]
        try BrowserUse.Client().protectDraft("click", &click, supported: false)
        XCTAssertEqual(click["draft_only"] as? Bool, false)
        try client.protectDraft("click", &click, supported: true)
        XCTAssertEqual(click["draft_only"] as? Bool, true)
        var view: Object = ["detail": "editor"]
        var write: Object = [:]
        try client.protectDraft("observe", &view, supported: true)
        try client.protectDraft("type", &write, supported: true)
        XCTAssertNotNil(write["draft_scope"])
        XCTAssertEqual(write["draft_scope"] as? String, view["draft_scope"] as? String)
        XCTAssertThrowsError(try client.protectDraft("fill", &write, supported: true))
        XCTAssertThrowsError(try client.protectDraft("type", &write, supported: false))
    }

    private func connect(_ browser: BrowserUse, instance: UUID, hello: Object) throws -> (FileHandle, String) {
        var fds: [Int32] = [-1, -1]
        guard socketpair(AF_UNIX, SOCK_STREAM, 0, &fds) == 0 else { throw CocoaError(.fileReadUnknown) }
        let peer = FileHandle(fileDescriptor: fds[1], closeOnDealloc: true)
        var timeout = timeval(tv_sec: 3, tv_usec: 0)
        setsockopt(fds[1], SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout.size(ofValue: timeout)))
        browser.accept(hello, instance: instance, socket: FileHandle(fileDescriptor: fds[0], closeOnDealloc: true))
        let ready = try BrowserEngineNativeHost.readFrame(peer)
        XCTAssertEqual(ready["type"] as? String, "ready")
        return (peer, try XCTUnwrap(ready["page_id"] as? String))
    }

    private func share(_ browser: BrowserUse, instance: UUID = UUID(), files: Bool = false) throws -> (FileHandle, String) {
        try connect(browser, instance: instance, hello: [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "title": "Editor", "file_transfer": files, "append_input": files,
        ])
    }

    private func respond(_ peer: FileHandle, method: String, result: (Object) -> Object) async throws {
        let request = try await Task.detached { try BrowserEngineNativeHost.readFrame(peer, limit: 256 * 1024) }.value
        XCTAssertEqual(request["method"] as? String, method)
        let params = try XCTUnwrap(request["params"] as? Object)
        let id = try XCTUnwrap(request["id"] as? String)
        try BrowserEngineNativeHost.writeFrame(["type": "response", "id": id, "result": result(params)], to: peer)
    }

    func testInstanceChannelsKeepPageRepliesAndRevocationSeparate() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let instance = UUID()
        let (socket, _) = try connect(browser, instance: instance, hello: [
            "type": "instance", "version": 1, "page_channels": true, "managed_ticket": "local",
        ])
        let a = String(repeating: "a", count: 32)
        let b = String(repeating: "b", count: 32)
        func exchange(_ message: Object) async throws -> Object {
            try BrowserEngineNativeHost.writeFrame(message, to: socket)
            return try await Task.detached { try BrowserEngineNativeHost.readFrame(socket) }.value
        }
        var share: Object = [
            "channel": a, "type": "share", "instance_id": instance.uuidString, "managed_ticket": "wrong",
            "version": 1, "url": "https://example.test/first", "verification_handoff": true, "action_evidence": true,
        ]
        let denied = try await exchange(share)
        XCTAssertEqual(denied["type"] as? String, "rejected")
        share["managed_ticket"] = "local"
        let first = try await exchange(share)
        XCTAssertEqual(first["channel"] as? String, a)
        share["channel"] = b
        let second = try await exchange(share)
        let pageID = try XCTUnwrap(second["page_id"] as? String)
        XCTAssertNotEqual(pageID, first["page_id"] as? String)
        let closed = try await exchange(["channel": a, "type": "close"])
        XCTAssertEqual(closed["type"] as? String, "closed")
        let read = Task { try await browser.call("browser_observe", arguments: ["page_id": pageID]) }
        let request = try await Task.detached { try BrowserEngineNativeHost.readFrame(socket) }.value
        XCTAssertEqual(request["channel"] as? String, b)
        let id = try XCTUnwrap(request["id"] as? String)
        try BrowserEngineNativeHost.writeFrame(["channel": a, "type": "response", "id": id, "result": ["text": "wrong"]], to: socket)
        var reply = try XCTUnwrap(request["params"] as? Object)
        reply["text"] = "right"
        try BrowserEngineNativeHost.writeFrame(["channel": b, "type": "response", "id": id, "result": reply], to: socket)
        let result = try await read.value
        XCTAssertEqual(result["text"] as? String, "right")

        // A full shutdown closes the stream directly. Sending a per-page
        // "closed" here can race a native peer that has already exited.
        browser.close()
        XCTAssertFalse(browser.connected(instance))
        let trailing = try await Task.detached { try socket.read(upToCount: 1) }.value
        XCTAssertTrue(trailing?.isEmpty ?? true)
    }

    func testCancelOnlyTargetsThePendingWaitAndKeepsThePageConnected() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try share(browser)
        let client = BrowserUse.Client()
        let task = Task { try await browser.call("browser_observe", arguments: ["page_id": page, "wait_for": "Later"],
                                                 client: client, request: 12) }
        let request = try await Task.detached { try BrowserEngineNativeHost.readFrame(peer) }.value
        let id = try XCTUnwrap(request["id"] as? String)
        BrowserUse.Client().cancelWait(12)
        client.cancelWait("12")
        client.cancelWait(12)
        let cancel = try BrowserEngineNativeHost.readFrame(peer)
        XCTAssertEqual(cancel["type"] as? String, "cancel_observation")
        XCTAssertEqual(cancel["id"] as? String, id)
        try BrowserEngineNativeHost.writeFrame(["id": id, "type": "response", "error": ["code": "cancelled"]], to: peer)
        let cancelled = try await task.value
        XCTAssertEqual(cancelled["code"] as? String, "cancelled")
        client.cancelWait(12)
        let next = Task { try await browser.call("browser_observe", arguments: ["page_id": page], client: client) }
        try await respond(peer, method: "observe") { $0 }
        let result = try await next.value
        XCTAssertNotNil(result["capture_id"])
    }

    func testTargetedObservationIsExplicitAndBounded() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try connect(browser, instance: UUID(), hello: [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "title": "Editor", "targeted_observation": true,
        ])
        let task = Task { try await browser.call("browser_observe", arguments: ["page_id": page, "query": "Note"]) }
        try await respond(peer, method: "observe") { args in
            XCTAssertEqual(args["query"] as? String, "Note")
            return args.merging(["matched_controls": 1]) { a, _ in a }
        }
        let result = try await task.value
        XCTAssertEqual(result["matched_controls"] as? Int, 1)
        let previous = try XCTUnwrap(result["capture_id"] as? String)
        let explicit = Task { try await browser.call("browser_observe", arguments: [
            "page_id": page, "detail": "interactive", "since_capture": previous,
        ]) }
        try await respond(peer, method: "observe") { args in args.merging(["text": "omitted"]) { a, _ in a } }
        let interactive = try await explicit.value
        XCTAssertNil(interactive["text"])
        for query in [" ", String(repeating: "x", count: 161)] {
            do { _ = try await browser.call("browser_observe", arguments: ["page_id": page, "query": query]); XCTFail("Invalid query") }
            catch MCPToolError.invalidArguments { }
        }
    }

    func testObservationDeltaNeedsTheLastCaptureInThisSession() async {
        let client = BrowserUse.Client()
        let view: Object = ["page_id": "p1", "capture_id": "c1", "text": "old", "nodes": [["label": "ok"]]]
        _ = client.project(view, detail: "full", since: nil)
        let next = view.merging(["capture_id": "c2", "text": "new"]) { _, b in b }
        let delta = client.project(next, detail: "changes", since: "c1")
        XCTAssertEqual(delta["text"] as? String, "new")
        XCTAssertEqual(delta["unchanged"] as? [String], ["nodes"])
        XCTAssertNil(delta["nodes"])
        XCTAssertEqual(client.project(next, detail: "changes", since: "c1")["baseline_reset"] as? Bool, true)
        XCTAssertNil(client.project(view, detail: "summary", since: nil)["nodes"])
        XCTAssertNil(client.project(view, detail: "interactive", since: nil)["text"])
    }

    func testSparseDeltaStaysInDocumentAndProjection() async throws {
        let client = BrowserUse.Client()
        func view(_ id: String, _ page: String = "p", _ doc: String = "d") -> Object {
            let nodes: [Object] = (0..<10).map { ["label": "Same", "context": $0, "node_id": "n\($0)"] }
            return ["capture_id": id, "page_id": page, "frame_id": 0, "document_scope": doc,
                    "url": "https://example.test/", "nodes": nodes]
        }
        _ = client.project(view("a"), detail: "full", since: nil)
        _ = client.project(view("other", "p2"), detail: "full", since: nil)
        var next = view("b")
        var nodes = try XCTUnwrap(next["nodes"] as? [Object])
        nodes.swapAt(0, 1)
        nodes.removeLast()
        next["nodes"] = nodes
        let delta = client.project(next, detail: "delta", since: "a")
        XCTAssertNil(delta["document_scope"])
        XCTAssertNil(delta["nodes"])
        let patch = try XCTUnwrap(delta["node_patch"] as? Object)
        XCTAssertEqual(patch["length"] as? Int, 9)
        XCTAssertEqual(try XCTUnwrap(patch["replace"] as? Object).keys.sorted(), ["0", "1"])
        XCTAssertNotNil(client.project(view("c"), detail: "changes", since: "b")["nodes"])
        next["truncated"] = true
        XCTAssertNotNil(client.project(next, detail: "delta", since: "c")["nodes"])
        let reload = client.project(view("e", "p", "new"), detail: "delta", since: "b")
        XCTAssertEqual(reload["baseline_reset"] as? Bool, true)
        let query = client.project(view("f", "p", "new"), detail: "delta", since: "e", scope: "query:Same")
        XCTAssertEqual(query["baseline_reset"] as? Bool, true)
        for i in 0..<4 { _ = client.project(view("g", "tab\(i)"), detail: "full", since: nil) }
        let expired = client.project(view("h", "p", "new"), detail: "delta", since: "f", scope: "query:Same")
        XCTAssertEqual(expired["baseline_reset"] as? Bool, true)
    }

    func testInlineObservationUsesSamePageAndFreshFrameCapture() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let group = UUID().uuidString.lowercased()
        let (peer, page) = try connect(browser, instance: UUID(), hello: [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "group_id": group, "group_name": "Test",
            "frame_capture": true,
        ])
        let first = Task { try await browser.call("browser_observe", arguments: ["page_id": page, "frame_id": 2]) }
        try await respond(peer, method: "observe") { $0 }
        let initial = try await first.value
        let capture = try XCTUnwrap(initial["capture_id"] as? String)
        XCTAssertEqual(browser.tasks.first?["group_id"] as? String, group)
        let typing = Task {
            try await browser.call("browser_type", arguments: [
                "page_id": page, "node_id": "n1", "capture_id": capture, "text": "70", "wait_for": "70%",
            ])
        }
        try await respond(peer, method: "type") { args in
            XCTAssertNil(args["wait_for"])
            return ["status": "applied", "value_checked": true]
        }
        try await respond(peer, method: "observe") { args in
            XCTAssertEqual(args["frame_id"] as? Int, 2)
            XCTAssertEqual(args["wait_for"] as? String, "70%")
            return args.merging(["text": "70%"]) { a, _ in a }
        }
        let result = try await typing.value
        let view = try XCTUnwrap(result["observation"] as? Object)
        XCTAssertNotNil(result["action_id"])
        XCTAssertEqual(view["page_id"] as? String, page)
        XCTAssertEqual(view["text"] as? String, "70%")
        XCTAssertNotEqual(view["capture_id"] as? String, capture)
    }

    func testFillChecksCaptureAndReturnsPartialReceipt() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try connect(browser, instance: UUID(), hello: [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "form_fill": true,
        ])
        let observe = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let view = try await observe.value
        let capture = try XCTUnwrap(view["capture_id"] as? String)
        let first = ["node_id": "n1", "text": "A"], second = ["node_id": "n2", "text": "B"]
        let args: Object = ["page_id": page, "capture_id": capture, "fields": [first, second]]
        for bad in [args.merging(["fields": [first, first]]) { _, b in b },
                    args.merging(["capture_id": "old"]) { _, b in b }] {
            do { _ = try await browser.call("browser_fill", arguments: bad); XCTFail("Invalid batch") }
            catch MCPToolError.invalidArguments { }
        }
        let task = Task { try await browser.call("browser_fill", arguments: args) }
        try await respond(peer, method: "fill") { params in
            XCTAssertEqual(params["fields"] as? [[String: String]], [first, second])
            return ["status": "partial", "checked_nodes": ["n1"], "stopped_at": "n2", "automatic_replay_allowed": false]
        }
        try await respond(peer, method: "observe") { $0 }
        let result = try await task.value
        XCTAssertEqual(result["checked_nodes"] as? [String], ["n1"])
        XCTAssertEqual(result["automatic_replay_allowed"] as? Bool, false)
        XCTAssertNotNil(result["action_id"])
        let next = try XCTUnwrap((result["observation"] as? Object)?["capture_id"] as? String)
        XCTAssertNotEqual(next, capture)

        // A final readback may invalidate an earlier field after all edits completed.
        let updated = args.merging(["capture_id": next]) { _, b in b }
        let linked = Task { try await browser.call("browser_fill", arguments: updated) }
        try await respond(peer, method: "fill") { _ in
            ["status": "partial", "value_checked": false, "checked_nodes": ["n2"],
             "unconfirmed_nodes": ["n1"], "automatic_replay_allowed": false]
        }
        try await respond(peer, method: "observe") { $0 }
        let final = try await linked.value
        XCTAssertEqual(final["status"] as? String, "partial")
        XCTAssertEqual(final["value_checked"] as? Bool, false)
        XCTAssertEqual(final["checked_nodes"] as? [String], ["n2"])
        XCTAssertEqual(final["unconfirmed_nodes"] as? [String], ["n1"])
        XCTAssertNil(final["stopped_at"])
    }

    func testGroupResumeAndLinkedPageReadback() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let instance = UUID(), group = UUID().uuidString.lowercased()
        let hello: Object = [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "group_id": group, "group_name": "Test",
        ]
        let (peer, page) = try connect(browser, instance: instance, hello: hello)
        let first = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let view = try await first.value
        let capture = try XCTUnwrap(view["capture_id"] as? String)
        let save = Task { try await browser.call("browser_click", arguments: [
            "page_id": page, "capture_id": capture, "node_id": "n2", "observe_after": false,
        ]) }
        try await respond(peer, method: "click") { _ in ["status": "dispatched"] }
        let saved = try await save.value
        let savedID = try XCTUnwrap(saved["action_id"] as? String)
        for valid in [false, true] {
            let click = Task { try await browser.call("browser_click", arguments: [
                "page_id": page, "capture_id": capture, "node_id": "n1",
            ]) }
            let request = try await Task.detached { try BrowserEngineNativeHost.readFrame(peer) }.value
            let action = try XCTUnwrap((request["params"] as? Object)?["action_id"] as? String)
            var target = hello
            target["opener_action_id"] = valid ? action : "unrelated"
            let (linked, opened) = try connect(browser, instance: instance, hello: target)
            try BrowserEngineNativeHost.writeFrame(["type": "response", "id": try XCTUnwrap(request["id"]),
                "result": ["status": "dispatched", "opened_page_id": opened]], to: peer)
            if valid { try await respond(linked, method: "observe") { $0 } }
            let result = try await click.value
            XCTAssertEqual(result["page_id"] as? String, page)
            if valid {
                XCTAssertEqual((result["observation"] as? Object)?["page_id"] as? String, opened)
                let verify = Task { try await browser.call("browser_verify_action", arguments: [
                    "action_id": savedID, "readback_action_id": action, "expected_text": "Receipt",
                ]) }
                try await respond(linked, method: "verify") { params in
                    XCTAssertEqual(params["opened_page"] as? Bool, true)
                    return ["status": "verified"]
                }
                let checked = try await verify.value
                XCTAssertEqual(checked["readback_page_id"] as? String, opened)
            } else {
                XCTAssertEqual(result["observation_error"] as? String, "target_unavailable")
                XCTAssertNil(result["observation"])
            }
            let shared = try await browser.call("browser_list_pages", arguments: [:])
            XCTAssertTrue((shared["hint"] as? String)?.contains("Only shared tabs") == true)
            let list = try await browser.call("browser_list_pages", arguments: ["group_id": group])
            XCTAssertNil(list["hint"])
            let info = (list["pages"] as? [Object])?.first { $0["page_id"] as? String == page }
            let last = try XCTUnwrap(info?["last_action"] as? Object)
            XCTAssertEqual(last["action_id"] as? String, action)
            XCTAssertEqual(last["automatic_replay_allowed"] as? Bool, false)
        }
    }

    func testHandoffChecksVerificationAndInvalidatesOldCapture() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try share(browser)
        let observing = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let observed = try await observing.value
        let capture = try XCTUnwrap(observed["capture_id"] as? String)
        try await browser.control("pause_browser_task", request: ["pageId": page])
        let click = ["page_id": page, "capture_id": capture, "node_id": "n1"]
        let paused = try await browser.call("browser_click", arguments: click)
        let handoff = try XCTUnwrap(paused["handoff_id"] as? String)
        let first = Task { try await browser.control("resume_browser_handoff", request: ["id": handoff]) }
        try await respond(peer, method: "check_verification") { _ in ["verification_required": "slider"] }
        do { try await first.value; XCTFail("Resumed before verification") } catch is MCPToolError {}
        XCTAssertEqual(browser.tasks.first?["state"] as? String, "waiting_for_user")
        let second = Task { try await browser.control("resume_browser_handoff", request: ["id": handoff]) }
        try await respond(peer, method: "check_verification") { _ in [:] }
        try await second.value
        let resumed = try await browser.call("browser_wait_handoff", arguments: ["handoff_id": handoff])
        XCTAssertEqual(resumed["status"] as? String, "resumed")
        do {
            _ = try await browser.call("browser_click", arguments: click)
            XCTFail("Old capture reused after resume")
        } catch MCPToolError.invalidArguments {}
    }

    func testStopIsScopedAndDisconnectReleasesPendingCall() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (first, page) = try share(browser)
        defer { try? first.close() }
        let (second, other) = try share(browser)
        let paused = try await browser.call("browser_request_handoff", arguments: ["page_id": page, "reason": "manual"])
        let handoff = try XCTUnwrap(paused["handoff_id"] as? String)
        try await browser.control("stop_browser_task", request: ["pageId": page])
        let result = try await browser.call("browser_wait_handoff", arguments: ["handoff_id": handoff])
        XCTAssertEqual(result["status"] as? String, "stopped")
        let observing = Task { try await browser.call("browser_observe", arguments: ["page_id": other]) }
        _ = try await Task.detached { try BrowserEngineNativeHost.readFrame(second) }.value
        try second.close()
        do { _ = try await observing.value; XCTFail("Disconnected page returned") } catch is MCPToolError {}
        XCTAssertEqual(browser.tasks.count, 1)
        XCTAssertEqual(browser.tasks.first?["state"] as? String, "stopped")
    }

    func testAutomaticGroupUsesOnlyTheSite() {
        let editor = BrowserUse.automaticGroup("https://editor.csdn.net/md?draft=1")
        XCTAssertEqual(editor.title, "YTray · editor.csdn.net")
        XCTAssertEqual(editor.site, BrowserUse.automaticGroup("https://editor.csdn.net/content").site)
        let other = BrowserUse.automaticGroup("https://mp.toutiao.com/")
        XCTAssertEqual(other.title, "YTray · mp.toutiao.com")
        XCTAssertNotEqual(editor.site, other.site)
        XCTAssertEqual(BrowserUse.automaticGroup("https://notcsdn.net/path?draft=1").title, "YTray · notcsdn.net")
    }

    func testUnverifiedClickIsAnErrorInBothTheToolResultAndActivity() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        addTeardownBlock { try FileManager.default.removeItem(at: directory) }
        let store = InstanceStore(applicationDirectory: directory, discoverSystemBrowsers: false, monitorProcesses: false)
        let router = YTrayMCPRouter(store: store)
        defer {
            router.browserUse.close()
            store.flushState()
        }
        let (peer, page) = try share(router.browserUse)
        let observe = Task { try await router.browserUse.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let observation = try await observe.value
        let capture = try XCTUnwrap(observation["capture_id"] as? String)
        let args = ["page_id": page, "capture_id": capture, "node_id": "save"]
        let rpc: Object = ["jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": ["name": "browser_click", "arguments": args] as Object]
        let body = try JSONSerialization.data(withJSONObject: rpc)
        let click = Task { await router.handle(body: body) }
        try await respond(peer, method: "click") { _ in ["status": "unverified"] }
        let response = await click.value
        let payload = try XCTUnwrap(JSONSerialization.jsonObject(with: response.body) as? Object)
        let result = try XCTUnwrap(payload["result"] as? Object)
        XCTAssertEqual((result["structuredContent"] as? Object)?["code"] as? String, "verification_unconfirmed")
        XCTAssertEqual(result["isError"] as? Bool, true)
        XCTAssertEqual(store.activities.first?.succeeded, false)
    }

    func testSplitFrameAndUnknownWriteNeedFreshSameSiteReadback() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let instance = UUID()
        let (channel, _) = try connect(browser, instance: instance, hello: ["type": "instance", "version": 1])
        let (peer, page) = try share(browser, instance: instance)
        let observing = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let observed = try await observing.value
        let capture = try XCTUnwrap(observed["capture_id"] as? String)
        let click = ["page_id": page, "capture_id": capture, "node_id": "save"]
        let saving = Task { try await browser.call("browser_click", arguments: click) }
        let request = try await Task.detached { try BrowserEngineNativeHost.readFrame(peer) }.value
        let body = try JSONSerialization.data(withJSONObject: [
            "type": "response", "id": try XCTUnwrap(request["id"] as? String), "error": ["code": "action_unconfirmed"],
        ])
        var length = UInt32(body.count).littleEndian
        let header = Data(bytes: &length, count: 4)
        try peer.write(contentsOf: header.prefix(2))
        try await Task.sleep(nanoseconds: 20_000_000)
        try peer.write(contentsOf: header.suffix(2) + body)
        let receipt = try await saving.value
        XCTAssertEqual(receipt["status"] as? String, "unverified")
        XCTAssertEqual(receipt["requires_observation"] as? Bool, true)
        let saved = try XCTUnwrap(receipt["action_id"] as? String)
        do { _ = try await browser.call("browser_click", arguments: click); XCTFail("Repeated save") }
        catch MCPToolError.invalidArguments {}

        for site in ["other.test", "example.test"] {
            let url = "https://" + site + "/drafts"
            let opening = Task { try await browser.call("browser_open", arguments: ["url": url, "observe_after": false]) }
            let openRequest = try await Task.detached { try BrowserEngineNativeHost.readFrame(channel) }.value
            XCTAssertEqual((openRequest["params"] as? Object)?["group_name"] as? String, "YTray · " + site)
            let id = try XCTUnwrap(openRequest["id"] as? String)
            let (reader, readPage) = try connect(browser, instance: instance, hello: [
                "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
                "url": url, "open_id": id,
            ])
            defer { try? reader.close() }
            try BrowserEngineNativeHost.writeFrame(["type": "response", "id": id, "result": ["page_id": readPage]], to: channel)
            let opened = try await opening.value
            let args = ["action_id": saved, "readback_action_id": try XCTUnwrap(opened["action_id"] as? String),
                        "expected_text": "My draft"]
            if site == "other.test" {
                do { _ = try await browser.call("browser_verify_action", arguments: args); XCTFail("Wrong origin") }
                catch MCPToolError.invalidArguments {}
                continue
            }
            let checking = Task { try await browser.call("browser_verify_action", arguments: args) }
            try await respond(reader, method: "verify") { params in
                XCTAssertEqual(params["opened_page"] as? Bool, true)
                XCTAssertEqual(params["action_id"] as? String, id)
                return ["status": "verified"]
            }
            let checked = try await checking.value
            XCTAssertEqual(checked["status"] as? String, "verified")
            XCTAssertEqual(checked["action_id"] as? String, saved)
            XCTAssertEqual(checked["readback_page_id"] as? String, readPage)
        }
    }

    func testNavigationCannotTransferControlToAnotherOrigin() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try share(browser)
        let observing = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        _ = try await Task.detached { try BrowserEngineNativeHost.readFrame(peer) }.value
        try BrowserEngineNativeHost.writeFrame(["type": "page_changed", "url": "https://other.test/"], to: peer)
        do { _ = try await observing.value; XCTFail("Followed cross-origin navigation") } catch is MCPToolError {}
        XCTAssertTrue(browser.tasks.isEmpty)
    }

    func testDraftFileRequestRequiresCheckedBodyBeforeApproval() async throws {
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try connect(browser, instance: UUID(), hello: [
            "type": "share", "version": 1, "verification_handoff": true, "action_evidence": true,
            "url": "https://example.test/editor", "title": "Editor", "file_transfer": true, "new_draft": true,
        ])
        let client = BrowserUse.Client()
        var open: Object = ["new_draft": true]
        try client.protectDraft("open", &open, supported: true)
        for state in ["check_body", "blank_body", "check_result", "body_present", "read_only"] {
            let read = Task { try await browser.call("browser_observe", arguments: ["page_id": page], client: client) }
            try await respond(peer, method: "observe") { ["capture_id": $0["capture_id"]!, "draft_state": state] }
            let view = try await read.value
            var asked = false
            let args: Object = ["page_id": page, "capture_id": view["capture_id"]!, "paths": ["/tmp/example.png"]]
            do {
                _ = try await browser.call("browser_request_files", arguments: args, client: client, confirmFiles: { _, _ in
                    asked = true
                    return false
                })
                XCTFail("No file was approved")
            } catch MCPFileApproval.Failure.denied {} catch MCPToolError.invalidArguments(_) {}
            XCTAssertEqual(asked, ["blank_body", "body_present"].contains(state), state)
        }
    }

    func testFileBatchAndDeliveryStayOnTheApprovedPage() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: directory) }
        let image = directory.appendingPathComponent("插图 01.png")
        // Base64 for 0xff consists of slashes. Escaping them would overflow a 256 KiB frame.
        let bytes = Data(repeating: 0xff, count: 174_321)
        try bytes.write(to: image)
        var approvals = 0
        let browser = BrowserUse()
        let confirm: BrowserUse.FileConfirmation = { origin, paths in
            XCTAssertEqual(origin, "https://example.test:443")
            XCTAssertEqual(paths, [image.path])
            approvals += 1
            return approvals == 2
        }
        defer { browser.close() }
        let (peer, page) = try share(browser, files: true)
        let observing = Task { try await browser.call("browser_observe", arguments: ["page_id": page]) }
        try await respond(peer, method: "observe") { $0 }
        let observed = try await observing.value
        let capture = try XCTUnwrap(observed["capture_id"] as? String)
        let args: Object = ["page_id": page, "capture_id": capture, "paths": [image.path]]
        do { _ = try await browser.call("browser_request_files", arguments: args, confirmFiles: confirm); XCTFail("Read after denial") }
        catch MCPFileApproval.Failure.denied {}
        let client = BrowserUse.Client()
        let loading = Task { try await browser.call("browser_request_files", arguments: args, client: client, confirmFiles: confirm) }
        var received = Data()
        for offset in [0, BrowserUseFiles.chunkBytes] {
            try await respond(peer, method: "file_chunk") { chunk in
                XCTAssertEqual(chunk["offset"] as? Int, offset)
                XCTAssertEqual(chunk["reset"] as? Bool, offset == 0)
                XCTAssertEqual(chunk["name"] as? String, image.lastPathComponent)
                XCTAssertEqual(chunk["capture_id"] as? String, capture)
                XCTAssertNil(chunk["paths"])
                if let part = chunk["data"] as? String, let data = Data(base64Encoded: part) { received.append(data) }
                return ["received": received.count]
            }
        }
        let prepared = try await loading.value
        XCTAssertEqual(received, bytes)
        XCTAssertEqual(approvals, 2)
        let file = try XCTUnwrap((prepared["files"] as? [Object])?.first)
        let id = try XCTUnwrap(file["file_id"] as? String)
        XCTAssertNil(file["data"])
        XCTAssertNil(file["path"])
        let assignment: Object = ["page_id": page, "capture_id": capture, "node_id": "n1", "file_ids": [id], "observe_after": false]
        do { _ = try await browser.call("browser_set_files", arguments: assignment); XCTFail("Cross-session file use") }
        catch MCPToolError.invalidArguments {}
        let sending = Task { try await browser.call("browser_set_files", arguments: assignment, client: client) }
        try await respond(peer, method: "set_files") { params in
            XCTAssertEqual(params["file_ids"] as? [String], [id])
            XCTAssertNotNil(params["action_id"])
            return ["status": "dispatched", "requires_verification": true]
        }
        let result = try await sending.value
        XCTAssertEqual(result["status"] as? String, "dispatched")
        XCTAssertNotNil(result["action_id"])
    }

    func testInvalidFilePathsAndLegacyAppendCannotMutate() async throws {
        for paths in [[], ["relative.png"], ["/tmp/../a.txt"], ["/tmp/a", "/tmp/a"], ["/tmp/bad\nname"]] {
            XCTAssertThrowsError(try BrowserUseFiles.paths(paths))
        }
        let browser = BrowserUse()
        defer { browser.close() }
        let (peer, page) = try share(browser)
        defer { try? peer.close() }
        do {
            _ = try await browser.call("browser_type", arguments: ["page_id": page, "mode": "append"])
            XCTFail("An old extension could replace the entire field")
        } catch MCPToolError.unavailable {}
    }
}
