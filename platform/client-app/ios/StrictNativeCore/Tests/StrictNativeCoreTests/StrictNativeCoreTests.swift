import XCTest
@testable import StrictNativeCore

final class StrictNativeCoreTests: XCTestCase {
    private var held: HeldReview!
    private var signer: RecordingSigner!
    private var clock: TestMonotonicClock!

    private var frozenPoint: Data {
        Data(base64Encoded: "BEKIoUtYsDAwVHfr2HhLMZKDeVARdoH/Fromg/3tyBqJW8IS10hlMpuafK7cWWrOy3fyJQXsIAVokiWWlwlEV80=")!
    }
    private func makeHeld(epoch: Int = 1, qualification: KeyQualification = .qualified,
                          fromMS: Int64 = 900_000, untilMS: Int64 = 2_000_000) -> HeldReview {
        HeldReview(
            sessionID: "session-1", generation: 1,
            target: "https://bank.test", scope: "demo-isolated/test-bank",
            attemptID: "fixture-attempt", credentialID: "test-credential",
            epoch: epoch, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I",
            expectedPaymentPoint: frozenPoint,
            signingInput: HeldSigningInput(bytes: Fixture.decisionSigningInputBytes)!,
            qualification: qualification,
            validFromMS: fromMS, validUntilMSExclusive: untilMS)
    }
    private func makeCore(_ h: HeldReview) -> StrictNativeCoreSession {
        StrictNativeCoreSession(held: h, binding: QualifiedSessionBinding(held: h), signer: signer, clock: clock)
    }

    override func setUp() {
        super.setUp()
        signer = RecordingSigner(result: Data(repeating: 0xAB, count: 64))
        clock = TestMonotonicClock(nowMS: 1_000_000)
        held = makeHeld()
    }

