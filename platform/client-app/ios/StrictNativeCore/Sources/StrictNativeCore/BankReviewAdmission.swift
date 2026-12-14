import CryptoKit
import Foundation

/// Exact held record reference `{id,digest}` for ReviewAdmission bindings.
public struct BankRecordRef: Sendable, Equatable {
    public let id: String
    public let digest: String
    public init(id: String, digest: String) { self.id = id; self.digest = digest }
}

/// Bank clock interval `{sourceId,lo,hi}` in milliseconds (inclusive).
public struct BankClock: Sendable, Equatable {
    public let sourceID: String
    public let lo: Int64
    public let hi: Int64
    public init(sourceID: String, lo: Int64, hi: Int64) { self.sourceID = sourceID; self.lo = lo; self.hi = hi }
}

/// Held monotonic-clock policy for first-send elapsed bounds. All fields
/// are independently held policy facts; a missing/unbounded policy (any
/// non-positive rate/advance component, negative errors, or interval
/// width above the held maximum) makes elapsed proofs unavailable.
public struct BankClockPolicy: Sendable, Equatable {
    public var maxIntervalWidthMS: Int64
    public var readErrorMS: Int64
    public var quantizationMS: Int64
    public var minTickRatePerSecond: Int64
    /// Worst-case Bank-clock advance factor as exact numerator/denominator.
    public var maxBankAdvanceNumerator: Int64
    public var maxBankAdvanceDenominator: Int64
    public init(maxIntervalWidthMS: Int64, readErrorMS: Int64, quantizationMS: Int64, minTickRatePerSecond: Int64, maxBankAdvanceNumerator: Int64, maxBankAdvanceDenominator: Int64) {
        self.maxIntervalWidthMS = maxIntervalWidthMS
        self.readErrorMS = readErrorMS
        self.quantizationMS = quantizationMS
        self.minTickRatePerSecond = minTickRatePerSecond
        self.maxBankAdvanceNumerator = maxBankAdvanceNumerator
        self.maxBankAdvanceDenominator = maxBankAdvanceDenominator
    }
    var isBounded: Bool {
        maxIntervalWidthMS >= 0 && readErrorMS >= 0 && quantizationMS >= 0
            && minTickRatePerSecond >= 1 && maxBankAdvanceNumerator >= 1 && maxBankAdvanceDenominator >= 1
            && maxBankAdvanceNumerator >= maxBankAdvanceDenominator
    }
}

/// Independently held ReviewAdmission context. Every pin, reference and
/// policy fact is caller-supplied; nothing is taken from offered tokens.
/// The session binds to an already checked Intent, never re-parsed.
public struct HeldBankReviewContext: Sendable {
    public var expectedBeginCommitment: String
    public var expectedConfirmCommitment: String
    public var expectedKid: String
    public var reviewPublicPoint: Data
    public var expectedAttesterID: String
    public var expectedFloorDigest: String
    public var expectedEnrollmentRecord: BankRecordRef
    public var expectedQualification: BankRecordRef
    public var clockPolicy: BankClockPolicy
    /// Pinned Bank review authority (same for both grants): expected
    /// Bank/endpoint identity, attester audience, scope, purpose, key
    /// and event grant. Scope must equal the checked Intent Scope.
    public var expectedBankID: String
    public var expectedBankOrigin: String
    public var expectedScope: BankScope
    public var expectedPurpose: String
    /// Pinned Bank clock source ID; both issued intervals must use it.
    public var expectedClockSourceID: String
    /// Recorded causal edge Begin->Confirm (session-internal ordering
    /// evidence). Required only when intervals overlap without
    /// `begin.hi <= confirm.lo`; disjoint reversal never passes.
    public var hasBeginConfirmCausalEdge: Bool
    public init(expectedBeginCommitment: String, expectedConfirmCommitment: String, expectedKid: String, reviewPublicPoint: Data, expectedAttesterID: String, expectedFloorDigest: String, expectedEnrollmentRecord: BankRecordRef, expectedQualification: BankRecordRef, clockPolicy: BankClockPolicy, expectedBankID: String, expectedBankOrigin: String, expectedScope: BankScope, expectedPurpose: String = "ohpp.pc1.review-admission", expectedClockSourceID: String, hasBeginConfirmCausalEdge: Bool = false) {
        self.expectedBeginCommitment = expectedBeginCommitment
        self.expectedConfirmCommitment = expectedConfirmCommitment
        self.expectedKid = expectedKid
        self.reviewPublicPoint = Data(reviewPublicPoint)
        self.expectedAttesterID = expectedAttesterID
        self.expectedFloorDigest = expectedFloorDigest
        self.expectedEnrollmentRecord = expectedEnrollmentRecord
        self.expectedQualification = expectedQualification
        self.clockPolicy = clockPolicy
        self.expectedBankID = expectedBankID
        self.expectedBankOrigin = expectedBankOrigin
        self.expectedScope = expectedScope
        self.expectedPurpose = expectedPurpose
        self.expectedClockSourceID = expectedClockSourceID
        self.hasBeginConfirmCausalEdge = hasBeginConfirmCausalEdge
    }
    /// Absolute v5 width cap: a held policy above 2000 ms is unbounded.
    var isBounded: Bool { clockPolicy.isBounded && clockPolicy.maxIntervalWidthMS <= 2000 }
}

public enum BankReviewRefusal: Sendable, Equatable {
    case malformed
    case wrongPurpose
    case signatureInvalid
    case pinMismatch
    case bindingMismatch
    case attemptMismatch
    case digestMismatch
    case outsideWindow
    case anchorMissing
    case unavailable
    case alreadyTerminal
}

public enum BankReviewUnsupported: Sendable, Equatable {
    case unknownVersion
}

