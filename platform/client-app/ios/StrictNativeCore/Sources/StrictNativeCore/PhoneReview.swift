import CryptoKit
import Foundation

/// Trust is supplied by a separate provisioned client. Implementations must
/// enforce TLS 1.3, exact DNS/authority on implicit 443, approved anchors,
/// scoped client identity and fixed paths. No redirects or base client retry.
public struct PhoneOrigins: Equatable {
    public let bank, resolver: String
    public let bankAnchor, resolverAnchor: Data

    public init?(bank: String, resolver: String, bankAnchor: Data, resolverAnchor: Data) {
        guard BankIntentAdmission.isOrigin(bank), BankIntentAdmission.isOrigin(resolver),
              bank != resolver, bankAnchor.count == 32, resolverAnchor.count == 32 else { return nil }
        self.bank = bank
        self.resolver = resolver
        self.bankAnchor = bankAnchor
        self.resolverAnchor = resolverAnchor
    }
}

/// Local transport observations after path and DNS verification. These
/// are never decoded from HTTP data. Credentials and pre-send enforcement
/// belong to the provisioned adapter for each role.
public struct PhonePeer {
    private let authority, verifiedDNS: String
    private let anchor: Data
    private let tlsVersion: UInt16
    private let earlyData, redirected: Bool

    public init(authority: String, verifiedDNS: String, anchor: Data, tlsVersion: UInt16,
                earlyData: Bool, redirected: Bool) {
        self.authority = authority
        self.verifiedDNS = verifiedDNS
        self.anchor = anchor
        self.tlsVersion = tlsVersion
        self.earlyData = earlyData
        self.redirected = redirected
    }

    private func matches(origin: String, pin: Data) -> Bool {
        tlsVersion == 0x0304 && !earlyData && !redirected && verifiedDNS == authority &&
            origin == "https://" + authority && anchor == pin
    }

    public func matchesBank(_ origins: PhoneOrigins) -> Bool {
        matches(origin: origins.bank, pin: origins.bankAnchor)
    }

    public func matchesResolver(_ origins: PhoneOrigins) -> Bool {
        matches(origin: origins.resolver, pin: origins.resolverAnchor)
    }
}

public struct PhoneGrant {
    let binding: BankReviewRequestBinding
    let original: Data
    let authenticatedPin: String

    public init(binding: BankReviewRequestBinding, original: Data, authenticatedPin: String) {
        self.binding = binding
        self.original = original
        self.authenticatedPin = authenticatedPin
    }
}

/// Originals for the producer, before Resolver receipt and Bank intake.
public struct PhoneEvidence {
    public let intent, begin, confirm, decision, assertion: Data
}

public enum PhoneRecovery { case retire, reconcile }

public struct PhoneExit {
    public let attempt: BankAttempt
    public let recovery: PhoneRecovery
    public let cause: String
    public let nonce: String?
}

@MainActor public protocol PhoneTransport: AnyObject {
    var bankPeer: PhonePeer? { get }
    var resolverPeer: PhonePeer? { get }
    /// Send immediately. Preserve exact request correlation and independent
    /// Bank commitment, including for a response received after a delay.
    func review(_ request: BankReviewRequestBinding, authorized: @escaping @MainActor () -> Bool) async throws -> PhoneGrant
    func submit(_ value: PhoneEvidence, authorized: @escaping @MainActor () -> Bool) async throws
    func exit(_ value: PhoneExit)
}

@MainActor public protocol AppAttestClient: AnyObject {
    func generateKey() async throws -> String
    func attest(keyID: String, hash: Data) async throws -> Data
    func assertion(keyID: String, hash: Data) async throws -> Data
}

public enum PhoneStatus: String {
    case unavailable, refused, expired, declined, interrupted, cancelled, checking, unknown, revoked
}