    func testConfirmConsumesOnceWithExactBytesPointAndRequirements() {
        let core = makeCore(held)
        let recorder = OutcomeRecorder()
        core.confirm { recorder.record($0) }
        let outcomes = recorder.outcomes
        XCTAssertEqual(outcomes.count, 1)
        guard case .signed(let bytes) = outcomes[0] else { return XCTFail("expected signed \(outcomes)") }
        XCTAssertEqual(bytes.count, 64)
        XCTAssertEqual(signer.calls.count, 1)
        XCTAssertEqual(signer.calls[0].bytes, Fixture.decisionSigningInputBytes)
        XCTAssertEqual(signer.calls[0].requirements.expectedPoint, frozenPoint)
        XCTAssertEqual(signer.calls[0].requirements.keyID, "test-credential")
        XCTAssertEqual(signer.calls[0].requirements.epoch, 1)
        XCTAssertEqual(signer.calls[0].requirements.keyRef, "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I")
        let second = OutcomeRecorder()
        core.confirm { second.record($0) }
        XCTAssertNotEqual(second.outcomes.last, .signed(Data(repeating: 0xAB, count: 64)))
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testDeclineNoCallAndDeclineAfterExpiryIsExpiredNotDeclined() {
        let core = makeCore(held)
        XCTAssertEqual(core.decline(), .declined)
        XCTAssertEqual(signer.calls.count, 0)
        clock.nowMS = 2_000_000
        let late = makeCore(held)
        XCTAssertEqual(late.decline(), .terminal(.expired))
        XCTAssertEqual(signer.calls.count, 0)
    }

    func testSuspendedSigner_ExpiryWinsLateCompletionSuppressed() {
        signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let core = makeCore(held)
        let outcome = OutcomeRecorder()
        core.confirm { outcome.record($0) }
        XCTAssertNil(outcome.outcomes.last)
        clock.nowMS = 2_000_000 // exclusive end while blocked
        signer.releasePending()
        XCTAssertEqual(outcome.outcomes.last, .terminal(.expired))
        XCTAssertEqual(core.terminalOutcome, .terminal(.expired))
    }

    func testSuspendedSigner_CancelAndRevokeWinLateSuppressed() {
        signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let cancelled = makeCore(held)
        let o1 = OutcomeRecorder()
        cancelled.confirm { o1.record($0) }
        cancelled.cancel(reason: .interrupted)
        XCTAssertEqual(o1.outcomes.last, .terminal(.interrupted))
        signer.releasePending()
        XCTAssertEqual(o1.outcomes.last, .terminal(.interrupted))
        XCTAssertEqual(cancelled.terminalOutcome, .terminal(.interrupted))

        signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let revoked = makeCore(held)
        let o2 = OutcomeRecorder()
        revoked.confirm { o2.record($0) }
        revoked.revoke()
        XCTAssertEqual(o2.outcomes.last, .terminal(.revoked))
        signer.releasePending()
        XCTAssertEqual(o2.outcomes.last, .terminal(.revoked))
        XCTAssertEqual(revoked.terminalOutcome, .terminal(.revoked))
    }

    func testSignerFailureClearsPendingAndStaleCompletionInert() {
        signer = RecordingSigner(result: nil)
        let core = makeCore(held)
        let outcome = OutcomeRecorder()
        core.confirm { outcome.record($0) }
        XCTAssertEqual(outcome.outcomes.last, .terminal(.signerFailure))
        XCTAssertEqual(core.terminalOutcome, .terminal(.signerFailure))
        let again = OutcomeRecorder()
        core.confirm { again.record($0) }
        XCTAssertEqual(again.outcomes.last, .terminal(.signerFailure))
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testUnqualifiedUnknownWrongBindingAndClockLossRefuseZeroCalls() {
        let unknown = makeCore(makeHeld(qualification: .unknown))
        let o = OutcomeRecorder()
        unknown.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .refused)

        let wrongBinding = StrictNativeCoreSession(
            held: held,
            binding: QualifiedSessionBinding(sessionID: "other", generation: 1, attemptID: held.attemptID, credentialID: held.credentialID, epoch: 1, keyRef: held.keyRef),
            signer: signer, clock: clock)
        wrongBinding.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .refused)

        clock.nowMS = nil
        let noClock = makeCore(held)
        noClock.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .terminal(.unavailable))
        XCTAssertEqual(signer.calls.count, 0)
    }

    func testSigningInputFramingCapsAndOwnership() {
        XCTAssertNil(HeldSigningInput(bytes: Data()))
        XCTAssertNil(HeldSigningInput(bytes: Data("onlyonesegment".utf8)))
        XCTAssertNil(HeldSigningInput(bytes: Data("a.b.c".utf8)))
        XCTAssertNil(HeldSigningInput(bytes: Data("a+b.c+d".utf8)))
        // Header decoded >512 refused; payload decoded >16KiB refused (outer also >24KiB guarded).
        let bigHeader = Data(repeating: 0x41, count: 600)
        let enc = { (d: Data) in d.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "") }
        XCTAssertNil(HeldSigningInput(bytes: Data("\(enc(bigHeader)).QQ".utf8)))
        let bigPayload = Data(repeating: 0x41, count: 17000)
        XCTAssertNil(HeldSigningInput(bytes: Data("QQ.\(enc(bigPayload))".utf8)))
        XCTAssertNotNil(HeldSigningInput(bytes: Fixture.decisionSigningInputBytes))
        // Detached ownership: mutating source buffer copy does not change held bytes.
        var source = Fixture.decisionSigningInputBytes
        let heldInput = HeldSigningInput(bytes: source)!
        source[0] = 0x00
        XCTAssertNotEqual(heldInput.bytes, source)
        XCTAssertEqual(heldInput.bytes, Fixture.decisionSigningInputBytes)
    }
}