/// Checked Begin grant: retained originals and exact bound facts only.
public struct CheckedBankReviewBegin: Sendable {
    public let original: Data
    public let commitment: String
    public let attempt: BankAttempt
    public let intentDigest: String
    public let floorDigest: String
    public let enrollmentRecord: BankRecordRef
    public let qualification: BankRecordRef
    public let attesterID: String
    public let sessionNonce: String
    public let callNonce: String
    public let issued: BankClock
    public let expiresAtMS: Int64
    fileprivate init(original: Data, commitment: String, attempt: BankAttempt, intentDigest: String, floorDigest: String, enrollmentRecord: BankRecordRef, qualification: BankRecordRef, attesterID: String, sessionNonce: String, callNonce: String, issued: BankClock, expiresAtMS: Int64) {
        self.original = Data(original); self.commitment = commitment; self.attempt = attempt
        self.intentDigest = intentDigest; self.floorDigest = floorDigest
        self.enrollmentRecord = enrollmentRecord; self.qualification = qualification
        self.attesterID = attesterID; self.sessionNonce = sessionNonce; self.callNonce = callNonce
        self.issued = issued; self.expiresAtMS = expiresAtMS
    }
}

/// Checked Confirm grant: Begin facts plus the exact Begin binding.
public struct CheckedBankReviewConfirm: Sendable {
    public let original: Data
    public let commitment: String
    public let attempt: BankAttempt
    public let intentDigest: String
    public let floorDigest: String
    public let enrollmentRecord: BankRecordRef
    public let qualification: BankRecordRef
    public let attesterID: String
    public let sessionNonce: String
    public let callNonce: String
    public let beginDigest: String
    public let issued: BankClock
    public let expiresAtMS: Int64
    fileprivate init(original: Data, commitment: String, attempt: BankAttempt, intentDigest: String, floorDigest: String, enrollmentRecord: BankRecordRef, qualification: BankRecordRef, attesterID: String, sessionNonce: String, callNonce: String, beginDigest: String, issued: BankClock, expiresAtMS: Int64) {
        self.original = Data(original); self.commitment = commitment; self.attempt = attempt
        self.intentDigest = intentDigest; self.floorDigest = floorDigest
        self.enrollmentRecord = enrollmentRecord; self.qualification = qualification
        self.attesterID = attesterID; self.sessionNonce = sessionNonce; self.callNonce = callNonce
        self.beginDigest = beginDigest; self.issued = issued; self.expiresAtMS = expiresAtMS
    }
}

public enum BankReviewBeginResult: Sendable {
    case admitted(CheckedBankReviewBegin)
    case refused(reason: BankReviewRefusal)
    case unsupported(reason: BankReviewUnsupported)
}
public enum BankReviewConfirmResult: Sendable {
    case admitted(CheckedBankReviewConfirm)
    case refused(reason: BankReviewRefusal)
    case unsupported(reason: BankReviewUnsupported)
}

/// Monotonic pending session phases. `terminal` carries the first
/// terminal reason; it never changes thereafter.
public enum BankReviewPhase: Sendable, Equatable {
    /// No Begin admitted yet (Begin first-send may or may not be recorded).
    case reviewing
    /// Begin admitted; Confirm not yet sent (choice not consumed).
    case beginAdmitted
    /// Confirm first-send recorded; response in flight (choice consumed -
    /// competing decline/confirm are busy, lifecycle still terminates).
    case confirmInFlight
    /// Confirm admitted; explicit local decline remains available.
    case confirmAdmitted
    case terminal(StrictTerminalReason)
}

/// Exact outgoing request bound to a first-send anchor. The anchor is
/// minted only together with this value, immediately before first send.
public struct BankReviewRequestBinding: Sendable, Equatable {
    public let sessionToken: String
    public let requestID: String
    public let attemptID: String
    public let operationID: String
    public let phase: String
    public let sessionNonce: String
    public let callNonce: String
    public let intentDigest: String
    public let requestBytes: Data
    public init(sessionToken: String, requestID: String, attemptID: String, operationID: String, phase: String, sessionNonce: String, callNonce: String, intentDigest: String, requestBytes: Data) {
        self.sessionToken = sessionToken; self.requestID = requestID; self.attemptID = attemptID
        self.operationID = operationID; self.phase = phase
        self.sessionNonce = sessionNonce; self.callNonce = callNonce
        self.intentDigest = intentDigest; self.requestBytes = Data(requestBytes)
    }
}

/// Positive continuity input. Unknown means continuity cannot be
/// established (treat as unavailable), never as continuous.
public enum BankReviewContinuity: Sendable, Equatable {
    case foregroundContinuous
    case unknown
    case interrupted
}

/// Pure host Begin/Confirm admission plus the monotonic pending session.
///
/// Anchors are request-shaped: `recordBeginFirstSend(binding:)` /
/// `recordConfirmFirstSend(binding:)` mint one immutable binding
/// (opaque session token, request/attempt/operation identity, phase,
/// outgoing session/call nonces, intent digest, exact request bytes)
/// together with the monotonic reading, immediately before first send.
/// Responses are admitted only against that binding; identical
/// retransmissions return the stored admission. Missing/mismatched
/// anchors, continuity loss, exit or revocation terminate the session.
/// Decline is the one consumed choice: terminal from reviewing /
/// beginAdmitted / confirmAdmitted, busy while Confirm is in flight.
public final class BankReviewSession: @unchecked Sendable {
    public let intent: CheckedBankIntent
    public let held: HeldBankReviewContext
    let clock: StrictMonotonicClockMS
    // Session, owner, signer handoff and publication share this boundary.
    // A synchronous completion can re-enter retirement on the same thread.
    let lock = NSRecursiveLock()
    private var phase: BankReviewPhase = .reviewing
    private var beginBinding: BankReviewRequestBinding?
    private var beginAnchor: Int64?
    private var confirmBinding: BankReviewRequestBinding?
    private var confirmAnchor: Int64?
    private var storedBegin: CheckedBankReviewBegin?
    private var storedConfirm: CheckedBankReviewConfirm?
    private var expectedSessionToken: String?
    private var signingOwnerClaimed = false
    private var signingFinished = false

    func finishSigning() {
        lock.lock(); defer { lock.unlock() }
        signingFinished = true
    }
    // No optimistic default: continuity is unproven until the holder
    // positively supplies .foregroundContinuous via setContinuity.
    private var continuity: BankReviewContinuity = .unknown

    public init(intent: CheckedBankIntent, held: HeldBankReviewContext, clock: StrictMonotonicClockMS) {
        self.intent = intent
        self.held = held
        self.clock = clock
    }

