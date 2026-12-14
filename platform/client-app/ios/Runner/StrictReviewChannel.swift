import DeviceCheck
import Flutter
import Security
import StrictNativeCore
import UIKit

private struct ContinuousClockMS: StrictMonotonicClockMS {
    func nowMilliseconds() -> Int64? {
        Int64(exactly: clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW) / 1_000_000)
    }
}

/// Uses Apple's native identifier and the original 32-byte clientDataHash.
/// No availability fallback or retry. Vendor calls require a separately
/// admitted installation. Registration alone never constructs this adapter.
@MainActor private final class AppleAppAttest: AppAttestClient {
    private let service = DCAppAttestService.shared

    func generateKey() async throws -> String {
        guard service.isSupported else { throw PhoneEnrollment.Failure.unavailable }
        return try await service.generateKey()
    }

    func attest(keyID: String, hash: Data) async throws -> Data {
        guard service.isSupported, hash.count == 32 else { throw PhoneEnrollment.Failure.unavailable }
        return try await service.attestKey(keyID, clientDataHash: hash)
    }

    func assertion(keyID: String, hash: Data) async throws -> Data {
        guard service.isSupported, hash.count == 32 else { throw PhoneEnrollment.Failure.unavailable }
        return try await service.generateAssertion(keyID, clientDataHash: hash)
    }
}

/// Entry point for a separately linked and authorized native provisioner.
/// Call after Runner registration. No provider is linked by default.
@MainActor public enum StrictReviewProvisioning {
    private static var owner: StrictReviewChannel? {
        (UIApplication.shared.delegate as? AppDelegate)?.strictReviewChannel
    }

    public static func install(_ authority: PhoneAdmissionSource) -> Bool {
        owner?.provision.install(authority) ?? false
    }

    public static func withdraw() { owner?.provision.withdraw() }
}

@MainActor
final class StrictReviewChannel: NSObject {
    private let channel: FlutterMethodChannel
    private var dispatcher: PhoneDispatcher?
    private var reader: PhoneOutcomeReader?
    private var activeHandle: String?
    private var observation: Timer?
    private var enrolling: StrictPaymentKeyAdapter?
    private var acquiring = false
    private var generation = UUID()
    fileprivate lazy var provision = PhoneProvision { [weak self] in
        self?.reader = nil
        self?.revoke()
    }

    private init(messenger: FlutterBinaryMessenger) {
        channel = FlutterMethodChannel(name: "dev.ohpp/strict-review/v1", binaryMessenger: messenger)
        super.init()
        for name in [UIScene.willDeactivateNotification, UIScene.didEnterBackgroundNotification,
                     UIScene.didDisconnectNotification, UIApplication.willTerminateNotification] {
            NotificationCenter.default.addObserver(self, selector: #selector(invalidateForLifecycle),
                                                   name: name, object: nil)
        }
    }

    static func register(with registrar: FlutterPluginRegistrar) -> StrictReviewChannel {
        let owner = StrictReviewChannel(messenger: registrar.messenger())
        owner.channel.setMethodCallHandler { [weak owner] call, result in
            guard let owner else { result(nil); return }
            owner.handle(call, result: result)
        }
        return owner
    }

    private func acquire() async -> String? {
        guard !acquiring, let source = provision.current, UIApplication.shared.applicationState == .active else { return nil }
        if let dispatcher, dispatcher.available { return dispatcher.handle }
        guard dispatcher?.ended != false else { return nil }
        reader = nil
        activeHandle = nil
        acquiring = true
        defer { acquiring = false }
        let ticket = UUID()
        generation = ticket
        let current = { [weak self] in
            self?.generation == ticket && source.current() && UIApplication.shared.applicationState == .active
        }
        do {
            let admission = try await source.next()
            guard current() else { return nil }
            switch admission {
            case .recovery(let outcome):
                dispatcher = nil
                reader = outcome
                activeHandle = UUID().uuidString
                return activeHandle
            case .enrollment(let routes):
                // A separate mandate authorizes setup. Never turn a new
                // enrollment into an approval in the same visit.
                try await enroll(routes, source: source, current: current)
                return nil
            case .review(let routes, let context, let review, let enrollment):
                let intent = routes.outcome.intent
                guard let payment = enrollment.payment(for: intent, review: review) else { return nil }
                try await routes.prepare()
                guard current() else { return nil }
                let adapter = StrictPaymentKeyAdapter()
                guard let flow = PhoneReview(original: intent.original, intent: context, review: review, payment: payment,
                    appKeyID: enrollment.appKeyID, origins: routes.outcome.origins, transport: routes, attest: AppleAppAttest(),
                    signer: adapter, clock: ContinuousClockMS(), current: current,
                    promptCancelled: { adapter.promptCancelled }, nonce: Self.freshNonce) else { return nil }
                adapter.permitted = { [weak flow] in flow?.live() == true }
                reader = routes.outcome
                activeHandle = flow.handle
                dispatcher = PhoneDispatcher(flow: flow) { [weak self] in
                    adapter.invalidate()
                    self?.observation?.invalidate()
                }
                observation = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in
                    Task { @MainActor in self?.dispatcher?.check() }
                }
                return activeHandle
            }
        } catch { return nil }
    }

    private func enroll(_ routes: PhoneEnrollmentRoutes, source: PhoneAdmissionSource,
                        current: @escaping () -> Bool) async throws {
        let adapter = StrictPaymentKeyAdapter()
        enrolling = adapter
        defer {
            adapter.invalidate()
            if enrolling === adapter { enrolling = nil }
        }
        let start = try await routes.start()
        guard routes.bankPeer?.matchesBank(routes.origins) == true,
              let operation = PhoneEnrollment(start: start, authority: routes.authority, current: current)
        else { throw PhoneEnrollment.Failure.unavailable }
        adapter.permitted = { operation.live }
        let finish = try await operation.finish(attest: AppleAppAttest(), signer: adapter, createPoint: adapter.createPoint)
        let grant = try await routes.finish(original: finish, authorized: { operation.live })
        guard operation.live else { throw PhoneEnrollment.Failure.unavailable }
        let record = try await source.enrollmentRecord(for: finish)
        try source.save(operation.verifyGrant(grant, expected: record))
    }

    private static func freshNonce() -> String {
        var bytes = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else { return "" }
        return Data(bytes).base64EncodedString().replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    @objc func invalidateForLifecycle() {
        generation = UUID()
        enrolling?.invalidate()
        dispatcher?.close()
        observation?.invalidate()
    }

    func revoke() {
        dispatcher?.close(revoked: true)
        invalidateForLifecycle()
    }

    private func handle(_ call: FlutterMethodCall, result: @escaping FlutterResult) {
        if call.method == "pending", call.arguments == nil {
            Task { result(await acquire()) }
            return
        }
        guard let args = call.arguments as? [String: Any], args.count == 1,
              let token = args["handle"] as? String, !token.isEmpty, token.utf8.count <= 128,
              token == activeHandle else {
            result(["handle": "", "status": "refused"])
            return
        }
        if call.method == "outcome", let reader, dispatcher?.ended != false,
           provision.current != nil, UIApplication.shared.applicationState == .active {
            let ticket = generation
            Task {
                let status = await reader.read()
                result(["handle": token, "status": generation == ticket && token == activeHandle && provision.current != nil ? status : "unknown"])
            }
        } else if let dispatcher {
            Task { result(await dispatcher.call(call.method, handle: token)) }
        } else {
            result(["handle": token, "status": "unknown"])
        }
    }
}