/// One main-actor instance per pending native attempt. Only the checked
/// projection and a process-local handle can pass out to the UI.
@MainActor public final class PhoneReview {
    private enum Phase { case pending, opening, reviewing, confirming, ended }
    private var phase = Phase.pending
    private let payment: HeldPaymentFacts
    private let session: BankReviewSession
    private let transport: PhoneTransport
    private let roots: PhoneOrigins
    private let attest: AppAttestClient
    private let appKeyID: String
    private let signer: StrictSigningEngine
    private let promptCancelled: () -> Bool
    private let current: () -> Bool
    private let nonce: () -> String
    private var owner: BankReviewOwner?
    private var sent = false
    private var firstNonce: String?
    private var back = false
    public private(set) var status: PhoneStatus?
    public let handle = UUID().uuidString

    public init?(original: Data, intent: HeldBankContext, review: HeldBankReviewContext,
                 payment: HeldPaymentFacts, appKeyID: String, origins: PhoneOrigins, transport: PhoneTransport,
                 attest: AppAttestClient, signer: StrictSigningEngine, clock: StrictMonotonicClockMS,
                 current: @escaping () -> Bool, promptCancelled: @escaping () -> Bool,
                 nonce: @escaping () -> String) {
        guard current(), case .admitted(let checked) = BankIntentAdmission.verify(original: original, held: intent),
              checked.scope.bankOrigin == origins.bank,
              transport.bankPeer?.matchesBank(origins) == true,
              checked.scope.resolverOrigin == origins.resolver,
              transport.resolverPeer?.matchesResolver(origins) == true,
              checked.scope == review.expectedScope, payment.target == checked.scope.bankOrigin,
              payment.scope == PhoneEnrollment.keyScope(checked.scope),
              review.expectedQualification.id == checked.selection.qualificationID,
              review.reviewPublicPoint != intent.bankPublicPoint, payment.isQualified,
              PhoneEnrollment.appKey(appKeyID) != nil else { return nil }
        self.session = BankReviewSession(intent: checked, held: review, clock: clock)
        self.payment = payment
        self.transport = transport
        self.roots = origins
        self.attest = attest
        self.signer = signer
        self.appKeyID = appKeyID
        self.promptCancelled = promptCancelled
        self.current = current
        self.nonce = nonce
    }

    private func request(begin: CheckedBankReviewBegin?) -> BankReviewRequestBinding {
        let intent = session.intent
        let attempt = intent.attempt
        let call = nonce()
        let sessionNonce = begin?.sessionNonce ?? call
        let bytes = begin.map {
            BankReviewSession.canonicalConfirmRequestBytes(beginDigest: $0.commitment,
                intentDigest: intent.intentCommitment, sessionNonce: sessionNonce, callNonce: call)
        } ?? BankReviewSession.canonicalBeginRequestBytes(intentDigest: intent.intentCommitment, sessionNonce: call)
        return BankReviewRequestBinding(sessionToken: payment.sessionID, requestID: attempt.requestID,
            attemptID: attempt.operationID, operationID: attempt.operationID, phase: begin == nil ? "begin" : "confirm",
            sessionNonce: sessionNonce, callNonce: call, intentDigest: intent.intentCommitment, requestBytes: bytes)
    }

    public func open() async -> BankReviewSnapshot? {
        guard phase == .pending else { return nil }
        phase = .opening
        session.setContinuity(.foregroundContinuous)
        let binding = request(begin: nil)
        guard live(), let reply = try? await transport.review(binding, authorized: { [weak self] in
            guard let self, self.live(), self.session.recordBeginFirstSend(binding: binding) else { return false }
            self.firstNonce = binding.sessionNonce
            return true
        }), live(),
              case .admitted = session.admitBegin(original: reply.original, callbackBinding: reply.binding,
                                                  authenticatedPin: reply.authenticatedPin),
              let prepared = BankReviewOwner.prepare(session: session, payment: payment, signer: signer),
              live() else { end(.refused); return nil }
        owner = prepared
        phase = .reviewing
        return prepared.snapshot
    }

