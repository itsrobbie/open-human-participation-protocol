import CryptoKit
import Foundation

/// Independently held payment-key facts for the native owner. Every
/// value is caller/trust-source supplied; nothing is derived from
/// tokens or Dart. Scope/target are the adapter's held strings, not
/// token-derived endpoints.
public struct HeldPaymentFacts: Sendable, Equatable {
    public var sessionID: String
    public var generation: Int
    public var target: String
    public var scope: String
    public var credentialID: String
    public var epoch: Int
    public var keyRef: String
    public var expectedPaymentPoint: Data
    public var qualification: KeyQualification
    public init(sessionID: String, generation: Int, target: String, scope: String, credentialID: String, epoch: Int, keyRef: String, expectedPaymentPoint: Data, qualification: KeyQualification) {
        self.sessionID = sessionID; self.generation = generation; self.target = target; self.scope = scope
        self.credentialID = credentialID; self.epoch = epoch; self.keyRef = keyRef
        self.expectedPaymentPoint = Data(expectedPaymentPoint); self.qualification = qualification
    }
    var isQualified: Bool {
        !sessionID.isEmpty && generation >= 1
            && !scope.isEmpty && scope.utf8.count <= 256
            && !target.isEmpty && target.utf8.count <= 4096
            && epoch >= 1 && epoch <= Int(Int32.max)
            && BankIntentAdmission.isD32OrNonce(keyRef)
            && expectedPaymentPoint.count == 65 && expectedPaymentPoint.first == 0x04
            && qualification == .qualified
    }
}

/// Immutable exact-consent snapshot derived solely from the checked
/// Intent display projection. Dart renders these strings verbatim and
/// supplies no terms/bytes back.
public struct BankReviewSnapshot: Sendable, Equatable {
    public let heading: String
    public let fields: [BankDisplayField]
    public let confirmLabel: String
    public let declineLabel: String
}

/// Only invoked synchronously by core.confirm inside the session lock.
/// Refusal also terminates the session, preserving the authoritative reason.
private struct GatedSigner: StrictSigningEngine {
    let session: BankReviewSession
    let inner: StrictSigningEngine

    func sign(bytes: Data, requirements: PaymentKeyRequirements, completion: @escaping @Sendable (Data?) -> Void) {
        guard session.recheckWindows() == nil else { completion(nil); return }
        inner.sign(bytes: bytes, requirements: requirements, completion: completion)
    }
}

/// Pure-core native owner binding CheckedBankIntent + checked
/// Begin/Confirm to one authorized Decision signing request.
///
/// Binding rules (QA corrections): the held payment point is verified
/// against the enrollment commitment `C("ohpp.pc1.payment-point", point)`
/// equal to the checked key reference; the affirmative choice is
/// claimed atomically on the shared session (second owner unavailable);
/// deadlines derive from the ORIGINAL first-send anchors minus elapsed
/// upper bounds for both grants and are rechecked at signer entry and
/// delivery; signed bytes are delivered exactly once by the core
/// callback and never cached/reissued — repeats return terminal STATUS
/// only (custody originals stay readable separately).
public final class BankReviewOwner: @unchecked Sendable {
    public let session: BankReviewSession
    public let snapshot: BankReviewSnapshot
    private let payment: HeldPaymentFacts
    private let signer: StrictSigningEngine
    private let clock: StrictMonotonicClockMS
    private var lock: NSRecursiveLock { session.lock }
    private var choiceConsumed = false
    private var coreSession: StrictNativeCoreSession?
    /// Terminal STATUS only (never signature bytes) for repeat queries.
    private var terminalStatus: StrictSessionOutcome?
    private init(session: BankReviewSession, snapshot: BankReviewSnapshot, payment: HeldPaymentFacts, signer: StrictSigningEngine, clock: StrictMonotonicClockMS) {
        self.session = session; self.snapshot = snapshot; self.payment = payment
        self.signer = signer; self.clock = clock
    }

    /// Verify the enrollment key commitment for the held point.
    static func paymentPointCommitment(_ point: Data) -> String {
        BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.payment-point", original: Data(point))
    }