    /// Atomic per-session owner claim: first caller wins for the
    /// session's recorded identity; later claims fail. Used by the
    /// native owner so two wrappers cannot both consume the choice.
    public func claimSigningOwnership() -> Bool {
        lock.lock(); defer { lock.unlock() }
        if isTerminal { return false }
        guard phase == .confirmAdmitted, !signingOwnerClaimed else { return false }
        signingOwnerClaimed = true
        return true
    }
    public var hasClaimedSigningOwnership: Bool {
        lock.lock(); defer { lock.unlock() }; return signingOwnerClaimed
    }
    /// Locked snapshot of original first-send anchors for deadline derivation.
    public var anchorSnapshot: (begin: Int64?, confirm: Int64?) {
        lock.lock(); defer { lock.unlock() }; return (beginAnchor, confirmAnchor)
    }

    public var currentPhase: BankReviewPhase {
        lock.lock(); defer { lock.unlock() }; return phase
    }
    public var checkedBegin: CheckedBankReviewBegin? {
        lock.lock(); defer { lock.unlock() }; return storedBegin
    }
    public var checkedConfirm: CheckedBankReviewConfirm? {
        lock.lock(); defer { lock.unlock() }; return storedConfirm
    }

    private func terminalOutcome(for reason: StrictTerminalReason) -> StrictSessionOutcome {
        switch reason {
        case .declined: return .declined
        case .refused: return .refused
        default: return .terminal(reason)
        }
    }
    private func terminate(_ reason: StrictTerminalReason) {
        if case .terminal = phase { return }
        phase = .terminal(reason)
    }
    private var isTerminal: Bool { if case .terminal = phase { return true }; return false }

    /// Synchronous first-terminal lifecycle invalidation. checked
    /// originals stay available for custody; no new authority follows.
    public func invalidate(reason: StrictTerminalReason) {
        lock.lock(); defer { lock.unlock() }
        terminate(reason)
    }
    /// Convenience lifecycle inputs (pure host events; no wiring here).
    public func interrupt() { invalidate(reason: .interrupted) }
    public func exit() { invalidate(reason: .interrupted) }
    public func revoke() { invalidate(reason: .revoked) }
    /// Record continuity. Unknown/interrupted while any grant is in
    /// flight terminates unavailable/interrupted immediately.
    public func setContinuity(_ value: BankReviewContinuity) {
        lock.lock(); defer { lock.unlock() }
        continuity = value
        if isTerminal { return }
        switch value {
        case .foregroundContinuous: break
        case .unknown:
            if !(phase == .reviewing && storedBegin == nil && beginBinding == nil) { terminate(.unavailable) }
        case .interrupted: terminate(.interrupted)
        }
    }
    private func continuityFailure() -> BankReviewRefusal? {
        switch continuity {
        case .foregroundContinuous: return nil
        case .unknown: return .unavailable
        case .interrupted: return .unavailable
        }
    }

