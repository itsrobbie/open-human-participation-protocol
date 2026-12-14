import XCTest
@testable import StrictNativeCore

/// Host tests for the native owner binding. Signing uses only the
/// recording test double; no Security operation occurs. Positives use
/// frozen appendix originals and pin the exact Decision preimage.
final class BankReviewOwnerTests: XCTestCase {
    private func checkedIntent() -> CheckedBankIntent {
        guard case .admitted(let c) = BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: IntentFixture.expectedContext()) else {
            XCTFail("intent"); fatalError("unreachable")
        }
        return c
    }
    private func beginBinding() -> BankReviewRequestBinding {
        BankReviewRequestBinding(sessionToken: "host-session-1", requestID: "fixture-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "begin", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: BankReviewSession.canonicalBeginRequestBytes(intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ"))
    }
    private func confirmBinding() -> BankReviewRequestBinding {
        BankReviewRequestBinding(sessionToken: "host-session-1", requestID: "fixture-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "confirm", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: BankReviewSession.canonicalConfirmRequestBytes(beginDigest: "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU"))
    }
    private func admittedSession(clock: StrictMonotonicClockMS, withConfirm: Bool = true, context: HeldBankReviewContext = ReviewFixture.heldContext()) -> BankReviewSession {
        let s = BankReviewSession(intent: checkedIntent(), held: context, clock: clock)
        s.setContinuity(.foregroundContinuous)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { fatalError("begin") }
        if withConfirm {
            XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
            guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { fatalError("confirm") }
        }
        return s
    }
    private func payment(qualification: KeyQualification = .qualified, keyRef: String? = nil, point: Data? = nil, credentialID: String? = nil) -> HeldPaymentFacts {
        HeldPaymentFacts(sessionID: "owner-session-1", generation: 1, target: "https://bank.test", scope: "demo-isolated/test-bank", credentialID: credentialID ?? "test-credential", epoch: 1, keyRef: keyRef ?? "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I", expectedPaymentPoint: point ?? OwnerFixture.paymentPoint(), qualification: qualification)
    }
    private func owner(clock: TestMonotonicClock, signer: RecordingSigner, withConfirm: Bool = true, pay: HeldPaymentFacts? = nil) -> BankReviewOwner? {
        BankReviewOwner.prepare(session: admittedSession(clock: clock, withConfirm: withConfirm), payment: pay ?? payment(), signer: signer)
    }

    func testPrepareSnapshotExactFromCheckedIntent() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o = owner(clock: clock, signer: signer, withConfirm: false) else { return XCTFail("prepare must succeed") }
        XCTAssertEqual(o.snapshot.heading, "Review payment")
        XCTAssertEqual(o.snapshot.confirmLabel, "Confirm payment")
        XCTAssertEqual(o.snapshot.declineLabel, "Decline payment")
        XCTAssertEqual(o.snapshot.fields.map(\.value), [
            "Demo Bank (https://bank.test)", "Immediate transfer", "TEST-PAYER-01",
            "Demo Supplier", "TEST-DEST-0017", "GBP 12.34", "GBP 0.00", "GBP 12.34",
            "FIX-17", "Execute now, once", "1",
        ])
        XCTAssertEqual(o.snapshot.fields, checkedIntent().displayFields, "snapshot copied verbatim, nothing reformatted")
        XCTAssertEqual(signer.calls.count, 0)
    }

    func testPrepareRefusalsUnavailableZeroSignerCalls() {
        // Unqualified / unknown qualification.
        for q in [KeyQualification.unknown, .unqualified] {
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            XCTAssertNil(owner(clock: TestMonotonicClock(nowMS: 1000), signer: signer, pay: payment(qualification: q)))
            XCTAssertEqual(signer.calls.count, 0)
        }
        // Non-D32 keyRef.
        do {
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            XCTAssertNil(owner(clock: TestMonotonicClock(nowMS: 1000), signer: signer, pay: payment(keyRef: "not-d32")))
            XCTAssertEqual(signer.calls.count, 0)
        }
        // Bad point (wrong length / wrong prefix).
        do {
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            XCTAssertNil(owner(clock: TestMonotonicClock(nowMS: 1000), signer: signer, pay: payment(point: Data(repeating: 0x04, count: 64))))
            XCTAssertEqual(signer.calls.count, 0)
        }
        // Credential drift vs checked Attempt.
        do {
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            XCTAssertNil(owner(clock: TestMonotonicClock(nowMS: 1000), signer: signer, pay: payment(credentialID: "other-credential")))
            XCTAssertEqual(signer.calls.count, 0)
        }
        // No Begin admitted yet.
        do {
            let clock = TestMonotonicClock(nowMS: 1000)
            let s = BankReviewSession(intent: checkedIntent(), held: ReviewFixture.heldContext(), clock: clock)
            s.setContinuity(.foregroundContinuous)
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            XCTAssertNil(BankReviewOwner.prepare(session: s, payment: payment(), signer: signer))
            XCTAssertEqual(signer.calls.count, 0)
        }
    }

    func testDecisionSigningInputExactPreimage() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = admittedSession(clock: clock)
        guard let confirm = s.checkedConfirm else { return XCTFail("confirm") }
        let bytes = BankReviewOwner.decisionSigningInput(intent: checkedIntent(), confirm: confirm, credentialID: "test-credential")
        XCTAssertEqual(bytes.map { String(decoding: $0, as: UTF8.self) }, OwnerFixture.decisionSigningInput)
        // Drifted kid refuses derivation (no silent fallback).
        XCTAssertNil(BankReviewOwner.decisionSigningInput(intent: checkedIntent(), confirm: confirm, credentialID: "other"))
    }

    func testChooseConfirmSignsOnceWithExactBytesAndRequirements() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o = owner(clock: clock, signer: signer) else { return XCTFail("prepare") }
        let recorder = OutcomeRecorder()
        o.chooseConfirm { recorder.record($0) }
        XCTAssertEqual(recorder.outcomes, [.signed(Data(repeating: 7, count: 64))])
        XCTAssertEqual(signer.calls.count, 1)
        XCTAssertEqual(signer.calls.first.map { String(decoding: $0.bytes, as: UTF8.self) }, OwnerFixture.decisionSigningInput)
        XCTAssertEqual(signer.calls.first?.requirements.keyRef, "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I")
        XCTAssertEqual(signer.calls.first?.requirements.expectedPoint, OwnerFixture.paymentPoint())
        XCTAssertEqual(signer.calls.first?.requirements.keyID, "test-credential")
        // Second choice: terminal STATUS only (bytes delivered once, never reissued).
        let r2 = OutcomeRecorder()
        o.chooseConfirm { r2.record($0) }
        XCTAssertEqual(r2.outcomes, [.terminal(.signed)])
        XCTAssertEqual(signer.calls.count, 1, "one consumed choice = one signer call")
        XCTAssertEqual(o.chooseDecline(), .terminal(.signed))
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testDeclineZeroSignerCallsNoGrant() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o = owner(clock: clock, signer: signer) else { return XCTFail("prepare") }
        XCTAssertEqual(o.chooseDecline(), .declined)
        XCTAssertEqual(signer.calls.count, 0)
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        XCTAssertEqual(r.outcomes, [.declined])
        XCTAssertEqual(signer.calls.count, 0)
    }

    func testChooseConfirmWithoutCheckedConfirmUnavailable() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o = owner(clock: clock, signer: signer, withConfirm: false) else { return XCTFail("prepare") }
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        XCTAssertEqual(r.outcomes, [.terminal(.unavailable)])
        XCTAssertEqual(signer.calls.count, 0)
    }

    func testDeadlineEqualityPreSignExpiresZeroCalls() {
        // Confirm anchor at 0; choose at elapsed 30000 (equality) must expire pre-sign.
        let clock = TestMonotonicClock(nowMS: 0)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        let session = admittedSession(clock: clock)
        guard let o = BankReviewOwner.prepare(session: session, payment: payment(), signer: signer) else { return XCTFail("prepare") }
        clock.nowMS = 30000
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        XCTAssertEqual(r.outcomes, [.terminal(.expired)])
        XCTAssertEqual(signer.calls.count, 0)
        XCTAssertEqual(session.currentPhase, .terminal(.expired))
    }

    func testLateCallbackAfterInvalidateSuppressed() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 9, count: 64), suspended: true)
        guard let o = owner(clock: clock, signer: signer) else { return XCTFail("prepare") }
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        XCTAssertEqual(signer.calls.count, 1)
        o.invalidate(reason: .interrupted)
        // Core terminal delivers interrupted once; late signer release delivers nothing more.
        signer.releasePending()
        XCTAssertEqual(r.outcomes, [.terminal(.interrupted)], "exactly one terminal delivery, late bytes suppressed")
    }

    func testSuspendedSignerCompletesWithinWindow() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 9, count: 64), suspended: true)
        guard let o = owner(clock: clock, signer: signer) else { return XCTFail("prepare") }
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        signer.releasePending()
        XCTAssertEqual(r.outcomes, [.signed(Data(repeating: 9, count: 64))])
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testAlternatePointVsEnrollmentCommitmentRefused() {
        // Distinct valid point (review-bank point) under original keyRef.
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        let altPoint = ReviewFixture.decodeB64u(ReviewFixture.reviewPointB64u)
        XCTAssertNil(owner(clock: TestMonotonicClock(nowMS: 1000), signer: signer, pay: payment(point: altPoint)))
        XCTAssertEqual(signer.calls.count, 0)
        // Positive control: commitment of frozen payment point equals keyRef.
        XCTAssertEqual(BankReviewOwner.paymentPointCommitment(OwnerFixture.paymentPoint()), "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I")
    }

    func testTwoOwnersOneSharedSessionOneSignerCall() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let session = admittedSession(clock: clock)
        let signerA = RecordingSigner(result: Data(repeating: 7, count: 64))
        let signerB = RecordingSigner(result: Data(repeating: 8, count: 64))
        guard let a = BankReviewOwner.prepare(session: session, payment: payment(), signer: signerA),
              let b = BankReviewOwner.prepare(session: session, payment: payment(), signer: signerB) else { return XCTFail("both prepares may construct; claim arbitrates") }
        let ra = OutcomeRecorder(); a.chooseConfirm { ra.record($0) }
        XCTAssertEqual(ra.outcomes, [.signed(Data(repeating: 7, count: 64))])
        let rb = OutcomeRecorder(); b.chooseConfirm { rb.record($0) }
        XCTAssertEqual(rb.outcomes, [.terminal(.unavailable)], "second owner unavailable on shared session")
        XCTAssertEqual(signerA.calls.count + signerB.calls.count, 1, "exactly one signer call in total")
        XCTAssertEqual(b.chooseDecline(), .terminal(.unavailable))
    }

    func testClockCrossesEqualityBetweenChoiceAndSignerEntry() {
        // Suspended signer gate: clock advances to equality after owner
        // construction but the gated signer must refuse before entry.
        // Owner construction itself is at elapsed 29000 (valid); the
        // signer double is only reached via gated wrapper, so simulate
        // entry delay by advancing clock before confirm completes:
        // choose at 0, then jump to equality while signer suspended is
        // covered by callback test; here assert pre-entry gate directly
        // through a signer whose entry is delayed by suspended mode is
        // impossible (sign called synchronously). Instead: advance to
        // 29999 (valid, signs) vs fresh session advanced to 30000 before
        // choose (pre-sign expiry, 0 calls) - plus suspended callback test.
        let clock = TestMonotonicClock(nowMS: 0)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64), suspended: true)
        let session = admittedSession(clock: clock)
        guard let o = BankReviewOwner.prepare(session: session, payment: payment(), signer: signer) else { return XCTFail("prepare") }
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        // Signer entry happened at elapsed 0; now cross equality before callback.
        clock.nowMS = 30000
        signer.releasePending()
        XCTAssertEqual(r.outcomes, [.terminal(.expired)], "callback at equality delivers no signature bytes")
        XCTAssertEqual(signer.calls.count, 1, "entry was in-window; delivery suppressed (distinct from pre-entry)")
    }

    func testSuspendedCallbackAtEqualitySuppressed() {
        let clock = TestMonotonicClock(nowMS: 0)
        let signer = RecordingSigner(result: Data(repeating: 9, count: 64), suspended: true)
        let session = admittedSession(clock: clock)
        guard let o = BankReviewOwner.prepare(session: session, payment: payment(), signer: signer) else { return XCTFail("prepare") }
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        clock.nowMS = 30000
        signer.releasePending()
        XCTAssertEqual(r.outcomes, [.terminal(.expired)])
    }

    func testInvalidateBeforeSlotAndAfterCompletionStatusOnly() {
        // Before slot exists:
        let clock = TestMonotonicClock(nowMS: 1000)
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o = owner(clock: clock, signer: signer) else { return XCTFail("prepare") }
        o.invalidate(reason: .revoked)
        let r = OutcomeRecorder(); o.chooseConfirm { r.record($0) }
        XCTAssertEqual(r.outcomes, [.terminal(.revoked)])
        XCTAssertEqual(signer.calls.count, 0)
        XCTAssertEqual(o.chooseDecline(), .terminal(.revoked), "first terminal wins, status only")
        // After core completion: repeats status-only, custody retained.
        let clock2 = TestMonotonicClock(nowMS: 1000)
        let signer2 = RecordingSigner(result: Data(repeating: 7, count: 64))
        guard let o2 = owner(clock: clock2, signer: signer2) else { return XCTFail("prepare2") }
        let r2 = OutcomeRecorder(); o2.chooseConfirm { r2.record($0) }
        XCTAssertEqual(r2.outcomes, [.signed(Data(repeating: 7, count: 64))])
        o2.invalidate(reason: .interrupted)
        let r3 = OutcomeRecorder(); o2.chooseConfirm { r3.record($0) }
        XCTAssertEqual(r3.outcomes, [.terminal(.signed)], "post-delivery invalidation cannot rewrite delivered status; no bytes reissued")
        XCTAssertEqual(o2.chooseDecline(), .terminal(.signed))
        XCTAssertEqual(signer2.calls.count, 1)
        XCTAssertNotNil(o2.session.checkedConfirm, "custody retained")
    }


    func testSignerEntryGateAtEqualityZeroUnderlyingCalls() {
        // Sequenced clock: in-window (0) through owner recheck, window
        // translation and core entry check, then equality (30000) at the
        // gated signer handoff. The gate must refuse with zero
        // underlying signer calls and no signature bytes.
        let clock = SequenceClock()
        let inner = RecordingSigner(result: Data(repeating: 7, count: 64))
        let session = admittedSession(clock: clock)
        guard let o = BankReviewOwner.prepare(session: session, payment: payment(), signer: inner) else { return XCTFail("prepare") }
        clock.flipAfterReads = clock.readCount + 4 // choose recheck(2)+translate(1)+core-window(1); gate reads flip
        let r = OutcomeRecorder()
        o.chooseConfirm { r.record($0) }
        XCTAssertEqual(inner.calls.count, 0, "gated signer refused entry at equality: zero underlying calls")
        XCTAssertEqual(r.outcomes, [.terminal(.expired)], "no signature bytes delivered at equality")
    }


    func testSecondOwnerDeclineBusyWhileFirstSuspended() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let session = admittedSession(clock: clock)
        let signerA = RecordingSigner(result: Data(repeating: 7, count: 64), suspended: true)
        let signerB = RecordingSigner(result: Data(repeating: 8, count: 64))
        guard let a = BankReviewOwner.prepare(session: session, payment: payment(), signer: signerA),
              let b = BankReviewOwner.prepare(session: session, payment: payment(), signer: signerB) else { return XCTFail("prepare both") }
        let ra = OutcomeRecorder()
        a.chooseConfirm { ra.record($0) }
        XCTAssertEqual(signerA.calls.count, 1)
        // Owner B (independently unconsumed) Decline while A suspended: busy, phase unchanged.
        XCTAssertEqual(b.chooseDecline(), .alreadyInProgress)
        XCTAssertEqual(session.currentPhase, .confirmAdmitted, "competing Decline must not flip claimed session")
        XCTAssertEqual(signerB.calls.count, 0)
        signerA.releasePending()
        XCTAssertEqual(ra.outcomes, [.signed(Data(repeating: 7, count: 64))], "exactly one successful completion")
        XCTAssertEqual(signerA.calls.count + signerB.calls.count, 1)
        XCTAssertEqual(b.chooseDecline(), .terminal(.unavailable), "after terminal, second owner status only")
    }

    func testNonUnitClockBoundaryEntryAndCallback() {
        var context = ReviewFixture.heldContext()
        context.clockPolicy = BankClockPolicy(maxIntervalWidthMS: 2000, readErrorMS: 0, quantizationMS: 0,
            minTickRatePerSecond: 500, maxBankAdvanceNumerator: 2, maxBankAdvanceDenominator: 1)
        // Each tick costs four Bank milliseconds. First refuse at signer
        // entry, then after the core accepts but before owner delivery.
        for (reads, calls) in [(4, 0), (7, 1)] {
            let clock = SequenceClock()
            clock.cutoff = 7500
            let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
            let session = admittedSession(clock: clock, context: context)
            guard let owner = BankReviewOwner.prepare(session: session, payment: payment(), signer: signer) else { return XCTFail() }
            clock.flipAfterReads = clock.readCount + reads
            let recorder = OutcomeRecorder()
            owner.chooseConfirm { recorder.record($0) }
            XCTAssertEqual(signer.calls.count, calls)
            XCTAssertEqual(recorder.outcomes, [.terminal(.expired)])
        }
        let clock = TestMonotonicClock(nowMS: 0)
        let session = admittedSession(clock: clock, context: context)
        let signature = Data(repeating: 7, count: 64)
        let signer = RecordingSigner(result: signature)
        guard let owner = BankReviewOwner.prepare(session: session, payment: payment(), signer: signer) else { return XCTFail() }
        clock.nowMS = 7499
        let recorder = OutcomeRecorder()
        owner.chooseConfirm { recorder.record($0) }
        XCTAssertEqual(recorder.outcomes, [.signed(signature)])
    }

    func testRetireAfterCoreBeforeDelivery() throws {
        let signer = RecordingSigner(result: Data(repeating: 7, count: 64))
        let owner = try XCTUnwrap(owner(clock: TestMonotonicClock(nowMS: 0), signer: signer))
        let queue = DispatchQueue(label: "deferred delivery")
        let recorder = OutcomeRecorder()
        queue.suspend()
        owner.chooseConfirm(deliverOn: queue) {
            recorder.record($0)
            owner.invalidate(reason: .revoked)
        }
        XCTAssertEqual(signer.calls.count, 1)
        owner.invalidate(reason: .interrupted)
        queue.resume()
        queue.sync {}
        XCTAssertEqual(recorder.outcomes, [.terminal(.interrupted)])
        XCTAssertEqual(owner.chooseDecline(), .terminal(.interrupted))
    }
}