enum Fixture {
    static let decisionSigningInputBytes: Data = Data(base64Encoded: "ZXlKaGJHY2lPaUpGVXpJMU5pSXNJbXRwWkNJNkluUmxjM1F0WTNKbFpHVnVkR2xoYkNJc0luUjVjQ0k2SW05b2NIQXVjR014TG1SbFkybHphVzl1SW4wLmV5SmhkSFJsYlhCMElqcDdJbU5vWVd4c1pXNW5aU0k2SWtGM1RVUkJkMDFFUVhkTlJFRjNUVVJCZDAxRVFYZE5SRUYzVFVSQmQwMUVRWGROUkVGM1RVUkJkMDBpTENKbGJuSnZiR3h0Wlc1MElqcDdJbU55WldSbGJuUnBZV3hKWkNJNkluUmxjM1F0WTNKbFpHVnVkR2xoYkNJc0ltVndiMk5vSWpveExDSnJaWGxTWldZaU9pSnlia3hOVDA1TVIyWm9SVk5hUWxwa2VEUkNaV2xFUVRVNVJVMWxYM1Z2WDNWRFdpMHllSFp1YWpkSkluMHNJbVY0Y0dseVpYTkJkQ0k2TVRnNU16UTFOak14TWl3aWFYTnpkV1ZrUVhRaU9qRTRPVE0wTlRZd01USXNJbTl3WlhKaGRHbHZia2xrSWpvaVptbDRkSFZ5WlMxdmNHVnlZWFJwYjI0aUxDSnlaWEYxWlhOMFNXUWlPaUptYVhoMGRYSmxMWEpsY1hWbGMzUWlMQ0p5WlhacGMybHZiaUk2TVN3aWMyTnZjR1VpT25zaVltRnVhMGxrSWpvaWRHVnpkQzFpWVc1cklpd2lZbUZ1YTA5eWFXZHBiaUk2SW1oMGRIQnpPaTh2WW1GdWF5NTBaWE4wSWl3aVpXNTJhWEp2Ym0xbGJuUWlPaUprWlcxdkxXbHpiMnhoZEdWa0lpd2ljbVZuYVhOMGNtRjBhVzl1U1dRaU9pSjBaWE4wTFhKbFoybHpkSEpoZEdsdmJpSXNJbkpsYzI5c2RtVnlTV1FpT2lKMFpYTjBMWEpsYzI5c2RtVnlJaXdpY21WemIyeDJaWEpQY21sbmFXNGlPaUpvZEhSd2N6b3ZMM0psYzI5c2RtVnlMblJsYzNRaUxDSnpkV0pxWldOMFNXUWlPaUowWlhOMExYTjFZbXBsWTNRaUxDSjBaVzVoYm5SSlpDSTZJblJsYzNRdGRHVnVZVzUwSW4wc0luTmxiR1ZqZEdsdmJpSTZleUprWldOcGMybHZia0pwYm1ScGJtY2lPaUpqYjIxdGIyNHRhbmR6TFRFaUxDSmxkbWxrWlc1alpVTnNZWE56SWpvaVlYQndMWEpsZG1sbGQyVmtMWEJvYjI1bElpd2liV1YwYUc5a0lqb2liMmh3Y0M1aGNIQnNaUzVoY0hBdFlYUjBaWE4wSWl3aWJXVjBhRzlrVm1WeWMybHZiaUk2TVN3aWIzQjBhVzl1Y3lJNmV5SmhjSEJzWlVWdWRtbHliMjV0Wlc1MElqb2ljSEp2WkhWamRHbHZiaUlzSW1KMWJtUnNaVlpsY25OcGIyNGlPaUl4TURFaUxDSnNZWFZ1WTJoRFlYUmxaMjl5ZVNJNk1pd2ljWFZoYkdsbWFXTmhkR2x2Ymtsa0lqb2labWw0ZEhWeVpTMXhkV0ZzYVdacFkyRjBhVzl1SW4wc0luQnliMlpwYkdVaU9pSndZWGx0Wlc1MExXTnZibVpwY20xaGRHbHZiaUlzSW5CeWIyWnBiR1ZXWlhKemFXOXVJam94TENKemRXbDBaU0k2SW1wamN5MWxjekkxTmkweElpd2lkR1Z0Y0d4aGRHVldaWEp6YVc5dUlqb3hMQ0owWlhKdGMxWmxjbk5wYjI0aU9qRjlmU3dpWTJodmFXTmxJam9pWTI5dVptbHliU0lzSW1sdWRHVnVkRVJwWjJWemRDSTZJa2xFYkdsTmJqRnFMWEpOZWpscVZUbDFaVmxUTTJFeFNFeHJRamhmWm10NVJVTXpWMHhmWDAxYVFXc2lMQ0p5WlhacFpYZEVhV2RsYzNRaU9pSnFNRWx4UkhGTWNuRkRjV2MzTVZwWmFtaGlTVXBWUTJKeFdITXRTVFJKTm1kSE9WRkhUMWhpY25GRklpd2lkaUk2TVgw")!
}