    public func decline() -> PhoneStatus {
        guard phase == .reviewing, live(), let owner else { return status ?? .refused }
        return end(owner.chooseDecline() == .declined ? .declined : .refused)
    }

    public func confirm() async -> PhoneStatus {
        guard phase == .reviewing, live(), let begin = session.checkedBegin, let owner else { return status ?? .refused }
        phase = .confirming
        let binding = request(begin: begin)
        guard let reply = try? await transport.review(binding, authorized: { [weak self] in
            guard let self, self.live() else { return false }
            return self.session.recordConfirmFirstSend(binding: binding)
        }), live(),
              case .admitted(let confirm) = session.admitConfirm(original: reply.original,
                  callbackBinding: reply.binding, authenticatedPin: reply.authenticatedPin),
              live() else { return end(.refused) }
        let result = await withCheckedContinuation { continuation in
            owner.chooseConfirm { continuation.resume(returning: $0) }
        }
        guard live(), case .signed(let raw) = result,
              let input = BankReviewOwner.decisionSigningInput(intent: session.intent, confirm: confirm,
                                                               credentialID: payment.credentialID),
              let decision = PhoneEnrollment.signed(input, raw, point: payment.expectedPaymentPoint)
        else {
            if result == .terminal(.signerFailure), promptCancelled() { return end(.cancelled) }
            return end(result == .terminal(.expired) ? .expired : .refused)
        }
        let hash = PhoneEnrollment.clientHash("pay", [
            ("attempt", BankReviewOwner.attemptValue(session.intent.attempt)),
            ("decisionDigest", .string(BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.decision", original: decision)))
        ])
        guard live(), let assertion = try? await attest.assertion(keyID: appKeyID, hash: hash),
              (1...8192).contains(assertion.count) else { return end(.refused) }
        let evidence = PhoneEvidence(intent: session.intent.original, begin: begin.original, confirm: confirm.original,
                                     decision: decision, assertion: assertion)
        guard live() else { return end(.refused) }
        do {
            try await transport.submit(evidence, authorized: { [weak self] in
                guard let self, self.live() else { return false }
                self.sent = true
                return true
            })
            guard sent else { return end(.refused) }
            guard live() else { return end(.unknown) }
            return end(.checking)
        } catch { return end(sent ? .unknown : .refused) }
    }

    public func interrupt(back: Bool = false) { self.back = back; end(.interrupted) }
    public func revoke() { end(.revoked) }

    @discardableResult public func live() -> Bool {
        guard phase != .ended else { return false }
        guard current(), !Task.isCancelled,
              transport.bankPeer?.matchesBank(roots) == true,
              transport.resolverPeer?.matchesResolver(roots) == true else {
            end(.interrupted)
            return false
        }
        if session.checkedBegin != nil, let failure = session.recheckWindows() {
            end(failure == .terminal(.expired) ? .expired : .refused)
            return false
        }
        return true
    }

    @discardableResult private func end(_ requested: PhoneStatus) -> PhoneStatus {
        if let status { return status }
        let final: PhoneStatus
        if sent { final = requested == .checking ? .checking : .unknown }
        else if session.currentPhase == .terminal(.expired) { final = .expired }
        else { final = requested }
        phase = .ended
        status = final
        owner?.invalidate(reason: final == .revoked ? .revoked : .interrupted)
        session.exit()
        let cause: String
        switch final {
        case .declined: cause = "declined"
        case .cancelled: cause = "prompt-cancel"
        case .interrupted, .revoked: cause = back ? "back" : "interrupted"
        case .expired: cause = "expired"
        default: cause = "failed"
        }
        transport.exit(PhoneExit(attempt: session.intent.attempt, recovery: sent ? .reconcile : .retire,
                                 cause: cause, nonce: firstNonce))
        return final
    }
}