    /// Prepare an owner from an admitted session. Returns nil ==
    /// unavailable on any gap, including point-commitment mismatch and
    /// an already-claimed signing ownership.
    public static func prepare(session: BankReviewSession, payment: HeldPaymentFacts, signer: StrictSigningEngine) -> BankReviewOwner? {
        guard payment.isQualified else { return nil }
        guard session.held.isBounded else { return nil }
        let intent = session.intent
        guard let begin = session.checkedBegin else { return nil }
        guard begin.intentDigest == intent.intentCommitment,
              begin.floorDigest == intent.floorDigest,
              begin.floorDigest == session.held.expectedFloorDigest,
              begin.attempt == intent.attempt,
              begin.enrollmentRecord == session.held.expectedEnrollmentRecord,
              begin.qualification == session.held.expectedQualification,
              begin.attesterID == session.held.expectedAttesterID else { return nil }
        guard payment.credentialID == intent.attempt.credentialID,
              payment.epoch == Int(intent.attempt.epoch),
              payment.keyRef == intent.attempt.keyRef,
              paymentPointCommitment(payment.expectedPaymentPoint) == intent.attempt.keyRef,
              paymentPointCommitment(payment.expectedPaymentPoint) == payment.keyRef else { return nil }
        if let outcome = session.recheckWindows() {
            _ = outcome
            return nil
        }
        let snapshot = BankReviewSnapshot(
            heading: "Review payment",
            fields: intent.displayFields,
            confirmLabel: "Confirm payment",
            declineLabel: "Decline payment")
        return BankReviewOwner(session: session, snapshot: snapshot, payment: payment, signer: signer, clock: session.clockForOwner())
    }

    static func scopeValue(_ s: BankScope) -> BoundedJSON.Value {
        .object([("bankId", .string(s.bankID)), ("bankOrigin", .string(s.bankOrigin)), ("environment", .string(s.environment)), ("registrationId", .string(s.registrationID)), ("resolverId", .string(s.resolverID)), ("resolverOrigin", .string(s.resolverOrigin)), ("subjectId", .string(s.subjectID)), ("tenantId", .string(s.tenantID))])
    }
    static func selectionValue(_ s: BankSelection) -> BoundedJSON.Value {
        .object([("decisionBinding", .string(s.decisionBinding)), ("evidenceClass", .string(s.evidenceClass)), ("method", .string(s.method)), ("methodVersion", .integer(s.methodVersion)), ("options", .object([("appleEnvironment", .string(s.appleEnvironment)), ("bundleVersion", .string(s.bundleVersion)), ("launchCategory", .integer(s.launchCategory)), ("qualificationId", .string(s.qualificationID))])), ("profile", .string(s.profile)), ("profileVersion", .integer(s.profileVersion)), ("suite", .string(s.suite)), ("templateVersion", .integer(s.templateVersion)), ("termsVersion", .integer(s.termsVersion))])
    }
    static func attemptValue(_ a: BankAttempt) -> BoundedJSON.Value {
        .object([("challenge", .string(a.challenge)), ("enrollment", .object([("credentialId", .string(a.credentialID)), ("epoch", .integer(a.epoch)), ("keyRef", .string(a.keyRef))])), ("expiresAt", .integer(a.expiresAt)), ("issuedAt", .integer(a.issuedAt)), ("operationId", .string(a.operationID)), ("requestId", .string(a.requestID)), ("revision", .integer(a.revision)), ("scope", scopeValue(a.scope)), ("selection", selectionValue(a.selection))])
    }
    /// Exact Decision signing input via the shared BoundedJSON writer.
    static func decisionSigningInput(intent: CheckedBankIntent, confirm: CheckedBankReviewConfirm, credentialID: String) -> Data? {
        guard credentialID == intent.attempt.credentialID,
              confirm.intentDigest == intent.intentCommitment,
              confirm.attempt == intent.attempt else { return nil }
        let header = BoundedJSON.Value.object([("alg", .string("ES256")), ("kid", .string(credentialID)), ("typ", .string("ohpp.pc1.decision"))])
        let payload = BoundedJSON.Value.object([("attempt", attemptValue(intent.attempt)), ("choice", .string("confirm")), ("intentDigest", .string(intent.intentCommitment)), ("reviewDigest", .string(confirm.commitment)), ("v", .integer(1))])
        func b64u(_ d: Data) -> String {
            d.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        }
        return Data("\(b64u(BoundedJSON.reencode(header))).\(b64u(BoundedJSON.reencode(payload)))".utf8)
    }

