import Foundation
import XCTest
@testable import StrictNativeCore

/// The Flutter test issues handle-only commands. Watch registration is
/// acknowledged here, then its actual result precedes the choice reply.
@MainActor func rehearse(_ flow: PhoneReview, directory: URL) async throws {
    var root = URL(fileURLWithPath: #filePath)
    for _ in 0..<7 { root.deleteLastPathComponent() }
    let child = Process()
    child.currentDirectoryURL = root
    child.executableURL = URL(fileURLWithPath: "/usr/bin/make")
    child.arguments = ["_BANK_OFFLINE_ONLY=1", "flutter-test-file", "FILE=--no-pub test/host/phone_dispatch.dart"]
    let log = directory.appendingPathComponent("widget.log")
    try Data().write(to: log)
    let output = try FileHandle(forWritingTo: log)
    child.standardOutput = output
    child.standardError = output
    try child.run()
    defer {
        if child.isRunning { child.terminate() }
        try? output.close()
    }
    let events = DispatchSemaphore(value: 0)
    let fd = open(directory.path, O_EVTONLY)
    guard fd >= 0 else { throw PhoneWireError.refused }
    let notifications = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: .write, queue: .global())
    notifications.setEventHandler { events.signal() }
    notifications.setCancelHandler { close(fd) }
    notifications.resume()
    defer { notifications.cancel() }
    let dispatcher = PhoneDispatcher(flow: flow, invalidate: {})
    var watch: Task<[String: Any], Never>?
    let deadline = DispatchTime.now() + 40
    let waitForChange: @Sendable () -> Bool = { events.wait(timeout: deadline) == .success }
    for index in 1...4 {
        let input = directory.appendingPathComponent("\(index).in")
        while !FileManager.default.fileExists(atPath: input.path) {
            guard child.isRunning, await Task.detached(operation: waitForChange).value else { throw PhoneWireError.timeout }
        }
        let command = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: input)) as? [String: Any])
        let method = try XCTUnwrap(command["method"] as? String)
        let result: Any
        if method == "pending" {
            XCTAssertTrue(dispatcher.available)
            result = dispatcher.handle
        } else {
            let args = try XCTUnwrap(command["arguments"] as? [String: String])
            XCTAssertEqual(args.count, 1)
            let handle = try XCTUnwrap(args["handle"])
            if method == "watch" {
                watch = Task { await dispatcher.call(method, handle: handle) }
                while !dispatcher.hasWatcher {
                    guard DispatchTime.now() < deadline else { throw PhoneWireError.timeout }
                    await Task.yield()
                }
                result = true
            } else if method == "confirm", let watch {
                let choice = await dispatcher.call(method, handle: handle)
                result = ["watch": await watch.value, "choice": choice]
            } else {
                result = await dispatcher.call(method, handle: handle)
            }
        }
        let bytes = try JSONSerialization.data(withJSONObject: result, options: .fragmentsAllowed)
        try bytes.write(to: directory.appendingPathComponent("\(index).out"), options: .atomic)
    }
    child.waitUntilExit()
    XCTAssertEqual(child.terminationStatus, 0)
}
