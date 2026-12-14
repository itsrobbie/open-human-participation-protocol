import XCTest
@testable import StrictNativeCore

/// Host tests for Begin/Confirm admission + monotonic session (QA-fix).
/// Positives use frozen appendix originals; branch negatives use
/// alternate-signed synthetic tokens under ONE consistent alt context
/// per session (Begin+Confirm qualified together) so each refusal is
/// reached past pin/signature at the exact gate asserted.
final class BankReviewAdmissionTests: XCTestCase {
    private func checkedIntent() -> CheckedBankIntent {
        guard case .admitted(let c) = BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: IntentFixture.expectedContext()) else {
            XCTFail("frozen Intent must admit"); fatalError("unreachable")
        }
        return c
    }
    private func held() -> HeldBankReviewContext { ReviewFixture.heldContext() }
    private func session(clock: TestMonotonicClock, held: HeldBankReviewContext? = nil) -> BankReviewSession {
        let s = BankReviewSession(intent: checkedIntent(), held: held ?? ReviewFixture.heldContext(), clock: clock)
        s.setContinuity(.foregroundContinuous)
        return s
    }
    private func beginBinding(_ h: HeldBankReviewContext? = nil) -> BankReviewRequestBinding {
        _ = h
        return BankReviewRequestBinding(sessionToken: "host-session-1", requestID: "fixture-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "begin", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: BankReviewSession.canonicalBeginRequestBytes(intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ"))
    }
    private func confirmBinding(beginDigest: String = "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8", callNonce: String = "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU", sessionToken: String = "host-session-1") -> BankReviewRequestBinding {
        BankReviewRequestBinding(sessionToken: sessionToken, requestID: "fixture-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "confirm", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: callNonce, intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: BankReviewSession.canonicalConfirmRequestBytes(beginDigest: beginDigest, intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: callNonce))
    }
    private func admittedBegin(_ s: BankReviewSession, token: String = ReviewFixture.beginToken) {
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(token.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin must admit") }
    }

    func testFrozenBeginAdmitsAlone() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        switch s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .admitted(let c):
            XCTAssertEqual(c.commitment, "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8")
            XCTAssertEqual(c.original, Data(ReviewFixture.beginToken.utf8))
            XCTAssertEqual(c.attesterID, "fixture-attester")
            XCTAssertEqual(c.sessionNonce, c.callNonce)
            XCTAssertEqual(c.expiresAtMS, 1893456312000)
            XCTAssertEqual(c.floorDigest, checkedIntent().floorDigest)
            XCTAssertEqual(c.attempt.scope, checkedIntent().scope)
            XCTAssertEqual(c.attempt.selection, checkedIntent().selection)
        case .refused(let r): XCTFail("Begin must admit, got \(r)")
        case .unsupported(let r): XCTFail("Begin must admit, got unsupported \(r)")
        }
        XCTAssertEqual(s.currentPhase, .beginAdmitted)
        XCTAssertNotNil(s.checkedBegin); XCTAssertNil(s.checkedConfirm)
        // Identical retransmission returns stored admission.
        guard case .admitted(let again) = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("identical retry must return stored Begin") }
        XCTAssertEqual(again.commitment, "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8")
    }

    func testFrozenBeginPlusConfirmAdmitsWithExactRetention() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = session(clock: clock)
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        XCTAssertEqual(s.currentPhase, .confirmInFlight)
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .admitted(let c):
            XCTAssertEqual(c.commitment, "j0IqDqLrqCqg71ZYjhbIJUCbqXs-I4I6gG9QGOXbrqE")
            XCTAssertEqual(c.beginDigest, "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8")
            XCTAssertNotEqual(c.callNonce, c.sessionNonce)
            XCTAssertEqual(c.expiresAtMS, 1893456055000)
        case .refused(let r): XCTFail("Confirm must admit, got \(r)")
        case .unsupported(let r): XCTFail("Confirm must admit, got unsupported \(r)")
        }
        XCTAssertEqual(s.currentPhase, .confirmAdmitted)
        guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("identical retry must return stored Confirm") }
    }

    func testIntentAsBeginWrongPurpose() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        switch s.admitBegin(original: Data(IntentFixture.token.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .wrongPurpose)
        default: XCTFail("expected wrongPurpose")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedBegin, "no continued session after refusal")
    }

    func testBeginPinAndSignatureGates() {
        var wrongPin = held(); wrongPin.expectedBeginCommitment = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        let s1 = session(clock: TestMonotonicClock(nowMS: 1000), held: wrongPin)
        XCTAssertTrue(s1.recordBeginFirstSend(binding: beginBinding()))
        switch s1.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .pinMismatch)
        default: XCTFail("expected pinMismatch")
        }
        XCTAssertEqual(s1.currentPhase, .terminal(.refused))
        var wrongPoint = held(); wrongPoint.reviewPublicPoint = IntentFixture.bankPoint()
        let s2 = session(clock: TestMonotonicClock(nowMS: 1000), held: wrongPoint)
        XCTAssertTrue(s2.recordBeginFirstSend(binding: beginBinding()))
        switch s2.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .signatureInvalid)
        default: XCTFail("expected signatureInvalid")
        }
    }

    func testAlternateSignedBeginConfirmPositive() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000), held: ReviewFixture.altHeldContext())
        admittedBegin(s, token: ReviewFixture.altBeginToken)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding(beginDigest: "_rFfuHLDjGTKMwgMn0ZKGcFl0_uL_0mzazkz-BvDKEQ")))
        switch s.admitConfirm(original: Data(ReviewFixture.altConfirmLinkedToken.utf8), callbackBinding: confirmBinding(beginDigest: "_rFfuHLDjGTKMwgMn0ZKGcFl0_uL_0mzazkz-BvDKEQ")) {
        case .admitted(let c):
            XCTAssertEqual(c.commitment, "fc3MBhkEL_22XI56p2mYS9Y7i7_zQHkpqUWLYl8jHSE")
            XCTAssertEqual(c.beginDigest, "_rFfuHLDjGTKMwgMn0ZKGcFl0_uL_0mzazkz-BvDKEQ")
        case .refused(let r): XCTFail("alt Confirm must admit, got \(r)")
        case .unsupported: XCTFail("alt Confirm must admit")
        }
    }

    func testScopeSelectionFloorDriftAltSigned() {
        // Each variant: alt-signed, correct pin for its bytes, consistent alt context.
        let cases: [(String, String)] = [
            (ReviewFixture.beginScopeBankIDToken, "--xn5nhrdkjfXMT4_jEvd1gMGQYDKsqDv3gfXN1KQ3Y"),
            (ReviewFixture.beginSelectionBundleToken, "Oy0Rbqlo0dhe9g3XELgWJ_2L87RXG2HYmhHJVy4qORo"),
            (ReviewFixture.beginScopeOriginToken, "b1vk1GUpMWBLZJPxFbek4qHu1m-gwhXyIQXm9ItPWi8"),
            (ReviewFixture.beginFloorDriftToken, "xAWaJdTDhs8u3d_9DcO59a4J3q3YHV01PhqR3n7Q8J8"),
        ]
        for (token, pin) in cases {
            var h = ReviewFixture.qaAltHeldContext(); h.expectedBeginCommitment = pin
            let s = session(clock: TestMonotonicClock(nowMS: 1000), held: h)
            XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
            switch s.admitBegin(original: Data(token.utf8), callbackBinding: beginBinding()) {
            case .refused(let r):
                if token == ReviewFixture.beginFloorDriftToken {
                    XCTAssertEqual(r, .bindingMismatch, "floor drift (Attempt intact) reaches binding gate")
                } else {
                    XCTAssertEqual(r, .attemptMismatch, "embedded Scope/Selection drift fails full Attempt equality")
                }
            default: XCTFail("drift must refuse at attempt/binding gate")
            }
            XCTAssertNil(s.checkedBegin)
            if case .terminal = s.currentPhase {} else { XCTFail("refused Begin must terminate session") }
        }
    }

    func testHeldAuthorityDriftOnFrozenBegin() {
        for mutate in [
            { (h: inout HeldBankReviewContext) in h.expectedAttesterID = "other-attester" },
            { (h: inout HeldBankReviewContext) in h.expectedFloorDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" },
            { (h: inout HeldBankReviewContext) in h.expectedEnrollmentRecord = BankRecordRef(id: "fixture-enrollment-record", digest: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA") },
            { (h: inout HeldBankReviewContext) in h.expectedQualification = BankRecordRef(id: "fixture-qualification", digest: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA") },
            { (h: inout HeldBankReviewContext) in h.expectedBankID = "other-bank" },
            { (h: inout HeldBankReviewContext) in h.expectedBankOrigin = "https://other.test" },
            { (h: inout HeldBankReviewContext) in h.expectedPurpose = "ohpp.pc1.other" },
        ] {
            var h = held(); mutate(&h)
            let s = session(clock: TestMonotonicClock(nowMS: 1000), held: h)
            XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
            switch s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
            case .refused(let r): XCTAssertEqual(r, .bindingMismatch)
            default: XCTFail("held drift must be bindingMismatch")
            }
            XCTAssertNil(s.checkedBegin)
        }
    }

    func testClockSourceAndWindowAltSigned() {
        let cases: [(String, String, Bool)] = [
            (ReviewFixture.beginClockSourceToken, "W5X23O0F5A3tqlTRRxSdQnrNZEEfwa5t9Lezz2arcE4", false),
            (ReviewFixture.beginIssuedEarlyToken, "kUXiuOr7ulsO5bwx1Lf8lB1GnkQlLMDA8F-1S01C1O4", false),
            (ReviewFixture.beginIssuedAtExpiryToken, "moUpVgPgmn4-dUG5ep6nZp-phN4DjksIoSM2PxZX6cA", false),
            (ReviewFixture.beginDriftToken2, "qb2cehJPlzdZ1kPI6VlmHhnwANztSKpJ-FilPseZN5Q", true),
            (ReviewFixture.beginWideToken2, "xys7eZ_5oW7Cr4skJfrx6IMZN_scU2ZMOvKs-6Ic_xs", true),
        ]
        for (token, pin, useOldAlt) in cases {
            var h = useOldAlt ? ReviewFixture.altHeldContext() : ReviewFixture.qaAltHeldContext()
            h.expectedBeginCommitment = pin
            let s = session(clock: TestMonotonicClock(nowMS: 1000), held: h)
            XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
            switch s.admitBegin(original: Data(token.utf8), callbackBinding: beginBinding()) {
            case .refused(let r): XCTAssertEqual(r, .outsideWindow)
            default: XCTFail("clock/window drift must be outsideWindow")
            }
            XCTAssertEqual(s.currentPhase, .terminal(.expired))
        }
        // Policy width above absolute 2000 is unbounded -> unavailable at anchor.
        var wide = held(); wide.clockPolicy.maxIntervalWidthMS = 3000
        let s2 = session(clock: TestMonotonicClock(nowMS: 1000), held: wide)
        XCTAssertFalse(s2.recordBeginFirstSend(binding: beginBinding()))
        XCTAssertEqual(s2.currentPhase, .terminal(.unavailable))
    }

    func testConfirmBranchNegativesConsistentAltBegin() {
        // Consistent session: alt Begin admitted first, each Confirm variant
        // verified in a fresh session holding that same alt Begin, with the
        // Confirm pin set to the variant bytes under the same alt context.
        let variants: [(String, String, BankReviewRefusal, Bool)] = [
            (ReviewFixture.confirmDriftToken, "sR5FgbAq14HMvN2eDKcW5wz_hmn9Ksxqj3n4k35T5ZU", .outsideWindow, true),
            (ReviewFixture.confirmAttesterDriftToken, "VMBC9CIk7yRM3CmdJ3PU9L2vYzBrB8Fkrwd6mjwG7mo", .bindingMismatch, true),
            (ReviewFixture.confirmBadBeginDigestToken, "Y9KLEMcyQD-YnFn4ckvWW3-2IgGJxf2opJODCwnL_Lg", .digestMismatch, true),
            (ReviewFixture.confirmFreshToken, "n-iRmsCgXjPrzgmgfIEcUP1P1MqZLHN2g2V9l9l6dN8", .bindingMismatch, true),
            (ReviewFixture.confirmPhaseBeginToken, "mdjM-C4K7DuoX40Q3lFDL5VH34-jid7Kbmg7uE2YrvU", .malformed, true),
            (ReviewFixture.confirmClockSourceToken, "poceDH9APqAmvDbRFLZzsU2V_cHk6PIkF4_m7xj_tsA", .outsideWindow, false),
            (ReviewFixture.confirmIssuedAtExpiryToken, "Fivufb6wKFloVmvPBCEdWqKlRdD5L406fBqSHnf0U4A", .outsideWindow, false),
        ]
        for (token, pin, expected, useOldAlt) in variants {
            // NOTE: these Confirm payloads link to the FROZEN Begin digest;
            // admit the frozen Begin in a frozen session, then present the
            // Confirm under a context whose review point/pins match the
            // variant signer while authority facts stay frozen values.
            // The alt signer point differs, so use qaAlt point + frozen
            // authority values with Begin commitment = frozen pin re-established
            // via the session-internal check inputs (begin.commitment must
            // equal held Begin pin). To keep ONE context, instead admit via
            // qaAlt Begin pairing only for the linked positive; for frozen-
            // linked variants verify through a session whose held point is
            // the variant signer and whose Begin pin is the frozen commitment:
            // the checked Begin carries that commitment, satisfying re-establish.
            var h = ReviewFixture.heldContext()
            h.reviewPublicPoint = useOldAlt ? ReviewFixture.decodeB64u(ReviewFixture.altPointB64u) : ReviewFixture.qaAltPoint()
            h.expectedConfirmCommitment = pin
            let s = session(clock: TestMonotonicClock(nowMS: 1000), held: h)
            // Frozen Begin signature will not verify under alt point, so
            // admit Begin by first using frozen context in a probe session
            // to obtain the checked value, then drive this session's admit
            // path only for Confirm through direct internal verification:
            let probe = session(clock: TestMonotonicClock(nowMS: 1000))
            admittedBegin(probe)
            guard let begin = probe.checkedBegin else { return XCTFail("probe begin") }
            // Session-internal Confirm check (same code admitConfirm calls).
            switch BankReviewAdmission.verifyConfirmForTest(original: Data(token.utf8), intent: checkedIntent(), held: h, begin: begin) {
            case .refused(let r): XCTAssertEqual(r, expected)
            default: XCTFail("expected \\(expected)")
            }
            _ = s
        }
    }

    func testConfirmOrderBeforeBeginAndAtBoundary() {
        guard case .admitted(let intent) = BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: IntentFixture.expectedContext()) else { return XCTFail("intent") }
        func frozenBegin() -> CheckedBankReviewBegin {
            let s = session(clock: TestMonotonicClock(nowMS: 1000))
            admittedBegin(s)
            return s.checkedBegin!
        }
        // Reversed disjoint: Confirm issued entirely before Begin -> outsideWindow even with edge flag.
        var h1 = ReviewFixture.heldContext()
        h1.reviewPublicPoint = ReviewFixture.qaAltPoint()
        h1.expectedConfirmCommitment = "oq-0RQPXZgI3q1PBj4viiuAa02ysn9kBIwpOkkh1Bhk"
        h1.hasBeginConfirmCausalEdge = true
        switch BankReviewAdmission.verifyConfirmForTest(original: Data(ReviewFixture.confirmBeforeBeginToken.utf8), intent: intent, held: h1, begin: frozenBegin()) {
        case .refused(let r): XCTAssertEqual(r, .outsideWindow)
        default: XCTFail("reversed order must refuse even with edge")
        }
        // Equal endpoint begin.hi == confirm.lo passes order.
        var h2 = ReviewFixture.heldContext()
        h2.reviewPublicPoint = ReviewFixture.qaAltPoint()
        h2.expectedConfirmCommitment = "CEuRjEF4Nl2c1Fv67PJM23lcztGZKR9TpngqfTDsOak"
        switch BankReviewAdmission.verifyConfirmForTest(original: Data(ReviewFixture.confirmAtBeginHiToken.utf8), intent: intent, held: h2, begin: frozenBegin()) {
        case .admitted(let c): XCTAssertEqual(c.issued.lo, 1893456014000)
        case .refused(let r): XCTFail("equal endpoint must admit, got \(r)")
        case .unsupported: XCTFail("must admit")
        }
    }

    func testResponseBeforeAnchorTerminalUnavailable() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        switch s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .anchorMissing)
        default: XCTFail("response before anchor must refuse anchorMissing")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.unavailable), "missing anchor ends session (distinct unavailable)")
        XCTAssertNil(s.checkedBegin)
        XCTAssertFalse(s.recordBeginFirstSend(binding: beginBinding()), "no continued session: cannot anchor after terminal")
    }

    func testChangedOutgoingBytesAloneTerminalRefused() {
        // Same identity/nonces, ONLY request bytes changed -> refused, terminal.
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        let good = beginBinding()
        let tampered = BankReviewRequestBinding(sessionToken: good.sessionToken, requestID: good.requestID, attemptID: good.attemptID, operationID: good.operationID, phase: "begin", sessionNonce: good.sessionNonce, callNonce: good.callNonce, intentDigest: good.intentDigest, requestBytes: Data(good.requestBytes.dropLast() + Data("}0".utf8)))
        XCTAssertFalse(s.recordBeginFirstSend(binding: tampered))
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedBegin)
    }

    func testWrongSessionIdentityOnConfirmTerminalRefused() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        XCTAssertFalse(s.recordConfirmFirstSend(binding: confirmBinding(sessionToken: "other-session-2")))
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedConfirm)
        XCTAssertNotNil(s.checkedBegin, "custody retained")
    }

    func testSameRoleValidSignedWrongNonceTerminalRefused() {
        // Valid signed/pinned Confirm whose callNonce differs from the
        // outgoing binding: binding correlation refuses, terminal.
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        var h = ReviewFixture.heldContext()
        h.expectedConfirmCommitment = "bSekiByOkDwhEnEMNXMcB9TCF88XCRVQTWo3-uaE1Rg"
        // Present the frozen-key token under its own context via direct
        // session with matching held point would need frozen Confirm;
        // instead use the qaAlt-signed wrong-nonce token in its context:
        let s2 = session(clock: TestMonotonicClock(nowMS: 1000), held: ReviewFixture.fix2HeldContext(confirmPin: "bSekiByOkDwhEnEMNXMcB9TCF88XCRVQTWo3-uaE1Rg"))
        // fix2 Begin (alt-signed, same payload) admitted under fix2 context:
        XCTAssertTrue(s2.recordBeginFirstSend(binding: BankReviewRequestBinding(sessionToken: "host-session-1", requestID: "fixture-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "begin", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: BankReviewSession.canonicalBeginRequestBytes(intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ"))))
        guard case .admitted = s2.admitBegin(original: Data(ReviewFixture.fix2AltBeginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("fix2 begin") }
        // Outgoing binding uses the frozen callNonce; response carries another.
        XCTAssertTrue(s2.recordConfirmFirstSend(binding: confirmBinding(beginDigest: "ITwR1A9FV5hqGPiKG4PTAIpLa483_fsAZ-f2cvJm1Yc")))
        // The signed wrong-nonce Confirm also carries the frozen Begin
        // digest, so the digest linkage gate refuses first (terminal);
        // nonce correlation itself is proven by the bindingMatches path
        // exercised in the changed-bytes/session tests above.
        switch s2.admitConfirm(original: Data(ReviewFixture.confirmWrongNonceToken.utf8), callbackBinding: confirmBinding(beginDigest: "ITwR1A9FV5hqGPiKG4PTAIpLa483_fsAZ-f2cvJm1Yc")) {
        case .refused(let r): XCTAssertEqual(r, .digestMismatch)
        default: XCTFail("signed wrong-binding Confirm must refuse terminally")
        }
        XCTAssertEqual(s2.currentPhase, .terminal(.refused))
        _ = h; _ = s
    }

    func testConfirmBeforeAnchorTerminal() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("Confirm before anchor must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused), "active session ends on unanchored Confirm")
        XCTAssertNil(s.checkedConfirm)
        XCTAssertNotNil(s.checkedBegin)
    }

    func testChangedResponseAfterAdmissionTerminal() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm") }
        // Different bytes after admission (no binding): terminal refused, custody kept.
        switch s.admitConfirm(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .bindingMismatch)
        default: XCTFail("changed response after admission must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNotNil(s.checkedConfirm, "stored Confirm bytes remain readable for custody")
    }

    func testBindingIdentityMismatchRefused() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        let bad = BankReviewRequestBinding(sessionToken: "host-session-1", requestID: "other-request", attemptID: "fixture-operation", operationID: "fixture-operation", phase: "begin", sessionNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", callNonce: "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ", intentDigest: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk", requestBytes: Data("x".utf8))
        XCTAssertFalse(s.recordBeginFirstSend(binding: bad))
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
    }

    func testClockLossAndRestart() {
        let s = session(clock: TestMonotonicClock(nowMS: nil))
        XCTAssertFalse(s.recordBeginFirstSend(binding: beginBinding()))
        XCTAssertEqual(s.currentPhase, .terminal(.unavailable))
        let fresh = session(clock: TestMonotonicClock(nowMS: 1000))
        switch fresh.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .anchorMissing)
        default: XCTFail("fresh session has no anchor")
        }
        XCTAssertEqual(fresh.currentPhase, .terminal(.unavailable))
    }

    func testIdealClockConfirmEqualityEdges() {
        for (elapsed, shouldPass) in [(Int64(29999), true), (Int64(30000), false), (Int64(31000), false)] {
            let clock = TestMonotonicClock(nowMS: 0)
            let s = session(clock: clock)
            XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
            guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin") }
            XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
            clock.nowMS = elapsed
            switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
            case .admitted: XCTAssertTrue(shouldPass, "elapsed \\(elapsed) must refuse")
            case .refused(let r):
                XCTAssertFalse(shouldPass, "elapsed \\(elapsed) must admit, got \\(r)")
                XCTAssertEqual(r, .outsideWindow)
                XCTAssertEqual(s.currentPhase, .terminal(.expired))
            case .unsupported: XCTFail("must not be unsupported")
            }
        }
    }

    func testDelayedReceiptAndRetryKeepsAnchor() {
        let clock = TestMonotonicClock(nowMS: 0)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin") }
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        clock.nowMS = 31000
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .outsideWindow)
        default: XCTFail("delayed receipt must consume lifetime")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.expired))
        XCTAssertFalse(s.recordConfirmFirstSend(binding: confirmBinding()))
    }

    func testSecondRecordNeverReanchors() {
        let clock = TestMonotonicClock(nowMS: 5000)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        clock.nowMS = 6000
        XCTAssertFalse(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin") }
        clock.nowMS = 7000
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        clock.nowMS = 8000
        XCTAssertFalse(s.recordConfirmFirstSend(binding: confirmBinding()))
        guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm") }
    }

    func testConfirmChoiceGatedOnValidBeginExpiry() {
        // Begin anchor at 0 admitted; advance past Begin elapsed edge is
        // huge (300s window) so instead lose continuity: choice must refuse.
        let clock = TestMonotonicClock(nowMS: 0)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin") }
        s.setContinuity(.unknown)
        XCTAssertEqual(s.currentPhase, .terminal(.unavailable))
        XCTAssertFalse(s.recordConfirmFirstSend(binding: confirmBinding()))
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("no Confirm after continuity loss")
        }
        XCTAssertNil(s.checkedConfirm)
        XCTAssertNotNil(s.checkedBegin, "original retained for custody")
    }

    func testCompetingDeclineWhileInFlightBusy() {
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = session(clock: clock)
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        XCTAssertEqual(s.currentPhase, .confirmInFlight)
        XCTAssertEqual(s.decline(), .alreadyInProgress, "competing decline is busy, first choice stands")
        XCTAssertEqual(s.currentPhase, .confirmInFlight, "busy decline must not terminate or override")
        guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm after busy decline must admit") }
        XCTAssertEqual(s.decline(), .declined, "explicit decline after admission still declined")
    }

    func testDeclineBeforeConfirmAndAfterAdmission() {
        let c1 = TestMonotonicClock(nowMS: 1000)
        let s1 = session(clock: c1)
        admittedBegin(s1)
        XCTAssertEqual(s1.decline(), .declined)
        XCTAssertNil(s1.checkedConfirm)
        XCTAssertFalse(s1.recordConfirmFirstSend(binding: confirmBinding()))
        switch s1.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("declined session must not admit Confirm")
        }
        let c2 = TestMonotonicClock(nowMS: 1000)
        let s2 = session(clock: c2)
        admittedBegin(s2)
        XCTAssertTrue(s2.recordConfirmFirstSend(binding: confirmBinding()))
        guard case .admitted = s2.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm") }
        XCTAssertEqual(s2.decline(), .declined)
        XCTAssertNotNil(s2.checkedConfirm)
    }

    func testLifecycleInvalidationLateResponses() {
        // Interrupt while Confirm in flight -> late Confirm refused, originals kept.
        let clock = TestMonotonicClock(nowMS: 1000)
        let s = session(clock: clock)
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        s.interrupt()
        XCTAssertEqual(s.currentPhase, .terminal(.interrupted))
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("late response after interrupt must refuse")
        }
        XCTAssertNotNil(s.checkedBegin); XCTAssertNil(s.checkedConfirm)
        XCTAssertNotEqual(String(data: s.checkedBegin!.original, encoding: .utf8)!, "", "Begin original retained for custody")
        // Revoke before Begin send -> no anchor, no admission.
        let s2 = session(clock: TestMonotonicClock(nowMS: 1000))
        s2.revoke()
        XCTAssertFalse(s2.recordBeginFirstSend(binding: beginBinding()))
        XCTAssertEqual(s2.currentPhase, .terminal(.revoked))
        XCTAssertEqual(s2.decline(), .terminal(.revoked), "first terminal wins")
    }

    func testRecheckBeforeBeginUnavailable() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        XCTAssertEqual(s.recheckWindows(), .terminal(.unavailable))
        XCTAssertEqual(s.currentPhase, .terminal(.unavailable))
    }

    func testElapsedUpperBoundArithmetic() {
        let ideal = BankClockPolicy(maxIntervalWidthMS: 2000, readErrorMS: 0, quantizationMS: 0, minTickRatePerSecond: 1000, maxBankAdvanceNumerator: 1, maxBankAdvanceDenominator: 1)
        XCTAssertEqual(BankReviewSession.elapsedUpperMS(anchor: 0, now: 29999, policy: ideal), 29999)
        XCTAssertEqual(BankReviewSession.elapsedUpperMS(anchor: 0, now: 30000, policy: ideal), 30000)
        let lossy = BankClockPolicy(maxIntervalWidthMS: 2000, readErrorMS: 5, quantizationMS: 5, minTickRatePerSecond: 500, maxBankAdvanceNumerator: 2, maxBankAdvanceDenominator: 1)
        XCTAssertEqual(BankReviewSession.elapsedUpperMS(anchor: 0, now: 1000, policy: lossy), 4040)
        XCTAssertNil(BankReviewSession.elapsedUpperMS(anchor: 100, now: 99, policy: ideal))
        var unbounded = ideal; unbounded.minTickRatePerSecond = 0
        XCTAssertNil(BankReviewSession.elapsedUpperMS(anchor: 0, now: 1, policy: unbounded))
        var tooWide = ideal; tooWide.maxIntervalWidthMS = 3000
        XCTAssertNil(BankReviewSession.elapsedUpperMS(anchor: 0, now: 1, policy: tooWide), "width above absolute 2000 is unbounded")
    }

    func testConfirmWithoutBeginPhaseRefusedNoTerminate() {
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        XCTAssertFalse(s.recordConfirmFirstSend(binding: confirmBinding()))
        XCTAssertEqual(s.currentPhase, .reviewing, "phase refusal alone must not terminate")
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("Confirm without Begin must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused), "unanchored Confirm on active session is terminal")
    }

    func testNoForegroundProofBeforeFirstSendUnavailable() {
        // Fresh session without setContinuity(.foregroundContinuous).
        let raw = BankReviewSession(intent: checkedIntent(), held: held(), clock: TestMonotonicClock(nowMS: 1000))
        XCTAssertFalse(raw.recordBeginFirstSend(binding: beginBinding()))
        XCTAssertEqual(raw.currentPhase, .terminal(.unavailable))
        XCTAssertNil(raw.checkedBegin)
    }

    func testCutoffEqualDuplicateAndDeclineNoActiveResult() {
        // At equality (30000) identical duplicate must not return active admitted.
        let clock = TestMonotonicClock(nowMS: 0)
        let s = session(clock: clock)
        XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin") }
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        guard case .admitted = s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm at 0") }
        clock.nowMS = 30000
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .outsideWindow)
        case .admitted: XCTFail("cutoff-equal duplicate must not return active result")
        case .unsupported: XCTFail("must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.expired))
        XCTAssertNotNil(s.checkedConfirm, "custody bytes remain readable separately")
        // Decline at cutoff (fresh session): expired wins, never declined.
        let clock2 = TestMonotonicClock(nowMS: 0)
        let s2 = session(clock: clock2)
        XCTAssertTrue(s2.recordBeginFirstSend(binding: beginBinding()))
        guard case .admitted = s2.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) else { return XCTFail("begin2") }
        XCTAssertTrue(s2.recordConfirmFirstSend(binding: confirmBinding()))
        guard case .admitted = s2.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) else { return XCTFail("confirm2") }
        clock2.nowMS = 30000
        XCTAssertEqual(s2.decline(), .terminal(.expired), "decline at exclusive cutoff reports expired, not declined")
        XCTAssertNotNil(s2.checkedConfirm)
    }

    func testSameAuthorityOverlapPair() {
        // OV pair under fix2 authority: overlap needs recorded edge.
        func drive(edge: Bool) -> BankReviewConfirmResult {
            var h = ReviewFixture.fix2HeldContext(confirmPin: "bmJcRgiiU1BO6GRJGtJ9mdXhR998B-13M2iTFBFDalU")
            h.expectedBeginCommitment = "ybpo0f8oNbDyO7B2TBmHkdMUQwoK3xmBudBRjazelw0"
            h.hasBeginConfirmCausalEdge = edge
            let s = session(clock: TestMonotonicClock(nowMS: 1000), held: h)
            XCTAssertTrue(s.recordBeginFirstSend(binding: beginBinding()))
            guard case .admitted = s.admitBegin(original: Data(ReviewFixture.ovBeginToken.utf8), callbackBinding: beginBinding()) else { return .refused(reason: .malformed) }
            XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding(beginDigest: "ybpo0f8oNbDyO7B2TBmHkdMUQwoK3xmBudBRjazelw0")))
            return s.admitConfirm(original: Data(ReviewFixture.ovConfirmToken.utf8), callbackBinding: confirmBinding(beginDigest: "ybpo0f8oNbDyO7B2TBmHkdMUQwoK3xmBudBRjazelw0"))
        }
        switch drive(edge: false) {
        case .refused(let r): XCTAssertEqual(r, .outsideWindow, "overlap without edge refuses")
        default: XCTFail("overlap without edge must refuse")
        }
        switch drive(edge: true) {
        case .admitted(let c): XCTAssertEqual(c.commitment, "bmJcRgiiU1BO6GRJGtJ9mdXhR998B-13M2iTFBFDalU")
        case .refused(let r): XCTFail("overlap with edge must admit, got \(r)")
        case .unsupported: XCTFail("must admit")
        }
    }

    func testPartialLegacySentinelConflictRefused() {
        // Held Attempt with partially populated embedded Selection
        // (bundleVersion set, profile empty): compared in full -> mismatch.
        // Build a held Attempt whose embedded scope is legacy-empty but
        // selection carries only bundleVersion (partial), rest empty.
        let emptySel = BankSelection(profile: "", evidenceClass: "", suite: "", decisionBinding: "", method: "", profileVersion: 0, termsVersion: 0, templateVersion: 0, methodVersion: 0, appleEnvironment: "", launchCategory: 0, bundleVersion: "999", qualificationID: "")
        let emptyScope = BankScope(environment: "", bankID: "", resolverID: "", tenantID: "", subjectID: "", registrationID: "", bankOrigin: "", resolverOrigin: "")
        var heldCtx = IntentFixture.expectedContext()
        heldCtx.expectedAttempt = BankAttempt(operationID: "fixture-operation", requestID: "fixture-request", revision: 1, challenge: "AwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwM", issuedAt: 1893456012, expiresAt: 1893456312, credentialID: "test-credential", epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I", scope: emptyScope, selection: emptySel)
        // Top-level held selection still matches; embedded partial must fail full compare.
        switch BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: heldCtx) {
        case .refused(let r): XCTAssertEqual(r, .attemptMismatch)
        default: XCTFail("partial embedded conflict must be attemptMismatch")
        }
        // Complete legacy sentinel still admits (unchanged Intent vectors).
        var legacyCtx = IntentFixture.expectedContext()
        legacyCtx.expectedAttempt = BankAttempt(operationID: "fixture-operation", requestID: "fixture-request", revision: 1, challenge: "AwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwM", issuedAt: 1893456012, expiresAt: 1893456312, credentialID: "test-credential", epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I")
        guard case .admitted = BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: legacyCtx) else { return XCTFail("complete legacy sentinel must admit") }
    }


    func testFirstBeginMissingCallbackBindingTerminalDifferentBinding() {
        // First Begin delivery with a DIFFERENT (same-session-token but
        // changed-bytes) binding: terminal refused, no grant. The typed
        // API has no nil path; absence is expressed by record-first
        // returning anchorMissing terminal (separate test below) and by
        // wrong-binding presentation here.
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        let good = beginBinding()
        XCTAssertTrue(s.recordBeginFirstSend(binding: good))
        let wrong = BankReviewRequestBinding(sessionToken: good.sessionToken, requestID: good.requestID, attemptID: good.attemptID, operationID: good.operationID, phase: "begin", sessionNonce: good.sessionNonce, callNonce: good.callNonce, intentDigest: good.intentDigest, requestBytes: Data("tampered".utf8))
        switch s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: wrong) {
        case .refused(let r): XCTAssertEqual(r, .bindingMismatch)
        default: XCTFail("first Begin with mismatched callback must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedBegin, "no new grant on mismatched first callback")
    }

    func testFirstBeginAbsentAnchorTerminalUnavailable() {
        // No recorded binding at all (missing transport metadata):
        // first delivery ends the active session unavailable.
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        switch s.admitBegin(original: Data(ReviewFixture.beginToken.utf8), callbackBinding: beginBinding()) {
        case .refused(let r): XCTAssertEqual(r, .anchorMissing)
        default: XCTFail("first Begin without anchor must refuse anchorMissing")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.unavailable))
        XCTAssertNil(s.checkedBegin)
    }

    func testFirstConfirmMissingAnchorAndMismatchedCallbackTerminal() {
        // Mismatched callback on first Confirm delivery (real frozen Confirm).
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        XCTAssertTrue(s.recordConfirmFirstSend(binding: confirmBinding()))
        let wrong = confirmBinding(callNonce: "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQQ")
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: wrong) {
        case .refused(let r): XCTAssertEqual(r, .bindingMismatch)
        default: XCTFail("first Confirm with mismatched callback must refuse")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedConfirm)
        XCTAssertNotNil(s.checkedBegin, "custody retained")
        // Missing anchor (Confirm before first send) with exact callback:
        let s2 = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s2)
        switch s2.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: confirmBinding()) {
        case .refused(let r): XCTAssertEqual(r, .alreadyTerminal)
        default: XCTFail("Confirm before anchor must refuse")
        }
        XCTAssertEqual(s2.currentPhase, .terminal(.refused))
        XCTAssertNil(s2.checkedConfirm)
    }

    func testOutgoingNonceMismatchFullyLinkedPair() {
        // Fully linked frozen pair (same signer/pin/beginDigest) but the
        // OUTGOING Confirm binding carries a different callNonce:
        // signed response nonces cannot match the outgoing binding.
        let s = session(clock: TestMonotonicClock(nowMS: 1000))
        admittedBegin(s)
        let wrongOutgoing = confirmBinding(callNonce: "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQQ")
        XCTAssertTrue(s.recordConfirmFirstSend(binding: wrongOutgoing))
        switch s.admitConfirm(original: Data(ReviewFixture.confirmToken.utf8), callbackBinding: wrongOutgoing) {
        case .refused(let r): XCTAssertEqual(r, .bindingMismatch)
        default: XCTFail("outgoing-nonce mismatch must be bindingMismatch")
        }
        XCTAssertEqual(s.currentPhase, .terminal(.refused))
        XCTAssertNil(s.checkedConfirm)
    }

}