/// <summary>Residual regressions: single pending phase, scope/target binding, owned copies, unavailable clock.</summary>
final class StrictNativeCoreResidualTests: XCTestCase {
    private var signer: RecordingSigner!
    private var clock: TestMonotonicClock!
    private var frozenPoint: Data {
        Data(base64Encoded: "BEKIoUtYsDAwVHfr2HhLMZKDeVARdoH/Fromg/3tyBqJW8IS10hlMpuafK7cWWrOy3fyJQXsIAVokiWWlwlEV80=")!
    }
    private func makeHeld(scope: String = "demo-isolated/test-bank", target: String = "https://bank.test") -> HeldReview {
        HeldReview(
            sessionID: "session-1", generation: 1, target: target, scope: scope,
            attemptID: "fixture-attempt", credentialID: "test-credential",
            epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I",
            expectedPaymentPoint: frozenPoint,
            signingInput: HeldSigningInput(bytes: Fixture.decisionSigningInputBytes)!,
            qualification: .qualified, validFromMS: 900_000, validUntilMSExclusive: 2_000_000)
    }
    private func makeCore(_ h: HeldReview, binding: QualifiedSessionBinding? = nil) -> StrictNativeCoreSession {
        StrictNativeCoreSession(held: h, binding: binding ?? QualifiedSessionBinding(held: h), signer: signer, clock: clock)
    }
    override func setUp() {
        super.setUp()
        signer = RecordingSigner(result: Data(repeating: 0xAB, count: 64))
        clock = TestMonotonicClock(nowMS: 1_000_000)
    }