    /// The one explicit affirmative choice, claimed atomically on the
    /// shared session. Exactly one core callback with signature bytes
    /// is ever delivered (to the claiming owner's completion); repeats
    /// on any owner return terminal status only.
    public func chooseConfirm(deliverOn queue: DispatchQueue? = nil, completion: @escaping @Sendable (StrictSessionOutcome) -> Void) {
        lock.lock()
        if let terminalStatus {
            lock.unlock(); completion(terminalStatus); return
        }
        if choiceConsumed {
            lock.unlock(); completion(.alreadyInProgress); return
        }
        guard let confirm = session.checkedConfirm else {
            lock.unlock(); completion(.unavailableTerminal); return
        }
        if let outcome = session.recheckWindows() {
            choiceConsumed = true; terminalStatus = outcome
            lock.unlock(); completion(outcome); return
        }
        guard let inputBytes = Self.decisionSigningInput(intent: session.intent, confirm: confirm, credentialID: payment.credentialID),
              let heldInput = HeldSigningInput(bytes: inputBytes),
              let window = translatedWindow(confirm: confirm) else {
            choiceConsumed = true; terminalStatus = .unavailableTerminal
            lock.unlock(); completion(.unavailableTerminal); return
        }
        // Atomic shared-session claim BEFORE any signer entry. A second
        // owner over this session fails here with unavailable status.
        guard session.claimSigningOwnership() else {
            choiceConsumed = true; terminalStatus = .unavailableTerminal
            lock.unlock(); completion(.unavailableTerminal); return
        }
        let held = HeldReview(
            sessionID: payment.sessionID, generation: payment.generation, target: payment.target, scope: payment.scope,
            attemptID: session.intent.attempt.operationID, credentialID: payment.credentialID, epoch: payment.epoch,
            keyRef: payment.keyRef, expectedPaymentPoint: payment.expectedPaymentPoint, signingInput: heldInput,
            qualification: .qualified, validFromMS: window.from, validUntilMSExclusive: window.until)
        let binding = QualifiedSessionBinding(held: held)
        let gated = GatedSigner(session: session, inner: signer)
        let core = StrictNativeCoreSession(held: held, binding: binding, signer: gated, clock: clock)
        coreSession = core
        choiceConsumed = true
        // The system adapter starts asynchronous work and returns immediately.
        // Retirement cannot interleave between the gate and that handoff.
        core.confirm { [weak self] outcome in
            let deliver: @Sendable () -> Void = { [weak self] in
                self?.publish(outcome, completion: completion)
            }
            if let queue { queue.async(execute: deliver) } else { deliver() }
        }
        lock.unlock()
    }

    private func publish(_ outcome: StrictSessionOutcome, completion: (StrictSessionOutcome) -> Void) {
        lock.lock(); defer { lock.unlock() }
        session.finishSigning()
        let result = terminalStatus ?? session.recheckWindows() ?? outcome
        if case .signed = result {
            terminalStatus = .terminal(.signed)
        } else {
            terminalStatus = result
        }
        // Never cache the signature. Retirement either wins before this
        // critical section or observes an already delivered result.
        completion(result)
    }

    /// Decline: no signer call. After a signed delivery, returns
    /// terminal STATUS only (never cached bytes).
    @discardableResult
    public func chooseDecline() -> StrictSessionOutcome {
        lock.lock(); defer { lock.unlock() }
        if let terminalStatus { return terminalStatus }
        if choiceConsumed { return .alreadyInProgress }
        let outcome = session.decline()
        if outcome == .alreadyInProgress { return outcome }
        choiceConsumed = true
        terminalStatus = outcome
        return outcome
    }

    /// Lifecycle invalidation: one terminal decision across owner,
    /// session and core slot. Recorded before any later publication.
    public func invalidate(reason: StrictTerminalReason) {
        lock.lock()
        let core = coreSession
        choiceConsumed = true
        if terminalStatus == nil { terminalStatus = .terminal(reason) }
        session.invalidate(reason: reason)
        lock.unlock()
        core?.cancel(reason: reason)
    }

    /// Invert each rounded upper bound at the last acceptable Bank
    /// millisecond, subtract both read errors, then convert to local ticks.
    private func translatedWindow(confirm: CheckedBankReviewConfirm) -> (from: Int64, until: Int64)? {
        let anchors = session.anchorSnapshot
        let policy = session.held.clockPolicy
        let (expiry, overflow) = confirm.attempt.expiresAt.multipliedReportingOverflow(by: 1000)
        guard !overflow, let now = clock.nowMilliseconds(), let begin = session.checkedBegin else { return nil }
        func cutoff(_ anchor: Int64?, _ issued: BankClock, _ end: Int64) -> Int64? {
            guard let anchor, now >= anchor else { return nil }
            let budget = min(expiry, end) - issued.hi - 1
            guard budget >= 0 else { return nil }
            let (scaled, o1) = budget.multipliedReportingOverflow(by: policy.maxBankAdvanceDenominator)
            guard !o1 else { return nil }
            var ms = scaled / policy.maxBankAdvanceNumerator
            for error in [policy.readErrorMS, policy.quantizationMS] {
                guard error <= ms / 2 else { return nil }
                ms -= error * 2
            }
            let (ticks, o2) = ms.multipliedReportingOverflow(by: policy.minTickRatePerSecond)
            let (endTick, o3) = anchor.addingReportingOverflow(ticks / 1000 + 1)
            return o2 || o3 ? nil : endTick
        }
        guard let first = cutoff(anchors.begin, begin.issued, begin.expiresAtMS),
              let second = cutoff(anchors.confirm, confirm.issued, confirm.expiresAtMS) else { return nil }
        return (now, min(first, second))
    }
}

extension StrictSessionOutcome {
    static var unavailableTerminal: StrictSessionOutcome { .terminal(.unavailable) }
}

extension BankReviewSession {
    func clockForOwner() -> StrictMonotonicClockMS { clock }
}