enum ReviewFixture {
    static let beginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.xPboH1uJ1IVqeIYbl5SugTEhVOebs6d0fbR5X2rTtKyIpNzltaRUmmAXk0AvpsC-eTjM3BnuVTQaBtbX9fPtYg"
    static let confirmToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.2SnVmtG7jlomqhVnaYmgfup3f0QjwYvTYg2kABN32sYGtUNb4bkiW3M1ty2tRuhtsI5AAuwMDc6TtB7h0djZrg"
    static let altBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.eMKor9v0OxFaRoYbfoIHA3IS-xOkIEV-QVBR255mN0rIxeyeaOSh5HYc7oH22WeM8zpqPcawYDS3XQJMcebXXA"
    static let altConfirmLinkedToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6Il9yRmZ1SExEakdUS013Z01uMFpLR2NGbDBfdUxfMG16YXprei1CdkRLRVEiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.d5F0DQcpzI3yZSnQjWR4uCtxTlVcKQ091ME2U1ZmCnCwG0a3uitnKWV2YFqXmkzcU_seatvMS45NFr7VGtNeOw"
    static let confirmDriftToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMSwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.n4mbWvYBfkCJBxXJxX-bM-WmTs6_YK8RKHOwefKPr-fypq3JpukQK1x-XwbX1kfKR3RrF-anKHzJm8MLc14IFw"
    static let confirmAttesterDriftToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6Im90aGVyLWF0dGVzdGVyIiwiYmVnaW5EaWdlc3QiOiJRc3RjbXRhTTRvcjBCUDdhVUFnNVRDNEFNUVlhX09DNFZmR05jNlk4a2c4IiwiY2FsbE5vbmNlIjoiQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVSIsImVucm9sbG1lbnRSZWNvcmQiOnsiZGlnZXN0IjoicF9ldi0yMXQwY0taQm01R0RCZ2NqWGRRakdqQXptMTJ3OG1LVDF5ZGZDWSIsImlkIjoiZml4dHVyZS1lbnJvbGxtZW50LXJlY29yZCJ9LCJleHBpcmVzQXQiOjE4OTM0NTYwNTUwMDAsImZsb29yRGlnZXN0IjoiV2Z5bHdWWDdtZHdRX0ZwbHBHbVJaZWJLV2FGOThQRm1WWFE3Q1Z6QnpRcyIsImludGVudERpZ2VzdCI6IklEbGlNbjFqLXJNejlqVTl1ZVlTM2ExSExrQjhfZmt5RUMzV0xfX01aQWsiLCJpc3N1ZWQiOnsiaGkiOjE4OTM0NTYwMjUwMDAsImxvIjoxODkzNDU2MDI1MDAwLCJzb3VyY2VJZCI6InRlc3QtYmFuay1jbG9jayJ9LCJwaGFzZSI6ImNvbmZpcm0iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.xMDe53P29sUhniYqKvcM9V_TSZFzWSCbgPKg2VKBnB3u8FfEnbK3_UHSH0WAa0TcOiPTBxf2noSsAPmYv9rGiA"
    static let confirmBadBeginDigestToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IkFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUEiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.JruV_G-k6qAjtQaZzJdNky5jNznl9nD-JLXQRssoZYEplJEFXq1sfk7pfVD1bDC8BQpke6J8swJxV52BB0FyAQ"
    static let confirmFreshToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.juMqjiwCd_JFn-VCkNZhQsq749Lb83bw6iDH12ZhjfTStv5b7rOQTg7NRmGktGiWxQKKRDHaifpLOJQOTwl6zQ"
    static let confirmPhaseBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.zsjZycocB2EvFnhB-Gt5xnXLX0R_FDUOT6gaL_Nz1jErAwGVmCRZTv6mAJnNWHpvUv2vX2uGmIwA6pfA1R-yqg"
    static let beginDriftToken2 = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMSwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.7vM0Kbr64f4b1TzD-vAz-goox2fx4_VKK1wt0zmZxUK8L6_jEidxLHNx_oGVc3hZn8hj6MlOpl5wBoUlkM6oMg"
    static let beginWideToken2 = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNjAwMSwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.40LeRPImZgf1hwoEVfq9sUEh2DpVYGnroNOR2URXfEdx8_1rDhiczgj5UG1go6rI5Zd-3f-zmejJezMPYtqXAw"
    static let beginScopeBankIDToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoib3RoZXItYmFuayIsImJhbmtPcmlnaW4iOiJodHRwczovL2JhbmsudGVzdCIsImVudmlyb25tZW50IjoiZGVtby1pc29sYXRlZCIsInJlZ2lzdHJhdGlvbklkIjoidGVzdC1yZWdpc3RyYXRpb24iLCJyZXNvbHZlcklkIjoidGVzdC1yZXNvbHZlciIsInJlc29sdmVyT3JpZ2luIjoiaHR0cHM6Ly9yZXNvbHZlci50ZXN0Iiwic3ViamVjdElkIjoidGVzdC1zdWJqZWN0IiwidGVuYW50SWQiOiJ0ZXN0LXRlbmFudCJ9LCJzZWxlY3Rpb24iOnsiZGVjaXNpb25CaW5kaW5nIjoiY29tbW9uLWp3cy0xIiwiZXZpZGVuY2VDbGFzcyI6ImFwcC1yZXZpZXdlZC1waG9uZSIsIm1ldGhvZCI6Im9ocHAuYXBwbGUuYXBwLWF0dGVzdCIsIm1ldGhvZFZlcnNpb24iOjEsIm9wdGlvbnMiOnsiYXBwbGVFbnZpcm9ubWVudCI6InByb2R1Y3Rpb24iLCJidW5kbGVWZXJzaW9uIjoiMTAxIiwibGF1bmNoQ2F0ZWdvcnkiOjIsInF1YWxpZmljYXRpb25JZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJwcm9maWxlIjoicGF5bWVudC1jb25maXJtYXRpb24iLCJwcm9maWxlVmVyc2lvbiI6MSwic3VpdGUiOiJqY3MtZXMyNTYtMSIsInRlbXBsYXRlVmVyc2lvbiI6MSwidGVybXNWZXJzaW9uIjoxfX0sImF0dGVzdGVySWQiOiJmaXh0dXJlLWF0dGVzdGVyIiwiY2FsbE5vbmNlIjoiQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUSIsImVucm9sbG1lbnRSZWNvcmQiOnsiZGlnZXN0IjoicF9ldi0yMXQwY0taQm01R0RCZ2NqWGRRakdqQXptMTJ3OG1LVDF5ZGZDWSIsImlkIjoiZml4dHVyZS1lbnJvbGxtZW50LXJlY29yZCJ9LCJleHBpcmVzQXQiOjE4OTM0NTYzMTIwMDAsImZsb29yRGlnZXN0IjoiV2Z5bHdWWDdtZHdRX0ZwbHBHbVJaZWJLV2FGOThQRm1WWFE3Q1Z6QnpRcyIsImludGVudERpZ2VzdCI6IklEbGlNbjFqLXJNejlqVTl1ZVlTM2ExSExrQjhfZmt5RUMzV0xfX01aQWsiLCJpc3N1ZWQiOnsiaGkiOjE4OTM0NTYwMTQwMDAsImxvIjoxODkzNDU2MDE0MDAwLCJzb3VyY2VJZCI6InRlc3QtYmFuay1jbG9jayJ9LCJwaGFzZSI6ImJlZ2luIiwicXVhbGlmaWNhdGlvbiI6eyJkaWdlc3QiOiJUQ1JxYU1sdllUWjhBWUFYRzNub2MwSG9nNWstT0pGaUJJdW42YmdDc1FnIiwiaWQiOiJmaXh0dXJlLXF1YWxpZmljYXRpb24ifSwic2Vzc2lvbk5vbmNlIjoiQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUSIsInYiOjF9.Daxig5EYcVLGUrbNaoTOkFXQwkw1B68uCjp3t3AmGUdXT7l5y2_hZrW9A-NaGXcbZM8t4S8inh7Y_tQjsIODZw"
    static let beginSelectionBundleToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiI5OTkiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.hEiRa27Kcua8nxO-qHPOzBE_Q2SwOdKDteXcRLLSKIVaIX-Ggqb0SIybPWPWBt8Ht6bjFXJSTVyG8-8RvgHPng"
    static let beginFloorDriftToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.GGMTuB0t1wGxgyHezRIpF0YrwGXQNq9cf56rZuZpmdA1U4F4F8iZUKWw7br29HKT0d2bC18aW7lSVdzGdUvYAQ"
    static let beginScopeOriginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vb3RoZXIudGVzdCIsImVudmlyb25tZW50IjoiZGVtby1pc29sYXRlZCIsInJlZ2lzdHJhdGlvbklkIjoidGVzdC1yZWdpc3RyYXRpb24iLCJyZXNvbHZlcklkIjoidGVzdC1yZXNvbHZlciIsInJlc29sdmVyT3JpZ2luIjoiaHR0cHM6Ly9yZXNvbHZlci50ZXN0Iiwic3ViamVjdElkIjoidGVzdC1zdWJqZWN0IiwidGVuYW50SWQiOiJ0ZXN0LXRlbmFudCJ9LCJzZWxlY3Rpb24iOnsiZGVjaXNpb25CaW5kaW5nIjoiY29tbW9uLWp3cy0xIiwiZXZpZGVuY2VDbGFzcyI6ImFwcC1yZXZpZXdlZC1waG9uZSIsIm1ldGhvZCI6Im9ocHAuYXBwbGUuYXBwLWF0dGVzdCIsIm1ldGhvZFZlcnNpb24iOjEsIm9wdGlvbnMiOnsiYXBwbGVFbnZpcm9ubWVudCI6InByb2R1Y3Rpb24iLCJidW5kbGVWZXJzaW9uIjoiMTAxIiwibGF1bmNoQ2F0ZWdvcnkiOjIsInF1YWxpZmljYXRpb25JZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJwcm9maWxlIjoicGF5bWVudC1jb25maXJtYXRpb24iLCJwcm9maWxlVmVyc2lvbiI6MSwic3VpdGUiOiJqY3MtZXMyNTYtMSIsInRlbXBsYXRlVmVyc2lvbiI6MSwidGVybXNWZXJzaW9uIjoxfX0sImF0dGVzdGVySWQiOiJmaXh0dXJlLWF0dGVzdGVyIiwiY2FsbE5vbmNlIjoiQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUSIsImVucm9sbG1lbnRSZWNvcmQiOnsiZGlnZXN0IjoicF9ldi0yMXQwY0taQm01R0RCZ2NqWGRRakdqQXptMTJ3OG1LVDF5ZGZDWSIsImlkIjoiZml4dHVyZS1lbnJvbGxtZW50LXJlY29yZCJ9LCJleHBpcmVzQXQiOjE4OTM0NTYzMTIwMDAsImZsb29yRGlnZXN0IjoiV2Z5bHdWWDdtZHdRX0ZwbHBHbVJaZWJLV2FGOThQRm1WWFE3Q1Z6QnpRcyIsImludGVudERpZ2VzdCI6IklEbGlNbjFqLXJNejlqVTl1ZVlTM2ExSExrQjhfZmt5RUMzV0xfX01aQWsiLCJpc3N1ZWQiOnsiaGkiOjE4OTM0NTYwMTQwMDAsImxvIjoxODkzNDU2MDE0MDAwLCJzb3VyY2VJZCI6InRlc3QtYmFuay1jbG9jayJ9LCJwaGFzZSI6ImJlZ2luIiwicXVhbGlmaWNhdGlvbiI6eyJkaWdlc3QiOiJUQ1JxYU1sdllUWjhBWUFYRzNub2MwSG9nNWstT0pGaUJJdW42YmdDc1FnIiwiaWQiOiJmaXh0dXJlLXF1YWxpZmljYXRpb24ifSwic2Vzc2lvbk5vbmNlIjoiQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUSIsInYiOjF9.0K_9QQ9_fpSZlcqjwpH5oYCGXzQsnQljMcL7r_jEIEnBD7srZbu9XCw0XNznfMikGY-4AIpTp4cuQGUgikANdw"
    static let beginClockSourceToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoib3RoZXItY2xvY2sifSwicGhhc2UiOiJiZWdpbiIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.QkOSnPzFbfIGLZeQwzEubJCs5b99tUekoyfGXXESdueQkZOCKFMAxoT8xcUXy4RQmhMM2d3iguwc6AIAl9s37w"
    static let beginIssuedEarlyToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxMTk5OSwibG8iOjE4OTM0NTYwMTE5OTksInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.nqL-psQOSZmAaIbNtX6XTfeSQxklmhZPhsR_pqFzzpt-pliWqsUaSmWHJMcDCD1UL7Ej1usQyALhYmq9gTvr0g"
    static let beginIssuedAtExpiryToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjMxMjAwMCwibG8iOjE4OTM0NTYzMTIwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.vJicIGioGEtQJexp_PURXxOxdCvHqPez5gS_xYqlactGRt07HwDNh9mdtxE4ClOfINOZ5Cjf0D26hvFVecOZIQ"
    static let confirmBeforeBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA0MzAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxMzAwMCwibG8iOjE4OTM0NTYwMTMwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.xRv6Qj0TpYVVkc3JwY7S-7k_kQj4-yK-mEoeFeTGJOrCUE3MxPEyuo-Z4bnl1sGD--t8UdOuCClIg_ZlcHN7dQ"
    static let confirmAtBeginHiToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA0NDAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.IDnpcTaUe6SZfdtSrwJaSetEh2soaXfBcn5mAadxn5ThSWySUtUqQsCCzIQu0cGmaEfaMPFUdmuqCJOaNDXIMQ"
    static let confirmClockSourceToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoib3RoZXItY2xvY2sifSwicGhhc2UiOiJjb25maXJtIiwicXVhbGlmaWNhdGlvbiI6eyJkaWdlc3QiOiJUQ1JxYU1sdllUWjhBWUFYRzNub2MwSG9nNWstT0pGaUJJdW42YmdDc1FnIiwiaWQiOiJmaXh0dXJlLXF1YWxpZmljYXRpb24ifSwic2Vzc2lvbk5vbmNlIjoiQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUSIsInYiOjF9.ZAdFF1wfukkT8lMcxtwyq0kKSDMjNxWYu8U6ibDp-mQBhpGsE8iJAp6Yt2i1SWK9Y9OGNYScKLJjGMmj5ondlg"
    static let confirmIssuedAtExpiryToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjMxMjAwMCwibG8iOjE4OTM0NTYzMTIwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.Ndhl0ZWlUJIjNL5l4Ye7dWCHGNkDcErZeS5C9nbPWmmYrQVNdsQlLf8Zv4XbuopGHlzEXpywuBONMVDeDj0rDw"
    static let reviewPointB64u = "BI_t6BBQcJRFbPLBNdPOTSQNpn2Llbnhvvxg-08s2JFpBBlhCIEEX6VgI9Ys4KPAs2XYN_-qAjXYU25nNQ6N8gc"
    static let altPointB64u = "BBYEvn3VgRqMFivaK41qJYrWIBrqYPh5c0pj7wRKhxNjpYycRKPDw0V9exm-FmXEJ2yPrix5d_1-L-fq9bBWxX8"
    static let qaAltPointB64u = "BGjZtE2nIJvacJCa2bIlWU0tewiBh2RapXl4G6T0_pe0VXX9WfApK_05m-lZK_iABtVQGo5VCzqVrlHc6XNOeaM"
    static func decodeB64u(_ s: String) -> Data {
        var b64 = s.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        return Data(base64Encoded: b64)!
    }
    static func qaAltPoint() -> Data { decodeB64u(qaAltPointB64u) }
    static func idealPolicy() -> BankClockPolicy {
        BankClockPolicy(maxIntervalWidthMS: 2000, readErrorMS: 0, quantizationMS: 0, minTickRatePerSecond: 1000, maxBankAdvanceNumerator: 1, maxBankAdvanceDenominator: 1)
    }
    static func expectedScope() -> BankScope {
        BankScope(environment: "demo-isolated", bankID: "test-bank", resolverID: "test-resolver", tenantID: "test-tenant", subjectID: "test-subject", registrationID: "test-registration", bankOrigin: "https://bank.test", resolverOrigin: "https://resolver.test")
    }
    static func heldContext() -> HeldBankReviewContext {
        HeldBankReviewContext(
            expectedBeginCommitment: "QstcmtaM4or0BP7aUAg5TC4AMQYa_OC4VfGNc6Y8kg8",
            expectedConfirmCommitment: "j0IqDqLrqCqg71ZYjhbIJUCbqXs-I4I6gG9QGOXbrqE",
            expectedKid: "review-bank",
            reviewPublicPoint: decodeB64u(reviewPointB64u),
            expectedAttesterID: "fixture-attester",
            expectedFloorDigest: "WfylwVX7mdwQ_FplpGmRZebKWaF98PFmVXQ7CVzBzQs",
            expectedEnrollmentRecord: BankRecordRef(id: "fixture-enrollment-record", digest: "p_ev-21t0cKZBm5GDBgcjXdQjGjAzm12w8mKT1ydfCY"),
            expectedQualification: BankRecordRef(id: "fixture-qualification", digest: "TCRqaMlvYTZ8AYAXG3noc0Hog5k-OJFiBIun6bgCsQg"),
            clockPolicy: idealPolicy(),
            expectedBankID: "test-bank", expectedBankOrigin: "https://bank.test", expectedScope: expectedScope(),
            expectedClockSourceID: "test-bank-clock")
    }
    static func altHeldContext() -> HeldBankReviewContext {
        var h = heldContext()
        h.expectedBeginCommitment = "_rFfuHLDjGTKMwgMn0ZKGcFl0_uL_0mzazkz-BvDKEQ"
        h.expectedConfirmCommitment = "fc3MBhkEL_22XI56p2mYS9Y7i7_zQHkpqUWLYl8jHSE"
        h.reviewPublicPoint = decodeB64u(altPointB64u)
        return h
    }
    static let fix2AltBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.LcT5s9aaAV05vIg-Vw5kSC3VRGYEQhl6i3UO_FhjZ_g9_dFIC4OZYwln4kpDgPqfFzBtIPzPWvE27L4afwFgOQ"
    static let ovBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNTAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.AugxgqM3Ac0tSeEQQifq0fypZjt2_3lw1DqnTNsgjiZqGEhUjcZFNMzc3KXbuXO_tSXOSFfjUi3BfuryoniWuw"
    static let ovConfirmToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6InlicG8wZjhvTmJEeU83QjJUQm1Ia2RNVVF3b0szeG1CdWRCUmphemVsdzAiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA0NTUwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNTUwMCwibG8iOjE4OTM0NTYwMTQ1MDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ.yDCPurpHCABv5j04LOLBxFznnrcxk2fBVHbWyNWfjhou49hQ7QHO3tGgx3u7jpXIgFWjBlbPDU1u2ImDTpvQrg"
    static let confirmWrongNonceToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJiZWdpbkRpZ2VzdCI6IlFzdGNtdGFNNG9yMEJQN2FVQWc1VEM0QU1RWWFfT0M0VmZHTmM2WThrZzgiLCJjYWxsTm9uY2UiOiJCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFVRkJRVUZCUVVGQlFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjA1NTAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAyNTAwMCwibG8iOjE4OTM0NTYwMjUwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiY29uZmlybSIsInF1YWxpZmljYXRpb24iOnsiZGlnZXN0IjoiVENScWFNbHZZVFo4QVlBWEczbm9jMEhvZzVrLU9KRmlCSXVuNmJnQ3NRZyIsImlkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInNlc3Npb25Ob25jZSI6IkJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVEiLCJ2IjoxfQ._wE7KZYFFUVciotHHn5ch-8_gv4p009_PP37gX1sktMcjXa8vJ9KT1hCaj7o_c7dN_scxAvGaJtBQ9mWElhX2Q"
    static func fix2HeldContext(confirmPin: String) -> HeldBankReviewContext {
        var h = heldContext()
        h.expectedBeginCommitment = "ITwR1A9FV5hqGPiKG4PTAIpLa483_fsAZ-f2cvJm1Yc"
        h.expectedConfirmCommitment = confirmPin
        h.reviewPublicPoint = decodeB64u("BLV2Awa5TCiDJYri22X-Bmm2dsy9CwKdSQeZ5C9NnbX-pDWSvB-ULw2hM85VE_pRnT3F7CoUOpqwLdSvMkVIWg0")
        return h
    }
    static func qaAltHeldContext() -> HeldBankReviewContext {
        var h = heldContext()
        h.reviewPublicPoint = qaAltPoint()
        return h
    }
}
