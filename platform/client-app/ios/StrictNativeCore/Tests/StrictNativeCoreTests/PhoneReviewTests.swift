import Foundation
import XCTest
@testable import StrictNativeCore

// Read public originals only from the repository's offline appendix.
// No app target contains the test authorities, scripted keys or transport.
enum Appendix {
    static let data: [String: Any] = {
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<7 { root.deleteLastPathComponent() }
        let file = root.appendingPathComponent("demo/mock-apps/dotnet/bank/tests/Bank.Tests.OfflineStrict/FrozenAppendix.json")
        return try! JSONSerialization.jsonObject(with: Data(contentsOf: file)) as! [String: Any]
    }()
    static func value(_ path: String...) -> String {
        path.reduce(data as Any) { ($0 as! [String: Any])[$1]! } as! String
    }
    static func token(_ key: String) -> Data { Data(value("tokens", key, "original").utf8) }
    static func signature(_ key: String) -> Data {
        ReviewFixture.decodeB64u(String(value("tokens", key, "original").split(separator: ".").last!))
    }
    static let appID = ReviewFixture.decodeB64u(value("native", "appKeyId")).base64EncodedString()
}

@MainActor
final class PhoneHarness: PhoneTransport, AppAttestClient {
    var notice: PhoneExit?
    var sent = [BankReviewRequestBinding]()
    var evidence: PhoneEvidence?
    var corruptPin = false
    var beforeDispatch: (() -> Void)?
    var interrupt: (() -> Void)?
    var reads = [Data]()
    var exits = [PhoneRecovery]()
    var active = true
    var redirect = false
    var loseResponse = false
    var bankPeer: PhonePeer? {
        PhonePeer(authority: "bank.test", verifiedDNS: "bank.test",
                  anchor: roots.bankAnchor, tlsVersion: 0x0304, earlyData: false, redirected: redirect)
    }
    var resolverPeer: PhonePeer? {
        PhonePeer(authority: "resolver.test", verifiedDNS: "resolver.test",
                  anchor: roots.resolverAnchor, tlsVersion: 0x0304, earlyData: false, redirected: false)
    }
    let clock = TestMonotonicClock(nowMS: 0)
    var signer = RecordingSigner(result: Appendix.signature("Decision"))
    var cancelled = false
    var pins = ReviewFixture.heldContext()
    var roots: PhoneOrigins {
        PhoneOrigins(bank: "https://bank.test", resolver: "https://resolver.test",
                     bankAnchor: Data(repeating: 1, count: 32), resolverAnchor: Data(repeating: 2, count: 32))!
    }
    func review(_ request: BankReviewRequestBinding, authorized: @escaping @MainActor () -> Bool) async throws -> PhoneGrant {
        beforeDispatch?()
        guard authorized() else { throw PhoneWireError.interrupted }
        sent.append(request)
        let begin = request.phase == "begin"
        let pin = begin ? pins.expectedBeginCommitment : pins.expectedConfirmCommitment
        return PhoneGrant(binding: request, original: Appendix.token(begin ? "ReviewBegin" : "ReviewConfirm"),
                          authenticatedPin: corruptPin ? pins.expectedBeginCommitment : pin)
    }
    func submit(_ value: PhoneEvidence, authorized: @escaping @MainActor () -> Bool) async throws {
        guard authorized() else { throw PhoneEnrollment.Failure.unavailable }
        evidence = value
        if loseResponse { throw PhoneEnrollment.Failure.unavailable }
    }
    func exit(_ value: PhoneExit) { notice = value; exits.append(value.recovery) }
    func generateKey() async throws -> String { interrupt?(); return Appendix.appID }
    func attest(keyID: String, hash: Data) async throws -> Data {
        reads.append(hash)
        return ReviewFixture.decodeB64u(Appendix.value("native", "attestationB64"))
    }
    func assertion(keyID: String, hash: Data) async throws -> Data {
        XCTAssertEqual(keyID, Appendix.appID)
        reads.append(hash)
        interrupt?()
        return ReviewFixture.decodeB64u(Appendix.value("native", "assertions", reads.count == 1 ? "payment" : "enrollment", "proofB64"))
    }
    func flow() throws -> PhoneReview {
        var held = pins
        held.expectedBeginCommitment = ""
        held.expectedConfirmCommitment = ""
        let context = IntentFixture.expectedContext()
        let scope = context.expectedScope
        let payment = HeldPaymentFacts(sessionID: "one", generation: 1, target: scope.bankOrigin,
            scope: PhoneEnrollment.keyScope(scope), credentialID: "test-credential", epoch: 1,
            keyRef: Appendix.value("native", "paymentKeyRef"), expectedPaymentPoint: OwnerFixture.paymentPoint(),
            qualification: .qualified)
        return try XCTUnwrap(PhoneReview(original: Appendix.token("Intent"), intent: context, review: held,
            payment: payment, appKeyID: Appendix.appID, origins: roots, transport: self, attest: self, signer: signer,
            clock: clock, current: { self.active }, promptCancelled: { self.cancelled }, nonce: { self.sent.isEmpty
                ? "BAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQ"
                : "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU" }))
    }
}