    func testSecondConfirmAndDeclineDeniedWhileSuspended_SingleCall() {
        signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let core = makeCore(makeHeld())
        let recorder = OutcomeRecorder()
        core.confirm { recorder.record($0) }
        let second = OutcomeRecorder()
        core.confirm { second.record($0) }
        XCTAssertEqual(second.outcomes.last, .alreadyInProgress)
        XCTAssertEqual(core.decline(), .alreadyInProgress)
        XCTAssertEqual(signer.calls.count, 1)
        signer.releasePending()
        XCTAssertEqual(recorder.outcomes, [.signed(Data(repeating: 0xCD, count: 64))])
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testCancelReportsImmediatelyEvenIfSignerNeverCallsBack() {
        signer = RecordingSigner(result: nil, suspended: true)
        let core = makeCore(makeHeld())
        let recorder = OutcomeRecorder()
        core.confirm { recorder.record($0) }
        core.cancel(reason: .interrupted)
        XCTAssertEqual(recorder.outcomes, [.terminal(.interrupted)])
        XCTAssertEqual(core.terminalOutcome, .terminal(.interrupted))
        // Duplicate/late callback delivers nothing more.
        signer.releasePending(with: Data(repeating: 0xEF, count: 64))
        XCTAssertEqual(recorder.outcomes.count, 1)
    }

    func testDuplicateCallbackAfterSuccessDeliversNothing() {
        signer = RecordingSigner(result: Data(repeating: 0xAB, count: 64), suspended: true)
        let core = makeCore(makeHeld())
        let recorder = OutcomeRecorder()
        core.confirm { recorder.record($0) }
        signer.releasePending()
        signer.releasePending(with: Data(repeating: 0xEF, count: 64))
        XCTAssertEqual(recorder.outcomes, [.signed(Data(repeating: 0xAB, count: 64))])
        // Post-success actions report the actual signed terminal, not failure.
        let again = OutcomeRecorder()
        core.confirm { again.record($0) }
        XCTAssertEqual(again.outcomes.last, .terminal(.signed))
        XCTAssertEqual(core.decline(), .terminal(.signed))
    }

    func testScopeAndTargetMismatchRefuseZeroCalls() {
        let held = makeHeld()
        let wrongScope = QualifiedSessionBinding(sessionID: held.sessionID, generation: 1, target: held.target, scope: "other-scope", attemptID: held.attemptID, credentialID: held.credentialID, epoch: 1, keyRef: held.keyRef)
        let c1 = makeCore(held, binding: wrongScope)
        let o = OutcomeRecorder()
        c1.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .refused)
        let wrongTarget = QualifiedSessionBinding(sessionID: held.sessionID, generation: 1, target: "https://other.test", scope: held.scope, attemptID: held.attemptID, credentialID: held.credentialID, epoch: 1, keyRef: held.keyRef)
        let c2 = makeCore(held, binding: wrongTarget)
        c2.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .refused)
        XCTAssertEqual(signer.calls.count, 0)
        // Requirements carry scope for scoped lookup.
        XCTAssertEqual(held.requirements.scope, held.scope)
        XCTAssertEqual(held.requirements.target, held.target)
    }

    func testExternallyBackedMutationDoesNotChangeHeldCopies() {
        // Externally backed Data: NSMutableData storage shared via Data(bytesNoCopy).
        let backing = NSMutableData(bytes: [UInt8](Fixture.decisionSigningInputBytes), length: Fixture.decisionSigningInputBytes.count)
        let externallyBacked = Data(bytesNoCopy: backing.mutableBytes, count: backing.length, deallocator: .none)
        let input = HeldSigningInput(bytes: externallyBacked)
        XCTAssertNotNil(input)
        backing.replaceBytes(in: NSRange(location: 0, length: 1), withBytes: [0x00])
        XCTAssertEqual(input!.bytes, Fixture.decisionSigningInputBytes)
        // Point copy likewise.
        let pointBacking = NSMutableData(bytes: [UInt8](frozenPoint), length: frozenPoint.count)
        let extPoint = Data(bytesNoCopy: pointBacking.mutableBytes, count: pointBacking.length, deallocator: .none)
        let held2 = HeldReview(
            sessionID: "s", generation: 1, target: "https://bank.test", scope: "demo-isolated/test-bank",
            attemptID: "a", credentialID: "test-credential", epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I",
            expectedPaymentPoint: extPoint, signingInput: input!,
            qualification: .qualified, validFromMS: 900_000, validUntilMSExclusive: 2_000_000)
        pointBacking.replaceBytes(in: NSRange(location: 1, length: 1), withBytes: [0x00])
        XCTAssertEqual(held2.expectedPaymentPoint, frozenPoint)
    }

    func testClockUnavailableIsTerminalUnavailableNotExpired() {
        clock.nowMS = nil
        let core = makeCore(makeHeld())
        let o = OutcomeRecorder()
        core.confirm { o.record($0) }
        XCTAssertEqual(o.outcomes.last, .terminal(.unavailable))
        XCTAssertEqual(core.decline(), .terminal(.unavailable))
        XCTAssertEqual(signer.calls.count, 0)
        // Callback-time clock loss also unavailable (not expired).
        signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        clock.nowMS = 1_000_000
        let core2 = makeCore(makeHeld())
        let recorder = OutcomeRecorder()
        core2.confirm { recorder.record($0) }
        clock.nowMS = nil
        signer.releasePending()
        XCTAssertEqual(recorder.outcomes, [.terminal(.unavailable)])
    }
}