    /// Canonical JCS outgoing bodies (frozen route shapes, no new wire
    /// definition): Begin {intentDigest,sessionNonce,v:1}; Confirm
    /// {beginDigest,intentDigest,sessionNonce,callNonce,v:1}, keys sorted.
    static func canonicalBeginRequestBytes(intentDigest: String, sessionNonce: String) -> Data {
        Data("{\"intentDigest\":\"\(intentDigest)\",\"sessionNonce\":\"\(sessionNonce)\",\"v\":1}".utf8)
    }
    static func canonicalConfirmRequestBytes(beginDigest: String, intentDigest: String, sessionNonce: String, callNonce: String) -> Data {
        Data("{\"beginDigest\":\"\(beginDigest)\",\"callNonce\":\"\(callNonce)\",\"intentDigest\":\"\(intentDigest)\",\"sessionNonce\":\"\(sessionNonce)\",\"v\":1}".utf8)
    }
    /// Opaque scoped receipt for one recorded binding (SHA-256 over a
    /// domain-framed tuple of the immutable identity + exact bytes).
    static func bindingReceipt(_ b: BankReviewRequestBinding) -> String {
        func lp(_ v: String) -> String { "\(v.utf8.count):\(v)" }
        let framed = ["ohpp.pc1.review-binding-receipt", b.sessionToken, b.requestID, b.attemptID, b.operationID, b.phase, lp(b.sessionNonce), lp(b.callNonce), b.intentDigest, Data(b.requestBytes).base64EncodedString()]
            .joined(separator: "|")
        return Data(SHA256.hash(data: Data(framed.utf8))).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    private func validBindingShape(_ b: BankReviewRequestBinding, phase expectedPhase: String) -> Bool {
        !b.sessionToken.isEmpty
            && BankIntentAdmission.isID(b.sessionToken)
            && b.requestID == intent.attempt.requestID
            && b.attemptID == intent.attempt.operationID
            && b.operationID == intent.attempt.operationID
            && b.phase == expectedPhase
            && BankIntentAdmission.isD32OrNonce(b.sessionNonce)
            && BankIntentAdmission.isD32OrNonce(b.callNonce)
            && b.intentDigest == intent.intentCommitment
            && !b.requestBytes.isEmpty
            && b.requestBytes.count <= 24 * 1024
    }

    public func recordBeginFirstSend(binding: BankReviewRequestBinding) -> Bool {
        lock.lock(); defer { lock.unlock() }
        if isTerminal { return false }
        guard case .reviewing = phase, storedBegin == nil, beginBinding == nil else { return false }
        guard binding.phase == "begin", binding.callNonce == binding.sessionNonce,
              validBindingShape(binding, phase: "begin"),
              binding.requestBytes == Self.canonicalBeginRequestBytes(intentDigest: binding.intentDigest, sessionNonce: binding.sessionNonce) else {
            terminate(.refused); return false
        }
        guard held.isBounded, continuity == .foregroundContinuous, let now = clock.nowMilliseconds() else {
            terminate(.unavailable); return false
        }
        expectedSessionToken = binding.sessionToken
        beginBinding = binding; beginAnchor = now
        return true
    }

    public func recordConfirmFirstSend(binding: BankReviewRequestBinding) -> Bool {
        lock.lock(); defer { lock.unlock() }
        if isTerminal { return false }
        guard case .beginAdmitted = phase, let begin = storedBegin,
              confirmBinding == nil, confirmAnchor == nil else { return false }
        guard binding.phase == "confirm", binding.callNonce != binding.sessionNonce,
              binding.sessionNonce == begin.sessionNonce,
              binding.intentDigest == begin.intentDigest,
              binding.sessionToken == expectedSessionToken,
              binding.requestBytes == Self.canonicalConfirmRequestBytes(beginDigest: begin.commitment, intentDigest: binding.intentDigest, sessionNonce: binding.sessionNonce, callNonce: binding.callNonce),
              validBindingShape(binding, phase: "confirm") else {
            terminate(.refused); return false
        }
        // Gate the initial Confirm choice on a still-valid Begin.
        if let failure = elapsedFailure(anchor: beginAnchor, issued: begin.issued, expiresAtMS: begin.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
            terminate(failure == .outsideWindow ? .expired : .unavailable); return false
        }
        if let failure = continuityFailure() {
            terminate(failure == .outsideWindow ? .expired : .unavailable); return false
        }
        guard held.isBounded, let now = clock.nowMilliseconds() else {
            terminate(.unavailable); return false
        }
        confirmBinding = binding; confirmAnchor = now
        phase = .confirmInFlight
        return true
    }

    private func bindingMatches(_ binding: BankReviewRequestBinding?, parsed: ParsedFacts) -> Bool {
        guard let b = binding else { return false }
        return b.requestID == parsed.requestID && b.attemptID == parsed.attemptID && b.operationID == parsed.operationID
            && b.sessionNonce == parsed.sessionNonce && b.callNonce == parsed.callNonce
            && b.intentDigest == parsed.intentDigest
    }
    private struct ParsedFacts {
        let requestID: String; let attemptID: String; let operationID: String
        let sessionNonce: String; let callNonce: String; let intentDigest: String
    }

    public func admitBegin(original: Data, callbackBinding: BankReviewRequestBinding, authenticatedPin: String? = nil) -> BankReviewBeginResult {
        lock.lock(); defer { lock.unlock() }
        if isTerminal { return .refused(reason: .alreadyTerminal) }
        // Only the separate authenticated exchange may supply a late pin.
        // A pre-provisioned pin is immutable and always takes precedence.
        var authority = held
        if let pin = authenticatedPin {
            guard BankIntentAdmission.isD32OrNonce(pin),
                  authority.expectedBeginCommitment.isEmpty || authority.expectedBeginCommitment == pin,
                  storedBegin == nil || storedBegin?.commitment == pin else {
                terminate(.refused); return .refused(reason: .pinMismatch)
            }
            authority.expectedBeginCommitment = pin
        }
        if let stored = storedBegin {
            // Identical retransmission: exact binding/receipt required,
            // and the original-anchor window re-proved under lock.
            guard original == stored.original, let b = beginBinding,
                  callbackBinding == b else {
                terminate(.refused); return .refused(reason: .bindingMismatch)
            }
            if let failure = elapsedFailure(anchor: beginAnchor, issued: stored.issued, expiresAtMS: stored.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            if continuityFailure() != nil { terminate(.unavailable); return .refused(reason: .unavailable) }
            return .admitted(stored)
        }
        guard case .reviewing = phase else { return .refused(reason: .alreadyTerminal) }
        guard beginBinding != nil, beginAnchor != nil else {
            terminate(.unavailable)
            return .refused(reason: .anchorMissing)
        }
        if let failure = continuityFailure() {
            terminate(.unavailable)
            return .refused(reason: failure)
        }
        let result = BankReviewAdmission.verifyBegin(original: original, intent: intent, held: authority)
        switch result {
        case .admitted(let checked):
            guard bindingMatches(beginBinding, parsed: ParsedFacts(requestID: checked.attempt.requestID, attemptID: checked.attempt.operationID, operationID: checked.attempt.operationID, sessionNonce: checked.sessionNonce, callNonce: checked.callNonce, intentDigest: checked.intentDigest)),
                  callbackBinding == beginBinding else {
                terminate(.refused); return .refused(reason: .bindingMismatch)
            }
            if let failure = elapsedFailure(anchor: beginAnchor, issued: checked.issued, expiresAtMS: checked.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            storedBegin = checked
            phase = .beginAdmitted
            return result
        case .refused(let reason):
            terminate(Self.terminalReason(for: reason))
            return result
        case .unsupported:
            terminate(.refused)
            return result
        }
    }

    public func admitConfirm(original: Data, callbackBinding: BankReviewRequestBinding, authenticatedPin: String? = nil) -> BankReviewConfirmResult {
        lock.lock(); defer { lock.unlock() }
        if isTerminal { return .refused(reason: .alreadyTerminal) }
        // Only the separate authenticated exchange may supply a late pin.
        // A pre-provisioned pin is immutable and always takes precedence.
        var authority = held
        if let pin = authenticatedPin {
            guard BankIntentAdmission.isD32OrNonce(pin),
                  authority.expectedConfirmCommitment.isEmpty || authority.expectedConfirmCommitment == pin,
                  storedConfirm == nil || storedConfirm?.commitment == pin else {
                terminate(.refused); return .refused(reason: .pinMismatch)
            }
            authority.expectedConfirmCommitment = pin
        }
        if let stored = storedConfirm {
            guard original == stored.original, let b = confirmBinding, let begin = storedBegin,
                  callbackBinding == b else {
                terminate(.refused); return .refused(reason: .bindingMismatch)
            }
            if let failure = elapsedFailure(anchor: beginAnchor, issued: begin.issued, expiresAtMS: begin.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            if let failure = elapsedFailure(anchor: confirmAnchor, issued: stored.issued, expiresAtMS: stored.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            if continuityFailure() != nil { terminate(.unavailable); return .refused(reason: .unavailable) }
            return .admitted(stored)
        }
        guard case .confirmInFlight = phase, let begin = storedBegin else {
            // Confirm before its first-send anchor on an ACTIVE session
            // is terminal (never alreadyTerminal-without-ending).
            switch phase {
            case .confirmInFlight, .confirmAdmitted: break
            default: terminate(.refused)
            }
            return .refused(reason: .alreadyTerminal)
        }
        guard confirmBinding != nil, confirmAnchor != nil else {
            terminate(.unavailable)
            return .refused(reason: .anchorMissing)
        }
        if let failure = continuityFailure() {
            terminate(.unavailable)
            return .refused(reason: failure)
        }
        if authority.expectedBeginCommitment.isEmpty { authority.expectedBeginCommitment = begin.commitment }
        let result = BankReviewAdmission.verifyConfirm(original: original, intent: intent, held: authority, begin: begin)
        switch result {
        case .admitted(let checked):
            guard bindingMatches(confirmBinding, parsed: ParsedFacts(requestID: checked.attempt.requestID, attemptID: checked.attempt.operationID, operationID: checked.attempt.operationID, sessionNonce: checked.sessionNonce, callNonce: checked.callNonce, intentDigest: checked.intentDigest)),
                  callbackBinding == confirmBinding else {
                terminate(.refused); return .refused(reason: .bindingMismatch)
            }
            if let failure = elapsedFailure(anchor: beginAnchor, issued: begin.issued, expiresAtMS: begin.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            if let failure = elapsedFailure(anchor: confirmAnchor, issued: checked.issued, expiresAtMS: checked.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
                terminate(failure == .outsideWindow ? .expired : .unavailable)
                return .refused(reason: failure)
            }
            storedConfirm = checked
            phase = .confirmAdmitted
            return result
        case .refused(let reason):
            terminate(Self.terminalReason(for: reason))
            return result
        case .unsupported:
            terminate(.refused)
            return result
        }
    }

    /// The one local choice. Terminal declined from reviewing /
    /// beginAdmitted / confirmAdmitted; busy (.alreadyInProgress)
    /// while Confirm is in flight; stored outcome when terminal.
    public func decline() -> StrictSessionOutcome {
        lock.lock(); defer { lock.unlock() }
        if case .terminal(let reason) = phase { return terminalOutcome(for: reason) }
        if case .confirmInFlight = phase { return .alreadyInProgress }
        // Shared signing claim governs Decline too: while an owner has
        // claimed the session (signing in flight past Bank admission),
        // a competing Decline is busy and cannot flip the phase.
        if signingOwnerClaimed { return signingFinished ? .terminal(.unavailable) : .alreadyInProgress }
        // Locked original-anchor recheck: an expired/unavailable grant
        // terminates with that reason instead of reporting declined.
        if let begin = storedBegin,
           let failure = elapsedFailure(anchor: beginAnchor, issued: begin.issued, expiresAtMS: begin.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
            let reason: StrictTerminalReason = failure == .outsideWindow ? .expired : .unavailable
            terminate(reason); return terminalOutcome(for: reason)
        }
        if let confirm = storedConfirm,
           let failure = elapsedFailure(anchor: confirmAnchor, issued: confirm.issued, expiresAtMS: confirm.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
            let reason: StrictTerminalReason = failure == .outsideWindow ? .expired : .unavailable
            terminate(reason); return terminalOutcome(for: reason)
        }
        if continuityFailure() != nil {
            // Pre-Begin reviewing with unproven continuity cannot report
            // a clean decline; once a grant exists this is unavailable.
            if storedBegin != nil { terminate(.unavailable); return terminalOutcome(for: .unavailable) }
            terminate(.unavailable); return terminalOutcome(for: .unavailable)
        }
        phase = .terminal(.declined)
        return .declined
    }

    /// Re-prove grant windows. Before Begin: unavailable outcome
    /// (never silent success). Terminal: stored outcome. In-flight:
    /// Begin proof only. Admitted: both proofs.
    public func recheckWindows() -> StrictSessionOutcome? {
        lock.lock(); defer { lock.unlock() }
        if case .terminal(let reason) = phase { return terminalOutcome(for: reason) }
        guard let begin = storedBegin else {
            terminate(.unavailable)
            return terminalOutcome(for: .unavailable)
        }
        if let failure = elapsedFailure(anchor: beginAnchor, issued: begin.issued, expiresAtMS: begin.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
            let reason: StrictTerminalReason = failure == .outsideWindow ? .expired : .unavailable
            terminate(reason); return terminalOutcome(for: reason)
        }
        if let confirm = storedConfirm,
           let failure = elapsedFailure(anchor: confirmAnchor, issued: confirm.issued, expiresAtMS: confirm.expiresAtMS, attemptExpiryMS: Self.attemptExpiryMS(intent.attempt)) {
            let reason: StrictTerminalReason = failure == .outsideWindow ? .expired : .unavailable
            terminate(reason); return terminalOutcome(for: reason)
        }
        if continuityFailure() != nil {
            terminate(.unavailable)
            return terminalOutcome(for: .unavailable)
        }
        return nil
    }

    private static func terminalReason(for refusal: BankReviewRefusal) -> StrictTerminalReason {
        switch refusal {
        case .outsideWindow: return .expired
        case .unavailable, .anchorMissing: return .unavailable
        default: return .refused
        }
    }
    private static func attemptExpiryMS(_ attempt: BankAttempt) -> Int64 {
        attempt.expiresAt.multipliedReportingOverflow(by: 1000).partialValue
    }
    private func elapsedFailure(anchor: Int64?, issued: BankClock, expiresAtMS: Int64, attemptExpiryMS: Int64) -> BankReviewRefusal? {
        guard let anchor else { return .unavailable }
        guard let now = clock.nowMilliseconds() else { return .unavailable }
        guard let upper = Self.elapsedUpperMS(anchor: anchor, now: now, policy: held.clockPolicy) else { return .unavailable }
        let (deadline, overflow) = issued.hi.addingReportingOverflow(upper)
        guard !overflow else { return .unavailable }
        if deadline < expiresAtMS && deadline < attemptExpiryMS { return nil }
        return .outsideWindow
    }

    static func elapsedUpperMS(anchor: Int64, now: Int64, policy: BankClockPolicy) -> Int64? {
        guard policy.isBounded, policy.maxIntervalWidthMS <= 2000, now >= anchor else { return nil }
        let (delta, overflow) = now.subtractingReportingOverflow(anchor)
        guard !overflow else { return nil }
        let num1 = delta.multipliedReportingOverflow(by: 1000)
        guard !num1.overflow else { return nil }
        var realMS = num1.partialValue / policy.minTickRatePerSecond
        if num1.partialValue % policy.minTickRatePerSecond != 0 { realMS += 1 }
        let (twoErr, o1) = policy.readErrorMS.multipliedReportingOverflow(by: 2)
        let (twoQuant, o2) = policy.quantizationMS.multipliedReportingOverflow(by: 2)
        guard !o1, !o2 else { return nil }
        let (withErr, o3) = realMS.addingReportingOverflow(twoErr)
        let (withQuant, o4) = withErr.addingReportingOverflow(twoQuant)
        guard !o3, !o4 else { return nil }
        let num2 = withQuant.multipliedReportingOverflow(by: policy.maxBankAdvanceNumerator)
        guard !num2.overflow else { return nil }
        var advanced = num2.partialValue / policy.maxBankAdvanceDenominator
        if num2.partialValue % policy.maxBankAdvanceDenominator != 0 { advanced += 1 }
        return advanced
    }
}

/// ReviewAdmission verification (frozen v5 R-04). Header role, pin,
/// signature (held review point), closed v1 grammar, checked-Intent
/// Attempt equality, held attester/floor/Ref bindings, Clock shape,
/// exact expiry formulae and phase/linkage rules for Confirm.
public enum BankReviewAdmission {
    private static let maxCompactBytes = 24 * 1024
    private static let maxHeaderBytes = 512
    private static let maxPayloadBytes = 16 * 1024
    private static let maxInteger: Int64 = 9007199254740991

    private struct ParsedReview {
        let attempt: BankAttempt
        let scope: BankScope
        let selection: BankSelection
        let intentDigest: String
        let floorDigest: String
        let enrollmentRecord: BankRecordRef
        let qualification: BankRecordRef
        let attesterID: String
        let sessionNonce: String
        let callNonce: String
        let beginDigest: String?
        let issued: BankClock
        let expiresAtMS: Int64
    }

    private enum Framing {
        case ready(owned: Data, parts: [Substring], payloadData: Data, signature: Data)
        case refused(BankReviewRefusal)
        case unsupported
    }

    private static func frame(_ original: Data, held: HeldBankReviewContext) -> Framing {
        guard original.count <= maxCompactBytes else { return .refused(.malformed) }
        let owned = Data(original)
        guard let text = String(data: owned, encoding: .utf8), text.allSatisfy({ $0.isASCII }) else { return .refused(.malformed) }
        let parts = text.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, parts.allSatisfy({ !$0.isEmpty }) else { return .refused(.malformed) }
        guard parts[0].count <= 683, parts[1].count <= 21846, parts[2].count <= 32768 else { return .refused(.malformed) }
        guard let headerData = BankIntentAdmission.decodeCanonicalShared(parts[0]), headerData.count <= maxHeaderBytes,
              let payloadData = BankIntentAdmission.decodeCanonicalShared(parts[1]), payloadData.count <= maxPayloadBytes,
              let signature = BankIntentAdmission.decodeCanonicalShared(parts[2]) else {
            return .refused(.malformed)
        }
        guard let headerGeneral = GeneralJSON.parse(headerData), GeneralJSON.reencode(headerGeneral) == headerData,
              let payloadGeneral = GeneralJSON.parse(payloadData), GeneralJSON.reencode(payloadGeneral) == payloadData else {
            return .refused(.malformed)
        }
        guard headerGeneral.fields?.count == 3,
              headerGeneral.stringField("alg") != nil, BankIntentAdmission.isID(headerGeneral.stringField("alg") ?? ""),
              headerGeneral.stringField("kid") != nil, BankIntentAdmission.isID(headerGeneral.stringField("kid") ?? ""),
              headerGeneral.stringField("typ") != nil, BankIntentAdmission.isID(headerGeneral.stringField("typ") ?? "") else {
            return .refused(.malformed)
        }
        guard let version = payloadGeneral.positiveVersion else { return .refused(.malformed) }
        guard version == 1 else { return .unsupported }
        guard headerGeneral.stringField("alg") == "ES256",
              headerGeneral.stringField("typ") == "ohpp.pc1.review-admission",
              headerGeneral.stringField("kid") == held.expectedKid,
              signature.count == 64 else {
            return .refused(.wrongPurpose)
        }
        guard let headerValue = BoundedJSON.parse(headerData), BoundedJSON.reencode(headerValue) == headerData,
              let payloadValue = BoundedJSON.parse(payloadData), BoundedJSON.reencode(payloadValue) == payloadData else {
            return .refused(.malformed)
        }
        return .ready(owned: owned, parts: parts, payloadData: payloadData, signature: signature)
    }

    private static func verifySignature(owned: Data, parts: [Substring], signature: Data, point: Data) -> Bool {
        guard let publicKey = try? P256.Signing.PublicKey(x963Representation: point),
              let esig = try? P256.Signing.ECDSASignature(rawRepresentation: signature) else { return false }
        let signingInput = Data("\(parts[0]).\(parts[1])".utf8)
        return publicKey.isValidSignature(esig, for: signingInput)
    }

    private static func parseClock(_ o: BoundedJSON.Value) -> BankClock? {
        guard Set(o.fields?.map({ $0.0 }) ?? []) == ["hi", "lo", "sourceId"],
              let hi = o.integerField("hi"), let lo = o.integerField("lo"),
              let source = o.stringField("sourceId"), BankIntentAdmission.isID(source),
              lo >= 0, hi >= lo else { return nil }
        return BankClock(sourceID: source, lo: lo, hi: hi)
    }
    private static func parseRef(_ o: BoundedJSON.Value) -> BankRecordRef? {
        guard Set(o.fields?.map({ $0.0 }) ?? []) == ["digest", "id"],
              let id = o.stringField("id"), BankIntentAdmission.isID(id),
              let digest = o.stringField("digest"), BankIntentAdmission.isD32OrNonce(digest) else { return nil }
        return BankRecordRef(id: id, digest: digest)
    }

    private static func parseReview(_ root: BoundedJSON.Value, phase: String) -> (ParsedReview, String)? {
        let expectedKeys: Set<String> = phase == "begin"
            ? ["v", "phase", "attempt", "intentDigest", "floorDigest", "enrollmentRecord", "qualification", "attesterId", "sessionNonce", "callNonce", "issued", "expiresAt"]
            : ["v", "phase", "attempt", "intentDigest", "floorDigest", "enrollmentRecord", "qualification", "attesterId", "sessionNonce", "callNonce", "issued", "expiresAt", "beginDigest"]
        guard Set(root.fields?.map({ $0.0 }) ?? []) == expectedKeys,
              root.stringField("phase") == phase,
              let attemptObj = root.objectField("attempt"),
              let attempt = BankIntentAdmission.parseAttemptShared(attemptObj),
              let intentDigest = root.stringField("intentDigest"), BankIntentAdmission.isD32OrNonce(intentDigest),
              let floor = root.stringField("floorDigest"), BankIntentAdmission.isD32OrNonce(floor),
              let enrollObj = root.objectField("enrollmentRecord"), let enrollRef = parseRef(enrollObj),
              let qualObj = root.objectField("qualification"), let qualRef = parseRef(qualObj),
              let attester = root.stringField("attesterId"), BankIntentAdmission.isID(attester),
              let sessionNonce = root.stringField("sessionNonce"), BankIntentAdmission.isD32OrNonce(sessionNonce),
              let callNonce = root.stringField("callNonce"), BankIntentAdmission.isD32OrNonce(callNonce),
              let issuedObj = root.objectField("issued"), let issued = parseClock(issuedObj),
              let expiresAt = root.integerField("expiresAt") else { return nil }
        var beginDigest: String? = nil
        if phase == "confirm" {
            guard let bd = root.stringField("beginDigest"), BankIntentAdmission.isD32OrNonce(bd) else { return nil }
            beginDigest = bd
        }
        let parsed = ParsedReview(attempt: attempt, scope: attempt.scope, selection: attempt.selection, intentDigest: intentDigest, floorDigest: floor,
                                  enrollmentRecord: enrollRef, qualification: qualRef, attesterID: attester,
                                  sessionNonce: sessionNonce, callNonce: callNonce, beginDigest: beginDigest,
                                  issued: issued, expiresAtMS: expiresAt)
        return (parsed, phase)
    }

    private static func clockWidthOK(_ clock: BankClock, held: HeldBankReviewContext) -> Bool {
        guard clock.sourceID == held.expectedClockSourceID else { return false }
        guard held.clockPolicy.maxIntervalWidthMS <= 2000 else { return false }
        let (width, overflow) = clock.hi.subtractingReportingOverflow(clock.lo)
        return !overflow && width >= 0 && width <= held.clockPolicy.maxIntervalWidthMS && width <= 2000
    }
    private static func attemptWindowMS(_ attempt: BankAttempt) -> (start: Int64, end: Int64)? {
        let startMS = attempt.issuedAt.multipliedReportingOverflow(by: 1000)
        let endMS = attempt.expiresAt.multipliedReportingOverflow(by: 1000)
        guard !startMS.overflow, !endMS.overflow else { return nil }
        return (startMS.partialValue, endMS.partialValue)
    }
    /// Full issuance interval inside [attemptStart, grantExpiry) and
    /// [attemptStart, attemptEnd): lo >= start and hi < both ends.
    private static func intervalInsideWindow(_ clock: BankClock, attempt: BankAttempt, grantExpiryMS: Int64) -> Bool {
        guard let w = attemptWindowMS(attempt) else { return false }
        return clock.lo >= w.start && clock.hi < grantExpiryMS && clock.hi < w.end
    }
    /// Full Attempt equality including Scope and complete Selection.
    private static func fullAttemptEqual(_ a: BankAttempt, _ b: BankAttempt) -> Bool {
        a.operationID == b.operationID && a.requestID == b.requestID && a.revision == b.revision
            && a.challenge == b.challenge && a.issuedAt == b.issuedAt && a.expiresAt == b.expiresAt
            && a.credentialID == b.credentialID && a.epoch == b.epoch && a.keyRef == b.keyRef
            && a.scope == b.scope && a.selection == b.selection
    }

    private static func authorityOK(parsed: ParsedReview, intent: CheckedBankIntent, held: HeldBankReviewContext) -> Bool {
        parsed.attempt.scope == held.expectedScope
            && parsed.scope == held.expectedScope
            && parsed.scope.bankID == held.expectedBankID
            && parsed.scope.bankOrigin == held.expectedBankOrigin
            && parsed.scope == intent.scope
            && parsed.selection == intent.selection
            && parsed.attempt.selection == intent.selection
            && held.expectedPurpose == "ohpp.pc1.review-admission"
            && held.expectedScope == intent.scope
            && held.expectedScope.bankID == held.expectedBankID
            && held.expectedScope.bankOrigin == held.expectedBankOrigin
    }

    public static func verifyBegin(original: Data, intent: CheckedBankIntent, held: HeldBankReviewContext) -> BankReviewBeginResult {
        switch frame(original, held: held) {
        case .refused(let reason): return .refused(reason: reason)
        case .unsupported: return .unsupported(reason: .unknownVersion)
        case .ready(let owned, let parts, let payloadData, let signature):
            let commitment = BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.review-admission", original: owned)
            guard commitment == held.expectedBeginCommitment else { return .refused(reason: .pinMismatch) }
            guard verifySignature(owned: owned, parts: parts, signature: signature, point: held.reviewPublicPoint) else { return .refused(reason: .signatureInvalid) }
            guard let payloadValue = BoundedJSON.parse(payloadData), let (parsed, _) = parseReview(payloadValue, phase: "begin") else {
                return .refused(reason: .malformed)
            }
            guard fullAttemptEqual(parsed.attempt, intent.attempt) else { return .refused(reason: .attemptMismatch) }
            guard authorityOK(parsed: parsed, intent: intent, held: held) else { return .refused(reason: .bindingMismatch) }
            guard parsed.intentDigest == intent.intentCommitment,
                  parsed.floorDigest == intent.floorDigest,
                  parsed.floorDigest == held.expectedFloorDigest,
                  parsed.enrollmentRecord == held.expectedEnrollmentRecord,
                  parsed.qualification == held.expectedQualification,
                  parsed.attesterID == held.expectedAttesterID else {
                return .refused(reason: .bindingMismatch)
            }
            guard parsed.callNonce == parsed.sessionNonce else { return .refused(reason: .bindingMismatch) }
            guard clockWidthOK(parsed.issued, held: held) else { return .refused(reason: .outsideWindow) }
            guard let w = attemptWindowMS(intent.attempt), parsed.expiresAtMS == w.end else {
                return .refused(reason: .outsideWindow)
            }
            guard intervalInsideWindow(parsed.issued, attempt: intent.attempt, grantExpiryMS: parsed.expiresAtMS) else {
                return .refused(reason: .outsideWindow)
            }
            let checked = CheckedBankReviewBegin(original: owned, commitment: commitment, attempt: parsed.attempt,
                intentDigest: parsed.intentDigest, floorDigest: parsed.floorDigest,
                enrollmentRecord: parsed.enrollmentRecord, qualification: parsed.qualification,
                attesterID: parsed.attesterID, sessionNonce: parsed.sessionNonce, callNonce: parsed.callNonce,
                issued: parsed.issued, expiresAtMS: parsed.expiresAtMS)
            return .admitted(checked)
        }
    }

    /// Test seam: identical code path to the session-internal verifier.
    static func verifyConfirmForTest(original: Data, intent: CheckedBankIntent, held: HeldBankReviewContext, begin: CheckedBankReviewBegin) -> BankReviewConfirmResult {
        verifyConfirm(original: original, intent: intent, held: held, begin: begin)
    }

    /// Session-internal Confirm verification: the Begin argument is the
    /// session's own checked Begin (fileprivate construction); the
    /// caller must also match the outgoing request binding (session
    /// does this before calling). Re-establishes Begin authority facts.
    static func verifyConfirm(original: Data, intent: CheckedBankIntent, held: HeldBankReviewContext, begin: CheckedBankReviewBegin) -> BankReviewConfirmResult {
        switch frame(original, held: held) {
        case .refused(let reason): return .refused(reason: reason)
        case .unsupported: return .unsupported(reason: .unknownVersion)
        case .ready(let owned, let parts, let payloadData, let signature):
            let commitment = BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.review-admission", original: owned)
            guard commitment == held.expectedConfirmCommitment else { return .refused(reason: .pinMismatch) }
            guard verifySignature(owned: owned, parts: parts, signature: signature, point: held.reviewPublicPoint) else { return .refused(reason: .signatureInvalid) }
            guard let payloadValue = BoundedJSON.parse(payloadData), let (parsed, _) = parseReview(payloadValue, phase: "confirm") else {
                return .refused(reason: .malformed)
            }
            // Same authority re-established for Begin under this context:
            // Begin facts must still satisfy this held authority/intent.
            guard fullAttemptEqual(begin.attempt, intent.attempt),
                  begin.attempt.scope == held.expectedScope,
                  begin.attempt.selection == intent.selection,
                  begin.intentDigest == intent.intentCommitment,
                  begin.floorDigest == intent.floorDigest,
                  begin.floorDigest == held.expectedFloorDigest,
                  begin.enrollmentRecord == held.expectedEnrollmentRecord,
                  begin.qualification == held.expectedQualification,
                  begin.attesterID == held.expectedAttesterID,
                  begin.commitment == held.expectedBeginCommitment,
                  held.expectedScope == intent.scope,
                  held.expectedPurpose == "ohpp.pc1.review-admission" else {
                return .refused(reason: .bindingMismatch)
            }
            guard fullAttemptEqual(parsed.attempt, intent.attempt) else { return .refused(reason: .attemptMismatch) }
            guard authorityOK(parsed: parsed, intent: intent, held: held) else { return .refused(reason: .bindingMismatch) }
            guard fullAttemptEqual(parsed.attempt, begin.attempt),
                  parsed.intentDigest == begin.intentDigest,
                  parsed.floorDigest == begin.floorDigest,
                  parsed.enrollmentRecord == begin.enrollmentRecord,
                  parsed.qualification == begin.qualification,
                  parsed.attesterID == begin.attesterID,
                  parsed.sessionNonce == begin.sessionNonce,
                  parsed.intentDigest == intent.intentCommitment,
                  parsed.floorDigest == intent.floorDigest,
                  parsed.floorDigest == held.expectedFloorDigest,
                  parsed.enrollmentRecord == held.expectedEnrollmentRecord,
                  parsed.qualification == held.expectedQualification,
                  parsed.attesterID == held.expectedAttesterID else {
                return .refused(reason: .bindingMismatch)
            }
            guard let beginDigest = parsed.beginDigest, beginDigest == begin.commitment else {
                return .refused(reason: .digestMismatch)
            }
            guard parsed.callNonce != parsed.sessionNonce else { return .refused(reason: .bindingMismatch) }
            guard clockWidthOK(parsed.issued, held: held) else { return .refused(reason: .outsideWindow) }
            let (plus30, overflowAdd) = parsed.issued.hi.addingReportingOverflow(30000)
            guard !overflowAdd else { return .refused(reason: .outsideWindow) }
            let expectedExpiry = min(begin.expiresAtMS, plus30)
            guard parsed.expiresAtMS == expectedExpiry else { return .refused(reason: .outsideWindow) }
            guard intervalInsideWindow(parsed.issued, attempt: intent.attempt, grantExpiryMS: parsed.expiresAtMS) else {
                return .refused(reason: .outsideWindow)
            }
            // Order: pass if begin.hi <= confirm.lo; definitely reversed
            // if begin.lo > confirm.hi; overlapping otherwise requires
            // the recorded causal edge. Disjoint reversal never passes.
            let ordered: Bool
            if begin.issued.hi <= parsed.issued.lo { ordered = true }
            else if begin.issued.lo > parsed.issued.hi { ordered = false }
            else { ordered = held.hasBeginConfirmCausalEdge }
            guard ordered else { return .refused(reason: .outsideWindow) }
            let checked = CheckedBankReviewConfirm(original: owned, commitment: commitment, attempt: parsed.attempt,
                intentDigest: parsed.intentDigest, floorDigest: parsed.floorDigest,
                enrollmentRecord: parsed.enrollmentRecord, qualification: parsed.qualification,
                attesterID: parsed.attesterID, sessionNonce: parsed.sessionNonce, callNonce: parsed.callNonce,
                beginDigest: beginDigest, issued: parsed.issued, expiresAtMS: parsed.expiresAtMS)
            return .admitted(checked)
        }
    }
}
