import CryptoKit
import Foundation
import XCTest
@testable import StrictNativeCore

final class PhoneHTTPTests: XCTestCase {
    private let body = Data(#"{"intentDigest":"x","sessionNonce":"y","v":1}"#.utf8)

    private func response() -> Data {
        let json = Data(("{\"review\":\"" + ReviewFixture.beginToken + "\",\"v\":1}").utf8)
        let headers = ["HTTP/1.1 200 OK", "Content-Length: \(json.count)", "Content-Type: application/json",
                       "Cache-Control: no-store"]
        return Data((headers.joined(separator: "\r\n") + "\r\n\r\n").utf8) + json
    }

    func testExactReviewPostAndFragmentedIntake() throws {
        let call = try BankHTTPCall(.begin, id: "a", origin: "https://bank.test", body: body)
        let request = String(decoding: call.bytes, as: UTF8.self)
        XCTAssertTrue(request.hasPrefix("POST /ohpp-strict/payment/v1/attempts/a/review/begin HTTP/1.1\r\nHost: bank.test\r\n"))
        XCTAssertTrue(call.bytes.suffix(body.count) == body)
        let wire = response()
        for size in [1, 8, 255, wire.count - 1] {
            XCTAssertNil(try call.read(Data(wire.prefix(size))))
        }
        let reply = try XCTUnwrap(call.read(wire))
        XCTAssertEqual(try reply.token("review"), Appendix.token("ReviewBegin"))
        let fetch = try BankHTTPCall(.start, id: "e", origin: "https://bank.test")
        XCTAssertTrue(String(decoding: fetch.bytes, as: UTF8.self).hasPrefix("GET /ohpp-strict/payment/v1/enrollments/e/start HTTP/1.1"))
        XCTAssertThrowsError(try BankHTTPCall(.start, id: "../e", origin: "https://bank.test"))
    }

    func testNoAmbiguousFramingRedirectOrSubstitutedOriginal() throws {
        let call = try BankHTTPCall(.begin, id: "a", origin: "https://bank.test", body: body)
        let raw = String(decoding: response(), as: UTF8.self)
        for (old, replacement) in [
            ("200 OK", "302 Found"), ("Content-Length:", "Content-Length: 2\r\ncontent-length:"),
            ("Content-Length:", "Transfer-Encoding: chunked\r\nContent-Length:"),
            ("application/json", "text/html"), ("Content-Type:", "Location: https://bank.test\r\nContent-Type:"),
            ("no-store", "public")
        ] {
            XCTAssertThrowsError(try call.read(Data(raw.replacingOccurrences(of: old, with: replacement).utf8)), old)
        }
        XCTAssertThrowsError(try call.read(response() + Data([0])))
        XCTAssertThrowsError(try call.read(Data(repeating: 65, count: 8193)))
        XCTAssertThrowsError(try call.read(response())?.token("start"))
        XCTAssertThrowsError(try BankHTTPCall(.begin, id: "a", origin: "https://bank.test:443", body: body))
    }

    func testPreReceiptExportUsesExactJWSAndAssertionSlotWithoutReceipt() throws {
        let assertion = ReviewFixture.decodeB64u(Appendix.value("native", "assertions", "payment", "proofB64"))
        let evidence = PhoneEvidence(intent: Appendix.token("Intent"), begin: Appendix.token("ReviewBegin"),
            confirm: Appendix.token("ReviewConfirm"), decision: Appendix.token("Decision"), assertion: assertion)
        let bytes = try evidence.preReceipt()
        let body = try XCTUnwrap(BoundedJSON.parse(bytes))
        XCTAssertEqual(BoundedJSON.reencode(body), bytes)
        XCTAssertEqual(body.stringField("decision"), Appendix.value("tokens", "Decision", "original"))
        XCTAssertNil(body.stringField("receipt"))
        let manifest = try XCTUnwrap(body.objectField("manifest"))
        XCTAssertEqual(BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.manifest",
            original: BoundedJSON.reencode(manifest)), Appendix.value("expectedCommitments", "manifest"))
        let invalid = PhoneEvidence(intent: evidence.intent, begin: evidence.begin, confirm: evidence.confirm,
            decision: evidence.decision, assertion: Data(repeating: 0, count: 8193))
        XCTAssertThrowsError(try invalid.preReceipt())
    }
}