/// Test clock returning 0 until flipAfterReads, then equality value.
final class SequenceClock: StrictMonotonicClockMS, @unchecked Sendable {
    private let lock = NSLock()
    private var reads = 0
    var cutoff: Int64 = 30000
    var flipAfterReads: Int?
    var readCount: Int { lock.lock(); defer { lock.unlock() }; return reads }
    func nowMilliseconds() -> Int64? {
        lock.lock(); defer { lock.unlock() }
        reads += 1
        if let flip = flipAfterReads, reads > flip { return cutoff }
        return 0
    }
}

enum OwnerFixture {
    static let decisionSigningInput = "eyJhbGciOiJFUzI1NiIsImtpZCI6InRlc3QtY3JlZGVudGlhbCIsInR5cCI6Im9ocHAucGMxLmRlY2lzaW9uIn0.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiY2hvaWNlIjoiY29uZmlybSIsImludGVudERpZ2VzdCI6IklEbGlNbjFqLXJNejlqVTl1ZVlTM2ExSExrQjhfZmt5RUMzV0xfX01aQWsiLCJyZXZpZXdEaWdlc3QiOiJqMElxRHFMcnFDcWc3MVpZamhiSUpVQ2JxWHMtSTRJNmdHOVFHT1hicnFFIiwidiI6MX0"
    static let paymentPointB64u = "BEKIoUtYsDAwVHfr2HhLMZKDeVARdoH_Fromg_3tyBqJW8IS10hlMpuafK7cWWrOy3fyJQXsIAVokiWWlwlEV80"
    static func paymentPoint() -> Data {
        var b64 = paymentPointB64u.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        return Data(base64Encoded: b64)!
    }
}