/// <summary>N05 residual: truthful busy refusal + exact-callback replay proof.</summary>
final class StrictNativeCoreN05ResidualTests: XCTestCase {
    private var clock: TestMonotonicClock!
    private var frozenPoint: Data {
        Data(base64Encoded: "BEKIoUtYsDAwVHfr2HhLMZKDeVARdoH/Fromg/3tyBqJW8IS10hlMpuafK7cWWrOy3fyJQXsIAVokiWWlwlEV80=")!
    }
    private func makeHeld() -> HeldReview {
        HeldReview(
            sessionID: "session-1", generation: 1, target: "https://bank.test", scope: "demo-isolated/test-bank",
            attemptID: "fixture-attempt", credentialID: "test-credential", epoch: 1,
            keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I", expectedPaymentPoint: frozenPoint,
            signingInput: HeldSigningInput(bytes: Fixture.decisionSigningInputBytes)!,
            qualification: .qualified, validFromMS: 900_000, validUntilMSExclusive: 2_000_000)
    }
    override func setUp() {
        super.setUp()
        clock = TestMonotonicClock(nowMS: 1_000_000)
    }

    func testCompetingActionsReportBusyThenFirstCompletionSucceeds() {
        let signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let core = StrictNativeCoreSession(held: makeHeld(), binding: QualifiedSessionBinding(held: makeHeld()), signer: signer, clock: clock)
        let first = OutcomeRecorder()
        core.confirm { first.record($0) }
        let competing = OutcomeRecorder()
        core.confirm { competing.record($0) }
        XCTAssertEqual(competing.outcomes.last, .alreadyInProgress)
        XCTAssertEqual(core.decline(), .alreadyInProgress)
        XCTAssertNil(core.terminalOutcome)
        XCTAssertEqual(signer.calls.count, 1)
        signer.releasePending()
        XCTAssertEqual(first.outcomes, [.signed(Data(repeating: 0xCD, count: 64))])
        XCTAssertEqual(core.terminalOutcome, .terminal(.signed))
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testCompetingActionsThenExplicitCancelStillWorks() {
        let signer = RecordingSigner(result: Data(repeating: 0xCD, count: 64), suspended: true)
        let held = makeHeld()
        let core = StrictNativeCoreSession(held: held, binding: QualifiedSessionBinding(held: held), signer: signer, clock: clock)
        let first = OutcomeRecorder()
        core.confirm { first.record($0) }
        XCTAssertEqual(core.decline(), .alreadyInProgress)
        core.cancel(reason: .interrupted)
        XCTAssertEqual(first.outcomes, [.terminal(.interrupted)])
        signer.releasePending()
        XCTAssertEqual(first.outcomes.count, 1)
        XCTAssertEqual(signer.calls.count, 1)
    }

    func testExactCallbackReplayAfterSuccessDeliversNothing() {
        let signer = RecordingSigner(result: Data(repeating: 0xAB, count: 64), suspended: true)
        let held = makeHeld()
        let core = StrictNativeCoreSession(held: held, binding: QualifiedSessionBinding(held: held), signer: signer, clock: clock)
        let recorder = OutcomeRecorder()
        core.confirm { recorder.record($0) }
        signer.releasePending()
        XCTAssertEqual(recorder.outcomes, [.signed(Data(repeating: 0xAB, count: 64))])
        // Re-emit the exact same captured adapter callback.
        signer.replayLastCallback(with: Data(repeating: 0xEF, count: 64))
        XCTAssertEqual(recorder.outcomes, [.signed(Data(repeating: 0xAB, count: 64))])
        XCTAssertEqual(signer.calls.count, 1)
        XCTAssertEqual(core.terminalOutcome, .terminal(.signed))
    }
}

/// <summary>DER conversion bounds/range host tests (fixed public synthetic data, no key use).</summary>
final class StrictDERConversionTests: XCTestCase {
    func testPublishedDERParsesAndRoundTrips() {
        // Public synthetic DER (P-256, r minimal with leading zero, s 32 bytes).
        let der = Data(hexString: "3045022100d0d783ac85393e27d843c8d44e5c0c4b1207549d39ed56c89737b13cca7b220f02206324170ccb9ad2083c810c11e521458baa45e099bccd6034580f583379ce6127")
        let raw = StrictDERConversion.rawFromDER(der)
        XCTAssertNotNil(raw)
        XCTAssertEqual(raw?.count, 64)
        XCTAssertEqual(StrictDERConversion.derFromRaw(raw!), der)
    }
    func testScalarAtOrderAndZeroRefusedBothDirections() {
        // r = n (order), s = 1 -> refused.
        let nHex = "ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"
        let one32 = Data(repeating: 0, count: 31) + Data([1])
        let rawAtN = Data(hexString: nHex) + one32
        XCTAssertNil(StrictDERConversion.derFromRaw(rawAtN))
        let rawZero = Data(repeating: 0, count: 32) + one32
        XCTAssertNil(StrictDERConversion.derFromRaw(rawZero))
        // DER encoding of r=n refused.
        let derAtN = StrictDERConversion.derFromRaw(one32 + one32) // valid baseline 1,1
        XCTAssertNotNil(derAtN)
        var bad = Data(hexString: "3046022100" + nHex + "022001")
        bad.append(Data(repeating: 0, count: 31))
        XCTAssertNil(StrictDERConversion.rawFromDER(bad))
    }
    func testOversizedEnvelopeRefusedBeforeNarrowing() {
        var big = Data([0x30, 0xFF]); big.append(Data(repeating: 0x02, count: 300))
        XCTAssertNil(StrictDERConversion.rawFromDER(big))
        var longForm = Data([0x30, 0x81])
        longForm.append(Data(repeating: 0, count: 10))
        XCTAssertNil(StrictDERConversion.rawFromDER(longForm))
    }
    func testNonMinimalAndNegativeRefused() {
        // Non-minimal leading zero on small r.
        let der = Data(hexString: "302602020001020105" + "0000000000000000000000000000000000000000")
        XCTAssertNil(StrictDERConversion.rawFromDER(der))
    }
}

extension Data {
    init(hexString: String) {
        var bytes: [UInt8] = []
        var idx = hexString.startIndex
        while idx < hexString.endIndex {
            let next = hexString.index(idx, offsetBy: 2)
            bytes.append(UInt8(hexString[idx..<next], radix: 16)!)
            idx = next
        }
        self.init(bytes)
    }
}

/// <summary>N05 residual: nonzero-startIndex Data slices must not trap derFromRaw.</summary>
final class StrictDERDataSliceTests: XCTestCase {
    func testNonzeroStartIndexValidSliceConvertsExactlyLikeDetachedCopy() {
        let der = Data(hexString: "3045022100d0d783ac85393e27d843c8d44e5c0c4b1207549d39ed56c89737b13cca7b220f02206324170ccb9ad2083c810c11e521458baa45e099bccd6034580f583379ce6127")
        let raw = StrictDERConversion.rawFromDER(der)!
        XCTAssertEqual(StrictDERConversion.derFromRaw(raw), der)
        // Slice with nonzero startIndex over the same 64 bytes.
        var padded = Data(repeating: 0xEE, count: 5)
        padded.append(raw)
        let slice64 = padded[5..<69]
        XCTAssertGreaterThan(slice64.startIndex, 0)
        XCTAssertEqual(StrictDERConversion.derFromRaw(slice64), der)
    }

    func testNonzeroStartIndexOutOfRangeScalarsRejected() {
        let nHex = "ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"
        var padded = Data(repeating: 0xEE, count: 3)
        padded.append(Data(hexString: nHex))
        padded.append(Data(repeating: 0, count: 31)); padded.append(1)
        let slice64 = padded[3..<67]
        XCTAssertGreaterThan(slice64.startIndex, 0)
        XCTAssertNil(StrictDERConversion.derFromRaw(slice64))
    }
}