extension PhoneHTTPTests {
    func testNoAuthorityWithMissingKeyOrClockTrust() {
        let point = ReviewFixture.decodeB64u(Appendix.value("keyPoints", "ledger-bank"))
        XCTAssertNil(PhoneAuthority(kid: "bank", point: Data(), clock: "clock", validity: 1..<2))
        XCTAssertNil(PhoneAuthority(kid: "", point: point, clock: "clock", validity: 1..<2))
        XCTAssertNil(PhoneAuthority(kid: "bank", point: point, clock: "", validity: 1..<2))
        XCTAssertNil(PhoneAuthority(kid: "bank", point: point, clock: "clock", validity: 1..<1))
    }

    func testCheckedResolverAndBankArmsAreNotInterchangeable() throws {
        guard case .admitted(let intent) = BankIntentAdmission.verify(original: Appendix.token("Intent"), held: IntentFixture.expectedContext()) else {
            return XCTFail()
        }
        let assertion = ReviewFixture.decodeB64u(Appendix.value("native", "assertions", "payment", "proofB64"))
        let evidence = PhoneEvidence(intent: intent.original, begin: Appendix.token("ReviewBegin"),
            confirm: Appendix.token("ReviewConfirm"), decision: Appendix.token("Decision"), assertion: assertion)
        let request = try evidence.encode(export: false)
        var fields = try XCTUnwrap(BoundedJSON.parse(request)?.fields)
        XCTAssertEqual(fields.map(\.0), ["decision", "manifest", "proofs", "review", "v"])
        fields.append(("intent", .string(IntentFixture.token)))
        fields.append(("receipt", .string(Appendix.value("tokens", "Receipt", "original"))))
        let state = BoundedJSON.Value.object([("evidence", .object(fields.sorted { $0.0 < $1.0 })),
            ("requestId", .string(intent.attempt.requestID)), ("status", .string("complete")), ("v", .integer(1))])
        let resolver = try XCTUnwrap(PhoneAuthority(kid: "receipt-resolver", point: ReviewFixture.decodeB64u(Appendix.value("keyPoints", "receipt-resolver")),
            clock: "test-resolver-clock", validity: 1893456000000..<1893456400000))
        let bank = try XCTUnwrap(PhoneAuthority(kid: "ledger-bank", point: ReviewFixture.decodeB64u(Appendix.value("keyPoints", "ledger-bank")),
            clock: "test-bank-clock", validity: 1893456000000..<1893456400000))
        XCTAssertEqual(try resolver.receipt(state, intent: intent, submission: request, policy: "fixture-appraisal"), Appendix.token("Receipt"))
        XCTAssertThrowsError(try bank.receipt(state, intent: intent, submission: request, policy: "fixture-appraisal"))
        XCTAssertThrowsError(try resolver.receipt(state, intent: intent, submission: request, policy: "other"))
        let outcome = BoundedJSON.Value.object([("operationId", .string(intent.attempt.operationID)),
            ("outcome", .string(Appendix.value("tokens", "PostedDesignOutcome", "original"))),
            ("status", .string("terminal")), ("v", .integer(1))])
        let links = PhonePostingLinks(decision: Appendix.value("expectedCommitments", "decision"),
            receipt: Appendix.value("expectedCommitments", "receipt"), evidence: Appendix.value("expectedCommitments", "evidenceRecord"))
        let initiation = Appendix.value("expectedCommitments", "initiation")
        XCTAssertEqual(try bank.outcome(outcome, intent: intent, initiation: initiation, links: links), "posted")
        XCTAssertThrowsError(try bank.outcome(outcome, intent: intent, initiation: initiation, links: nil))
        XCTAssertThrowsError(try bank.outcome(outcome, intent: intent, initiation: intent.intentCommitment, links: links))
    }
}
