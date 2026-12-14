import Foundation
@testable import StrictNativeCore

/// Recording signer delivering through the real callback (test target only).
/// Suspended mode withholds completion until released, so expiry/cancel
/// can be observed while signing is blocked.
final class RecordingSigner: StrictSigningEngine, @unchecked Sendable {
    struct Call { let bytes: Data; let requirements: PaymentKeyRequirements }
    private let lock = NSLock()
    private var recorded: [Call] = []
    private var pending: [(Data?) -> Void] = []
    private var lastCallback: ((Data?) -> Void)?
    private let result: Data?
    private let suspended: Bool
    init(result: Data?, suspended: Bool = false) {
        self.result = result
        self.suspended = suspended
    }
    var calls: [Call] { lock.lock(); defer { lock.unlock() }; return recorded }
    func sign(bytes: Data, requirements: PaymentKeyRequirements, completion: @escaping @Sendable (Data?) -> Void) {
        lock.lock()
        recorded.append(Call(bytes: bytes, requirements: requirements))
        lastCallback = completion
        if suspended { pending.append(completion); lock.unlock(); return }
        let r = result
        lock.unlock()
        completion(r)
    }
    /// Re-emits the exact same captured adapter callback (duplicate-delivery proof).
    func replayLastCallback(with data: Data?) {
        lock.lock()
        let cb = lastCallback
        lock.unlock()
        cb?(data)
    }
    func releasePending(with data: Data? = nil) {
        lock.lock()
        let callbacks = pending
        pending = []
        let r = data ?? result
        lock.unlock()
        for cb in callbacks { cb(r) }
    }
}

/// Deterministic monotonic clock in milliseconds (test target only).
/// Nil models unavailable/lost continuity.
final class TestMonotonicClock: StrictMonotonicClockMS, @unchecked Sendable {
    var nowMS: Int64?
    init(nowMS: Int64?) { self.nowMS = nowMS }
    func nowMilliseconds() -> Int64? { nowMS }
}

/// Synchronized recorder for @Sendable completions (removes Swift 6 capture warnings).
final class OutcomeRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: [StrictSessionOutcome] = []
    func record(_ outcome: StrictSessionOutcome) {
        lock.lock(); recorded.append(outcome); lock.unlock()
    }
    var outcomes: [StrictSessionOutcome] {
        lock.lock(); defer { lock.unlock() }; return recorded
    }
}