final class PhoneReviewTests: XCTestCase {
    @MainActor func testNativeReviewToGenuineMethodProducerBoundary() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        if let folder = ProcessInfo.processInfo.environment["OHPP_MOBILE_REHEARSAL"] {
            let directory = URL(fileURLWithPath: folder)
            try await rehearse(flow, directory: directory)
            let evidence = try XCTUnwrap(host.evidence)
            try evidence.preReceipt().write(to: directory.appendingPathComponent("pre-receipt.json"), options: .atomic)
            try evidence.encode(export: false).write(to: directory.appendingPathComponent("decision.json"), options: .atomic)
        } else {
            let snapshot = await flow.open()
            XCTAssertEqual(snapshot?.fields.count, 11)
            XCTAssertEqual(host.sent.map(\.phase), ["begin"])
            XCTAssertTrue(host.signer.calls.isEmpty)
            let status = await flow.confirm()
            XCTAssertEqual(status, .checking)
        }
        XCTAssertEqual(host.sent.map(\.phase), ["begin", "confirm"])
        XCTAssertEqual(host.evidence?.decision, Appendix.token("Decision"))
        XCTAssertEqual(host.evidence?.assertion, ReviewFixture.decodeB64u(Appendix.value("native", "assertions", "payment", "proofB64")))
        XCTAssertEqual(host.evidence?.confirm, Appendix.token("ReviewConfirm"))
        XCTAssertEqual(host.reads.map(\.hex), [Appendix.value("native", "assertions", "payment", "clientDataSha256")])
        flow.interrupt()
        XCTAssertEqual(host.exits, [.reconcile])
    }

    @MainActor func testDeclineRetiresWithoutConfirmAndCannotReopen() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        _ = await flow.open()
        XCTAssertEqual(flow.decline(), .declined)
        _ = await flow.confirm()
        _ = await flow.open()
        XCTAssertEqual(host.exits, [.retire])
        XCTAssertEqual(host.sent.count, 1)
        XCTAssertEqual(host.notice?.cause, "declined")
        XCTAssertEqual(host.notice?.nonce, host.sent.first?.sessionNonce)
        XCTAssertTrue(host.signer.calls.isEmpty)
    }

    @MainActor func testUnboundConfirmPinNeverPrompts() async throws {
        let host = PhoneHarness()
        host.corruptPin = true
        let flow = try host.flow()
        _ = await flow.open()
        let status = await flow.confirm()
        XCTAssertEqual(status, .refused)
        XCTAssertTrue(host.signer.calls.isEmpty)
    }

    @MainActor func testRetirementAndExpiryDuringAssertionBlockDelivery() async throws {
        for expire in [true, false] {
            let host = PhoneHarness()
            let flow = try host.flow()
            _ = await flow.open()
            host.interrupt = { if expire { host.clock.nowMS = 30000 } else { flow.interrupt() } }
            let status = await flow.confirm()
            XCTAssertEqual(status, expire ? .expired : .interrupted)
            XCTAssertNil(host.evidence)
            XCTAssertEqual(host.exits, [.retire])
        }
    }

    @MainActor func testDispatchRetainsReasonAcrossOpenWatchGap() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        let channel = PhoneDispatcher(flow: flow, invalidate: {})
        let snapshot = await channel.call("open", handle: flow.handle)
        XCTAssertEqual(snapshot["status"] as? String, "review")
        flow.revoke()
        channel.close()
        let result = await channel.call("watch", handle: flow.handle)
        XCTAssertEqual(result["status"] as? String, "revoked")
        let wrong = await channel.call("watch", handle: "different")
        XCTAssertEqual(wrong["status"] as? String, "unavailable")
    }

    @MainActor func testExpiryDuringTLSPreparationDoesNotDispatchConfirm() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        _ = await flow.open()
        host.beforeDispatch = { host.clock.nowMS = 301000 }
        let status = await flow.confirm()
        XCTAssertEqual(status, .expired)
        XCTAssertEqual(host.sent.map(\.phase), ["begin"])
        XCTAssertEqual(host.notice?.cause, "expired")
    }

    @MainActor func testDeadlineBeforeBeginReplyClosesEvenWithoutWatch() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        let dispatcher = PhoneDispatcher(flow: flow, invalidate: {})
        host.beforeDispatch = { dispatcher.openTimedOut() }
        let result = await dispatcher.call("open", handle: flow.handle)
        XCTAssertEqual(result["status"] as? String, "interrupted")
        XCTAssertTrue(host.sent.isEmpty)
    }

    @MainActor func testNoTransportWithUnprovisionedIdentity() {
        XCTAssertNil(PhoneTLS(origin: "https://bank.test", anchor: Data(), identity: nil,
                              clientPin: Data(), scope: IntentFixture.expectedContext().expectedScope,
                              resource: "fixture-request", purpose: .review))
    }

    @MainActor func testChangedConnectionCannotSendConfirm() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        _ = await flow.open()
        host.redirect = true
        let status = await flow.confirm()
        XCTAssertEqual(status, .interrupted)
        XCTAssertEqual(host.sent.count, 1)
    }

    @MainActor func testLostDeliveryRequiresReconciliationWithoutResend() async throws {
        let host = PhoneHarness()
        host.loseResponse = true
        let flow = try host.flow()
        _ = await flow.open()
        let status = await flow.confirm()
        XCTAssertEqual(status, .unknown)
        _ = await flow.confirm()
        XCTAssertEqual(host.exits, [.reconcile])
        XCTAssertEqual(host.signer.calls.count, 1)
    }

    @MainActor func testPromptDismissalIsDistinctFromInvalidSignature() async throws {
        for cancelled in [false, true] {
            let host = PhoneHarness()
            host.cancelled = cancelled
            host.signer = RecordingSigner(result: cancelled ? nil : Data(repeating: 1, count: 64))
            let flow = try host.flow()
            _ = await flow.open()
            let status = await flow.confirm()
            XCTAssertEqual(status, cancelled ? .cancelled : .refused)
            XCTAssertTrue(host.reads.isEmpty)
        }
    }

    @MainActor func testQualificationLossBeforeChoiceCannotInvokeSigner() async throws {
        let host = PhoneHarness()
        let flow = try host.flow()
        _ = await flow.open()
        host.active = false
        let status = await flow.confirm()
        XCTAssertEqual(status, .interrupted)
        XCTAssertTrue(host.signer.calls.isEmpty)
    }

    func testOnlySeparateExactOriginsWithIndependentTrust() {
        let hash = Data(repeating: 1, count: 32)
        for bank in ["http://bank.test", "https://bank.test:443", "https://bank.test/", "https://resolver.test", "https://127.0.0.1"] {
            XCTAssertNil(PhoneOrigins(bank: bank, resolver: "https://resolver.test", bankAnchor: hash, resolverAnchor: hash))
        }
        XCTAssertNil(PhoneOrigins(bank: "https://bank.test", resolver: "https://resolver.test", bankAnchor: Data(), resolverAnchor: hash))
    }

    @MainActor func testEnrollmentStartThroughPossessionAndRawHashes() async throws {
        let host = PhoneHarness()
        let context = IntentFixture.expectedContext()
        let authority = EnrollmentAuthority(scope: context.expectedScope, selection: context.expectedSelection,
            qualification: host.pins.expectedQualification, floor: context.expectedFloorDigest,
            kid: "enroll-bank", point: ReviewFixture.decodeB64u(Appendix.value("keyPoints", "enroll-bank")),
            startPin: Appendix.value("expectedCommitments", "start"), enrollmentID: "fixture-enroll",
            credentialID: "test-credential", epoch: 1, interval: { 1893456000...1893456001 })
        let signer = RecordingSigner(result: Appendix.signature("EnrollmentProof"))
        let enrollment = try XCTUnwrap(PhoneEnrollment(start: Appendix.token("EnrollmentStart"), authority: authority, current: { host.active }))
        let interrupted = try XCTUnwrap(PhoneEnrollment(start: Appendix.token("EnrollmentStart"), authority: authority,
                                                        current: { host.active }))
        host.interrupt = { host.active = false }
        do {
            _ = try await interrupted.finish(attest: host, signer: signer, createPoint: { _, _ in XCTFail(); return Data() })
            XCTFail("Retired enrollment continued")
        } catch {}
        XCTAssertTrue(host.reads.isEmpty)
        host.active = true
        host.interrupt = nil
        let bytes = try await enrollment.finish(attest: host, signer: signer, createPoint: { _, _ in OwnerFixture.paymentPoint() })
        if let folder = ProcessInfo.processInfo.environment["OHPP_MOBILE_REHEARSAL"] {
            try bytes.write(to: URL(fileURLWithPath: folder).appendingPathComponent("finish.json"), options: .atomic)
        }
        let finish = try XCTUnwrap(JSONSerialization.jsonObject(with: bytes) as? [String: Any])
        let grant = try enrollment.verifyGrant(Appendix.token("EnrollmentGrant"), expected: host.pins.expectedEnrollmentRecord)
        XCTAssertEqual(grant.appKeyID, Appendix.appID)
        XCTAssertEqual(BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.enroll-finish", original: grant.finish),
                       Appendix.value("expectedCommitments", "enrollmentFinish"))
        XCTAssertThrowsError(try enrollment.verifyGrant(Appendix.token("EnrollmentStart"), expected: host.pins.expectedEnrollmentRecord))
        XCTAssertThrowsError(try enrollment.verifyGrant(Appendix.token("EnrollmentGrant"), expected: host.pins.expectedQualification))
        XCTAssertEqual(finish["proof"] as? String, Appendix.value("tokens", "EnrollmentProof", "original"))
        XCTAssertEqual(host.reads.map(\.hex), [Appendix.value("native", "attestationClientData", "clientDataSha256"),
                                            Appendix.value("native", "assertions", "enrollment", "clientDataSha256")])
        XCTAssertNil(PhoneEnrollment(start: Appendix.token("Intent"), authority: authority, current: { host.active }))
        do {
            _ = try await enrollment.finish(attest: host, signer: signer, createPoint: { _, _ in XCTFail(); return Data() })
            XCTFail("Start was consumed")
        } catch {}
    }
}

private extension Data {
    var hex: String { map { String(format: "%02x", $0) }.joined() }
}
