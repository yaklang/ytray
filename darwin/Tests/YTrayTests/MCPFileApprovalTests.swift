import Foundation
import XCTest
@testable import YTray

@MainActor
final class MCPFileApprovalTests: XCTestCase {
    func testSessionWithoutFormsKeepsStateButCannotAuthorizeFiles() async throws {
        let approval = MCPFileApproval()
        let id = try XCTUnwrap(approval.open(version: "2025-11-25", capabilities: [:]))
        let client = try XCTUnwrap(approval.client(id))
        XCTAssertTrue(approval.touch(id))
        XCTAssertTrue(client === approval.client(id))
        let events = MCPEventStream { _ in XCTFail("Unsupported form sent"); return false }
        let allowed = await approval.ask(session: id, accept: "text/event-stream", events: events,
                                         origin: "https://example.test", paths: ["/tmp/file"])
        XCTAssertFalse(allowed)
        approval.close(id)
        XCTAssertNil(approval.client(id))
    }

    func testOnlyOriginalSessionCanAnswerOnce() async throws {
        let approval = MCPFileApproval()
        let caps = ["elicitation": ["form": [String: Any]()]]
        XCTAssertNil(approval.open(version: "2025-03-26", capabilities: caps))
        let session = try XCTUnwrap(approval.open(version: "2025-11-25", capabilities: caps))
        let other = try XCTUnwrap(approval.open(version: "2025-11-25", capabilities: caps))
        for choice in ["拒绝", "允许本次共享", "cancel"] {
            let (frames, output) = AsyncStream<Data>.makeStream()
            let events = MCPEventStream { data in output.yield(data); return true }
            let pending = Task {
                await approval.ask(session: session, accept: "application/json, text/event-stream", events: events,
                                   origin: "https://example.test", paths: ["/tmp/一.png", "/tmp/二.png"])
            }
            var iterator = frames.makeAsyncIterator()
            let frame = await iterator.next()
            let text = String(decoding: try XCTUnwrap(frame), as: UTF8.self)
            let data = try XCTUnwrap(text.components(separatedBy: "\ndata: ").last)
            let rpc = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(data.utf8)) as? [String: Any])
            XCTAssertEqual(rpc["method"] as? String, "elicitation/create")
            let params = try XCTUnwrap(rpc["params"] as? [String: Any])
            let schema = try XCTUnwrap(params["requestedSchema"] as? [String: Any])
            let description = try XCTUnwrap(schema["description"] as? String)
            XCTAssertTrue(description.contains("https://example.test\n/tmp/一.png\n/tmp/二.png"))
            let id = try XCTUnwrap(rpc["id"] as? String)
            let reply: [String: Any] = ["id": id, "result": ["action": "accept", "content": ["file_access": choice]]]
            XCTAssertFalse(approval.receive(session: other, response: reply))
            if choice == "cancel" {
                approval.close(session)
            } else {
                XCTAssertTrue(approval.receive(session: session, response: reply))
            }
            XCTAssertFalse(approval.receive(session: session, response: reply))
            let allowed = await pending.value
            XCTAssertEqual(allowed, choice == "允许本次共享")
        }
    }
}
