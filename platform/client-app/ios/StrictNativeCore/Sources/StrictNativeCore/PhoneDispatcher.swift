import Foundation

/// The same handle-only protocol is used by Runner and the host rehearsal.
/// Keep the final reason until replacement, even across the open/watch gap.
@MainActor public final class PhoneDispatcher {
    private var flow: PhoneReview?
    private var invalidate: (() -> Void)?
    private var opened = false
    private var opening: CheckedContinuation<[String: Any], Never>?
    private var openTask: Task<Void, Never>?
    private var ready = false
    private var busy = false
    private var watching: CheckedContinuation<[String: Any], Never>?
    private var final: PhoneStatus?
    public let handle: String
    public var ended: Bool { final != nil }
    var hasWatcher: Bool { watching != nil }
    public var available: Bool { !opened && flow?.live() == true }

    public init(flow: PhoneReview, invalidate: @escaping () -> Void) {
        self.flow = flow
        self.invalidate = invalidate
        handle = flow.handle
    }

    private func reply(_ status: PhoneStatus) -> [String: Any] { ["handle": handle, "status": status.rawValue] }

    public func check() {
        if flow?.live() == false { close() }
    }

    func openTimedOut() {
        if opening != nil { close() }
    }

    public func close(back: Bool = false, revoked: Bool = false) {
        guard let active = flow else { return }
        flow = nil
        invalidate?()
        invalidate = nil
        if revoked { active.revoke() } else { active.interrupt(back: back) }
        let reason = active.status ?? .interrupted
        final = reason
        openTask?.cancel()
        openTask = nil
        opening?.resume(returning: reply(reason))
        opening = nil
        watching?.resume(returning: reply(reason))
        watching = nil
    }

    public func call(_ method: String, handle token: String) async -> [String: Any] {
        guard token == handle else { return ["handle": token, "status": "unavailable"] }
        if method == "cancel" || method == "back" {
            close(back: method == "back")
            return reply(final == .unknown || final == .checking ? .unknown : .cancelled)
        }
        guard let flow else { return reply(final ?? .unavailable) }
        switch method {
        case "open" where !opened:
            opened = true
            return await withCheckedContinuation { continuation in
                opening = continuation
                // Bound the independent pin lookup as well as the HTTP exchange.
                DispatchQueue.main.asyncAfter(deadline: .now() + 30) { [weak self] in
                    self?.openTimedOut()
                }
                openTask = Task { [weak self] in
                    let snapshot = await flow.open()
                    guard let self, let reply = self.opening else { return }
                    guard let snapshot, flow.live(), self.final == nil else {
                        self.close()
                        return
                    }
                    self.ready = true
                    self.opening = nil
                    self.openTask = nil
                    reply.resume(returning: ["handle": self.handle, "status": "review",
                        "fields": snapshot.fields.map { ["key": $0.key, "value": $0.value] }])
                }
            }
        case "watch" where ready && watching == nil:
            return await withCheckedContinuation { watching = $0 }
        case "decline" where ready && !busy:
            busy = true
            let result = flow.decline()
            close()
            return reply(result)
        case "confirm" where ready && watching != nil && !busy:
            busy = true
            let result = await flow.confirm()
            close()
            return reply(result)
        default: return reply(.refused)
        }
    }
}
