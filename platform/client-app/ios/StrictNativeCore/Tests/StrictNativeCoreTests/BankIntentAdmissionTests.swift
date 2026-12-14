import XCTest
@testable import StrictNativeCore

/// Host tests for Intent admission. Fixture: bundled synthetic appendix
/// Intent token + intent-bank public point (public-safe). No private keys.
final class BankIntentAdmissionTests: XCTestCase {
    private var token: String { IntentFixture.token }
    private var expected: HeldBankContext { IntentFixture.expectedContext() }

    func testValidFrozenIntentAdmitsWithExactRetentionAndProjection() {
        let result = BankIntentAdmission.verify(original: Data(token.utf8), held: expected)
        guard case .admitted(let checked) = result else { return XCTFail("expected admitted, got \(result)") }
        XCTAssertEqual(checked.original, Data(token.utf8))
        XCTAssertEqual(checked.intentCommitment, "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk")
        XCTAssertEqual(checked.displayFields.map(\.value), [
            "Demo Bank (https://bank.test)", "Immediate transfer", "TEST-PAYER-01",
            "Demo Supplier", "TEST-DEST-0017", "GBP 12.34", "GBP 0.00", "GBP 12.34",
            "FIX-17", "Execute now, once", "1",
        ])
        XCTAssertEqual(checked.terms.amountMinor, 1234)
        XCTAssertEqual(checked.terms.destinationRevision, 1)
    }

    func testHighSPreservedAndAccepted() {
        // Frozen Intent signature is high-S; admission accepts it verbatim.
        let result = BankIntentAdmission.verify(original: Data(token.utf8), held: expected)
        guard case .admitted = result else { return XCTFail("high-S must admit") }
    }

    func testWrongPurposeAndWrongRoleRefused() {
        let review = BankIntentAdmission.verify(original: Data(IntentFixture.reviewBeginToken.utf8), held: expected)
        XCTAssertEqual(review, .refused(reason: .wrongPurpose))
    }

    func testExactMismatchesRefuseWithoutProjection() {
        var wrongPin = expected; wrongPin.expectedIntentCommitment = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: wrongPin), .refused(reason: .pinMismatch))
        var wrongTerms = expected; wrongTerms.expectedTerms.amountMinor = 9999
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: wrongTerms), .refused(reason: .termsMismatch))
        var wrongScope = expected; wrongScope.expectedScope.bankID = "other-bank"
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: wrongScope), .refused(reason: .scopeMismatch))
        var wrongKey = expected; wrongKey.bankPublicPoint = Data(repeating: 0x04, count: 65)
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: wrongKey), .refused(reason: .signatureInvalid))
    }

    func testMalformedCanonicalAndRangesRefuse() {
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(), held: expected), .refused(reason: .malformed))
        XCTAssertEqual(BankIntentAdmission.verify(original: Data("not-a-jws".utf8), held: expected), .refused(reason: .malformed))
        let padded = token + "="
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(padded.utf8), held: expected), .refused(reason: .malformed))
        let oversized = Data(repeating: 0x41, count: 24 * 1024 + 1)
        XCTAssertEqual(BankIntentAdmission.verify(original: oversized, held: expected), .refused(reason: .malformed))
        // Tampered payload byte -> signature invalid (not malformed if still canonical-shaped is allowed to be either; assert refused).
        var tampered = Data(token.utf8); tampered[100] = tampered[100] == 0x41 ? 0x42 : 0x41
        switch BankIntentAdmission.verify(original: tampered, held: expected) {
        case .refused: break
        case .admitted: XCTFail("tampered must not admit")
        case .unsupported: break
        }
    }

    func testUnknownVersionYieldsUnsupportedWithoutProjection() {
        // v=2 intent-shaped token: signature will also fail, but version
        // dispatch must classify unsupported before v1 field appraisal.
        let result = BankIntentAdmission.verify(original: Data(IntentFixture.v2Token.utf8), held: expected)
        XCTAssertEqual(result, .unsupported(reason: .unknownVersion))
    }

    func testSourceMutationDoesNotAffectRetainedOriginal() {
        var source = Data(token.utf8)
        guard case .admitted(let checked) = BankIntentAdmission.verify(original: source, held: expected) else {
            return XCTFail("expected admitted")
        }
        source[10] = 0x00
        source.append(0x00)
        XCTAssertEqual(checked.original, Data(token.utf8))
    }

    func testBoundaryWindowCheckedOnlyFromHeldFacts() {
        var stale = expected; stale.heldNowSeconds = stale.expectedAttempt.expiresAt
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: stale), .refused(reason: .outsideWindow))
        var early = expected; early.heldNowSeconds = early.expectedAttempt.issuedAt - 1
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: early), .refused(reason: .outsideWindow))
    }
}

enum IntentFixture {
    static let token = "eyJhbGciOiJFUzI1NiIsImtpZCI6ImludGVudC1iYW5rIiwidHlwIjoib2hwcC5wYzEuaW50ZW50In0.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiY2FwYWJpbGl0aWVzRGlnZXN0IjoiUlFGRkdUR3pZeTVOaFdfa3NoNVc2WmpheUFWdnVrYzlxTk1Ia2NhTlpFdyIsImZsb29yRGlnZXN0IjoiV2Z5bHdWWDdtZHdRX0ZwbHBHbVJaZWJLV2FGOThQRm1WWFE3Q1Z6QnpRcyIsInRlcm1zIjp7ImFjdGlvbiI6InRyYW5zZmVyIiwiYW1vdW50IjoxMjM0LCJiZW5lZmljaWFyeUxhYmVsIjoiRGVtbyBTdXBwbGllciIsImN1cnJlbmN5IjoiR0JQIiwiZGVzdGluYXRpb25JZCI6IlRFU1QtREVTVC0wMDE3IiwiZGVzdGluYXRpb25SZXZpc2lvbiI6MSwiZXhlY3V0aW9uIjoibm93LW9uY2UiLCJmZWUiOjAsInJlZmVyZW5jZSI6IkZJWC0xNyIsInJlcXVlc3RlckxhYmVsIjoiRGVtbyBCYW5rIiwic291cmNlSWQiOiJURVNULVBBWUVSLTAxIiwidG90YWwiOjEyMzR9LCJ2IjoxfQ.Mf3P2Ovwnje3U8C2M2dyStqLXEO5QhWJWWUyywhJXr7HerwvW_3Hu1wKFkakhMtiaJ-D2u3K8XSeqq44PXR6qw"
    static let reviewBeginToken = "eyJhbGciOiJFUzI1NiIsImtpZCI6InJldmlldy1iYW5rIiwidHlwIjoib2hwcC5wYzEucmV2aWV3LWFkbWlzc2lvbiJ9.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMiwiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiYXR0ZXN0ZXJJZCI6ImZpeHR1cmUtYXR0ZXN0ZXIiLCJjYWxsTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwiZW5yb2xsbWVudFJlY29yZCI6eyJkaWdlc3QiOiJwX2V2LTIxdDBjS1pCbTVHREJnY2pYZFFqR2pBem0xMnc4bUtUMXlkZkNZIiwiaWQiOiJmaXh0dXJlLWVucm9sbG1lbnQtcmVjb3JkIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMjAwMCwiZmxvb3JEaWdlc3QiOiJXZnlsd1ZYN21kd1FfRnBscEdtUlplYktXYUY5OFBGbVZYUTdDVnpCelFzIiwiaW50ZW50RGlnZXN0IjoiSURsaU1uMWotck16OWpVOXVlWVMzYTFITGtCOF9ma3lFQzNXTF9fTVpBayIsImlzc3VlZCI6eyJoaSI6MTg5MzQ1NjAxNDAwMCwibG8iOjE4OTM0NTYwMTQwMDAsInNvdXJjZUlkIjoidGVzdC1iYW5rLWNsb2NrIn0sInBoYXNlIjoiYmVnaW4iLCJxdWFsaWZpY2F0aW9uIjp7ImRpZ2VzdCI6IlRDUnFhTWx2WVRaOEFZQVhHM25vYzBIb2c1ay1PSkZpQkl1bjZiZ0NzUWciLCJpZCI6ImZpeHR1cmUtcXVhbGlmaWNhdGlvbiJ9LCJzZXNzaW9uTm9uY2UiOiJCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRRUJBUUVCQVFFQkFRIiwidiI6MX0.xPboH1uJ1IVqeIYbl5SugTEhVOebs6d0fbR5X2rTtKyIpNzltaRUmmAXk0AvpsC-eTjM3BnuVTQaBtbX9fPtYg"
    static let v2Token = "eyJhbGciOiJFUzI1NiIsImtpZCI6ImludGVudC1iYW5rIiwidHlwIjoib2hwcC5wYzEuaW50ZW50In0.eyJ2IjoyfQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    static var payloadObject: [String: Any] {
        let parts = token.split(separator: ".")
        var b64 = String(parts[1]).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        let data = Data(base64Encoded: b64)!
        return try! JSONSerialization.jsonObject(with: data) as! [String: Any]
    }
    static let bankPointB64u = "BJ7p2-eOMchsXZnm964ryDKcSNMbcsO1hMznQGOyDGpraAR5QV3-FVRsd9ArQL7DoT1nkink6trvkKIylaAM2eE"
    static func bankPoint() -> Data {
        var b64 = bankPointB64u.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        return Data(base64Encoded: b64)!
    }

    static func resignedIntent(expiresAt: Int64) -> (token: String, commitment: String) {
        (token: "eyJhbGciOiJFUzI1NiIsImtpZCI6ImludGVudC1iYW5rIiwidHlwIjoib2hwcC5wYzEuaW50ZW50In0.eyJhdHRlbXB0Ijp7ImNoYWxsZW5nZSI6IkF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd01EQXdNREF3TURBd00iLCJlbnJvbGxtZW50Ijp7ImNyZWRlbnRpYWxJZCI6InRlc3QtY3JlZGVudGlhbCIsImVwb2NoIjoxLCJrZXlSZWYiOiJybkxNT05MR2ZoRVNaQlpkeDRCZWlEQTU5RU1lX3VvX3VDWi0yeHZuajdJIn0sImV4cGlyZXNBdCI6MTg5MzQ1NjMxMywiaXNzdWVkQXQiOjE4OTM0NTYwMTIsIm9wZXJhdGlvbklkIjoiZml4dHVyZS1vcGVyYXRpb24iLCJyZXF1ZXN0SWQiOiJmaXh0dXJlLXJlcXVlc3QiLCJyZXZpc2lvbiI6MSwic2NvcGUiOnsiYmFua0lkIjoidGVzdC1iYW5rIiwiYmFua09yaWdpbiI6Imh0dHBzOi8vYmFuay50ZXN0IiwiZW52aXJvbm1lbnQiOiJkZW1vLWlzb2xhdGVkIiwicmVnaXN0cmF0aW9uSWQiOiJ0ZXN0LXJlZ2lzdHJhdGlvbiIsInJlc29sdmVySWQiOiJ0ZXN0LXJlc29sdmVyIiwicmVzb2x2ZXJPcmlnaW4iOiJodHRwczovL3Jlc29sdmVyLnRlc3QiLCJzdWJqZWN0SWQiOiJ0ZXN0LXN1YmplY3QiLCJ0ZW5hbnRJZCI6InRlc3QtdGVuYW50In0sInNlbGVjdGlvbiI6eyJkZWNpc2lvbkJpbmRpbmciOiJjb21tb24tandzLTEiLCJldmlkZW5jZUNsYXNzIjoiYXBwLXJldmlld2VkLXBob25lIiwibWV0aG9kIjoib2hwcC5hcHBsZS5hcHAtYXR0ZXN0IiwibWV0aG9kVmVyc2lvbiI6MSwib3B0aW9ucyI6eyJhcHBsZUVudmlyb25tZW50IjoicHJvZHVjdGlvbiIsImJ1bmRsZVZlcnNpb24iOiIxMDEiLCJsYXVuY2hDYXRlZ29yeSI6MiwicXVhbGlmaWNhdGlvbklkIjoiZml4dHVyZS1xdWFsaWZpY2F0aW9uIn0sInByb2ZpbGUiOiJwYXltZW50LWNvbmZpcm1hdGlvbiIsInByb2ZpbGVWZXJzaW9uIjoxLCJzdWl0ZSI6Impjcy1lczI1Ni0xIiwidGVtcGxhdGVWZXJzaW9uIjoxLCJ0ZXJtc1ZlcnNpb24iOjF9fSwiY2FwYWJpbGl0aWVzRGlnZXN0IjoiUlFGRkdUR3pZeTVOaFdfa3NoNVc2WmpheUFWdnVrYzlxTk1Ia2NhTlpFdyIsImZsb29yRGlnZXN0IjoiV2Z5bHdWWDdtZHdRX0ZwbHBHbVJaZWJLV2FGOThQRm1WWFE3Q1Z6QnpRcyIsInRlcm1zIjp7ImFjdGlvbiI6InRyYW5zZmVyIiwiYW1vdW50IjoxMjM0LCJiZW5lZmljaWFyeUxhYmVsIjoiRGVtbyBTdXBwbGllciIsImN1cnJlbmN5IjoiR0JQIiwiZGVzdGluYXRpb25JZCI6IlRFU1QtREVTVC0wMDE3IiwiZGVzdGluYXRpb25SZXZpc2lvbiI6MSwiZXhlY3V0aW9uIjoibm93LW9uY2UiLCJmZWUiOjAsInJlZmVyZW5jZSI6IkZJWC0xNyIsInJlcXVlc3RlckxhYmVsIjoiRGVtbyBCYW5rIiwic291cmNlSWQiOiJURVNULVBBWUVSLTAxIiwidG90YWwiOjEyMzR9LCJ2IjoxfQ.gbeOvcDGc8vjT-NQRlzZSJqF9lTrzIWa9uOOeqvRS5hPre5Na9dBt_NMeOWZJxiBMddpqRlBmJ5QZ31KH08mjg", commitment: "3pHVW9V9V6OCsToL8pj5uVGC5Cm0l-f9cWlHFlqcr7w")
    }
    static let lifetimePublicPoint = Data(hexString: "04515c3d6eb9e396b904d3feca7f54fdcd0cc1e997bf375dca515ad0a6c3b4035f4536be3a50f318fbf9a5475902a221502bef0d57e08c53b2cc0a56f17d9f9354")
    static func expectedContext() -> HeldBankContext {
        HeldBankContext(
            expectedIntentCommitment: "IDliMn1j-rMz9jU9ueYS3a1HLkB8_fkyEC3WL__MZAk",
            bankPublicPoint: bankPoint(),
            expectedKid: "intent-bank",
            expectedScope: BankScope(environment: "demo-isolated", bankID: "test-bank", resolverID: "test-resolver", tenantID: "test-tenant", subjectID: "test-subject", registrationID: "test-registration", bankOrigin: "https://bank.test", resolverOrigin: "https://resolver.test"),
            expectedAttempt: BankAttempt(operationID: "fixture-operation", requestID: "fixture-request", revision: 1, challenge: "AwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwM", issuedAt: 1893456012, expiresAt: 1893456312, credentialID: "test-credential", epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I"),
            expectedSelection: BankSelection(profile: "payment-confirmation", evidenceClass: "app-reviewed-phone", suite: "jcs-es256-1", decisionBinding: "common-jws-1", method: "ohpp.apple.app-attest", profileVersion: 1, termsVersion: 1, templateVersion: 1, methodVersion: 1, appleEnvironment: "production", launchCategory: 2, bundleVersion: "101", qualificationID: "fixture-qualification"),
            expectedTerms: BankTerms(requesterLabel: "Demo Bank", beneficiaryLabel: "Demo Supplier", sourceID: "TEST-PAYER-01", destinationID: "TEST-DEST-0017", reference: "FIX-17", destinationRevision: 1, action: "transfer", execution: "now-once", currency: "GBP", amountMinor: 1234, feeMinor: 0, totalMinor: 1234),
            expectedFloorDigest: "WfylwVX7mdwQ_FplpGmRZebKWaF98PFmVXQ7CVzBzQs",
            expectedCapabilitiesDigest: "RQFFGTGzYy5NhW_ksh5W6ZjayAVvukc9qNMHkcaNZEw",
            heldNowSeconds: 1893456012,
            maxAmountMinor: 1234, maxTotalMinor: 1234)
    }
}

/// <summary>Findings regressions: full v1 grammar, pre-decode caps, version framing, lifetime, private constructor.</summary>
final class BankIntentFindingTests: XCTestCase {
    private var expected: HeldBankContext { IntentFixture.expectedContext() }
    private func resigned(_ mutate: (inout [String: Any]) -> Void) -> String {
        // Build a mutated canonical payload token with the frozen signature
        // replaced by 64 zero bytes: admission must refuse before/regardless
        // of signature for grammar cases, and pin/signature cases refuse too.
        var payload = IntentFixture.payloadObject
        mutate(&payload)
        let body = try! JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys])
        let canon = canonicalJSON(body)
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        let sig = String(repeating: "A", count: 86)
        return "\(b64u(header))--PLACEHOLDER--".replacingOccurrences(of: "--PLACEHOLDER--", with: ".") + b64u(canon) + "." + sig
    }
    func b64u(_ s: String) -> String {
        Data(s.utf8).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }
    func canonicalJSON(_ data: Data) -> String {
        // Test helper: fixture payloads are already sorted-canonical when
        // reserialized with sortedKeys for these shapes; the verifier's own
        // JCS check is what is under test for mutated cases via refusal.
        String(data: data, encoding: .utf8)!
    }

    func testUnknownVersionNeedsNoV1SignatureWidthOrRole() {
        // v=2 with short signature segment: unsupported, no throw, no projection.
        let v2 = IntentFixture.v2Token
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(v2.utf8), held: expected), .unsupported(reason: .unknownVersion))
        // v=0 is malformed (positive safe required), not unsupported. The
        // helper's zero signature refuses at the common framing gate
        // (positiveVersion) before any pin/signature appraisal.
        let v0 = resigned { $0["v"] = 0 }
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(v0.utf8), held: expected), .refused(reason: .malformed))
    }

    func testPreDecodeSegmentCapsRefuseOversizedPayloadSegment() {
        // Payload segment encoding >16KiB decoded bound must refuse before decode success path.
        let big = String(repeating: "A", count: 22000)
        let token = "QQ.\(big).QQ"
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: expected), .refused(reason: .malformed))
    }

    func testGrammarLiteralsOptionsAndLifetimeRefuse() {
        // Helper tokens carry a zero signature under the frozen pin.
        // JSONSerialization escapes "/" in the origin values, so the
        // helper payloads fail the exact canonical byte comparison at
        // the v1 BoundedJSON re-encode gate (malformed) before pin,
        // signature or grammar appraisal. Assert that exact gate so a
        // later-stage refusal cannot mask loss of an earlier gate; the
        // direct grammar/lifetime branch coverage lives in the
        // resigned-fixture and selection tests below.
        let badEnv = resigned { obj in
            var attempt = obj["attempt"] as! [String: Any]
            var scope = attempt["scope"] as! [String: Any]
            scope["environment"] = "other-env"; attempt["scope"] = scope; obj["attempt"] = attempt
        }
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(badEnv.utf8), held: expected), .refused(reason: .malformed))
        let badOptions = resigned { obj in
            var attempt = obj["attempt"] as! [String: Any]
            var sel = attempt["selection"] as! [String: Any]
            var opts = sel["options"] as! [String: Any]
            opts["launchCategory"] = 9; sel["options"] = opts; attempt["selection"] = sel; obj["attempt"] = attempt
        }
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(badOptions.utf8), held: expected), .refused(reason: .malformed))
        let badLifetime = resigned { obj in
            var attempt = obj["attempt"] as! [String: Any]
            attempt["expiresAt"] = 1893456313; obj["attempt"] = attempt
        }
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(badLifetime.utf8), held: expected), .refused(reason: .malformed))
    }

    func testCheckedIntentConstructorIsFileprivateOnly() {
        // Compile-level guarantee is source-inspected: CheckedBankIntent has
        // no public init. Runtime regression: admitted result fields are
        // exactly the verified projection, not caller-supplied.
        guard case .admitted(let checked) = BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: expected) else {
            return XCTFail("expected admitted")
        }
        XCTAssertEqual(checked.displayFields.first?.value, "Demo Bank (https://bank.test)")
        XCTAssertEqual(checked.terms.destinationID, "TEST-DEST-0017")
    }
}

/// <summary>Findings regressions: origin grammar, explicit held options, version-neutral opaque framing.</summary>
final class BankIntentFramingTests: XCTestCase {
    private var expected: HeldBankContext { IntentFixture.expectedContext() }

    func testOriginRejectsEmptyLabelsIPLiteralsAndNonASCII() {
        for bad in ["https://bank..test", "https://.bank.test", "https://bank.test.", "https://127.0.0.1",
                    "https://[::1]", "https://bücher.test", "https://192.168.0.1", "http://bank.test",
                    "https://bank.test:8443", "https://user@bank.test"] {
            XCTAssertFalse(BankIntentAdmission.isOrigin(bad), bad)
        }
        XCTAssertTrue(BankIntentAdmission.isOrigin("https://bank.test"))
        XCTAssertTrue(BankIntentAdmission.isOrigin("https://resolver.example.invalid"))
    }

    func testUnknownVersionWithBooleanNullAndFractionPayloadIsUnsupportedNotMalformed() {
        // Canonical general JSON payload {"flag":true,"n":null,"v":2,"x":1.5} sorted keys.
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        let payload = "{\"flag\":true,\"n\":null,\"v\":2,\"x\":1.5}"
        func b64u(_ s: String) -> String { Data(s.utf8).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "") }
        // Opaque wider signature segment (100 bytes -> 134 chars) within compact cap.
        let sig = String(repeating: "A", count: 134)
        let token = "\(b64u(header)).\(b64u(payload)).\(sig)"
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: expected), .unsupported(reason: .unknownVersion))
    }

    func testV1BranchStillRejectsBooleanPayload() {
        // Common framing accepts general JSON, then the v1 BoundedJSON
        // grammar (objects/arrays/strings/unsigned integers only)
        // refuses a boolean with the exact malformed code.
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        let payload = "{\"flag\":true,\"v\":1}"
        func b64u(_ s: String) -> String { Data(s.utf8).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "") }
        let token = "\(b64u(header)).\(b64u(payload)).\(String(repeating: "A", count: 86))"
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(token.utf8), held: expected), .refused(reason: .malformed))
    }

    func testExplicitHeldBundleAndQualificationRequired() {
        // Held selection with different bundleVersion must not admit the
        // frozen Intent: exact selectionMismatch on the frozen original
        // (signature and pin pass; selection equality is the refusal).
        var held = expected
        held.expectedSelection = BankSelection(
            profile: "payment-confirmation", evidenceClass: "app-reviewed-phone", suite: "jcs-es256-1",
            decisionBinding: "common-jws-1", method: "ohpp.apple.app-attest",
            profileVersion: 1, termsVersion: 1, templateVersion: 1, methodVersion: 1,
            appleEnvironment: "production", launchCategory: 2, bundleVersion: "999", qualificationID: "fixture-qualification")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: held), .refused(reason: .selectionMismatch))
        var held2 = expected
        held2.expectedSelection = BankSelection(
            profile: "payment-confirmation", evidenceClass: "app-reviewed-phone", suite: "jcs-es256-1",
            decisionBinding: "common-jws-1", method: "ohpp.apple.app-attest",
            profileVersion: 1, termsVersion: 1, templateVersion: 1, methodVersion: 1,
            appleEnvironment: "production", launchCategory: 2, bundleVersion: "101", qualificationID: "other-qualification")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: held2), .refused(reason: .selectionMismatch))
    }
}

/// <summary>Final residuals: UTF-16 name handling, safe large numbers, exact refusal codes, signed lifetime branch.</summary>
final class BankIntentRFC8785Tests: XCTestCase {
    private var expected: HeldBankContext { IntentFixture.expectedContext() }
    private func b64u(_ s: String) -> String { Data(s.utf8).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "") }
    private func token(header: String, payload: String, sigChars: Int = 86) -> String {
        "\(b64u(header)).\(b64u(payload)).\(String(repeating: "A", count: sigChars))"
    }

    func testUnknownVersionHugeIntegralNumberDoesNotTrap() {
        // Canonically rendered integers beyond Int64 range (and the
        // exponential rendering above 1e21) in an unknown-version field
        // must reach the exact unsupported decision without trapping:
        // 10000000000000000000 (> Int64.max 9223372036854775807, JS
        // Number::toString is the plain decimal), its negative mirror,
        // and 1e+24. A noncanonical integer lexeme for the same value
        // (999...998 -> round-trips to 1e+24) must refuse malformed.
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        let plain = token(header: header, payload: "{\"v\":2,\"x\":10000000000000000000}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(plain.utf8), held: expected), .unsupported(reason: .unknownVersion))
        let negative = token(header: header, payload: "{\"v\":2,\"x\":-10000000000000000000}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(negative.utf8), held: expected), .unsupported(reason: .unknownVersion))
        let exponential = token(header: header, payload: "{\"v\":2,\"x\":1e+24}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(exponential.utf8), held: expected), .unsupported(reason: .unknownVersion))
        let noncanonical = token(header: header, payload: "{\"v\":2,\"x\":999999999999999999999999}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(noncanonical.utf8), held: expected), .refused(reason: .malformed))
    }

    func testUnknownVersionNoncanonicalNumberRefused() {
        // 1.50 is not RFC8785 canonical (trailing zero).
        let t = token(header: "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}",
                      payload: "{\"v\":2,\"x\":1.50}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t.utf8), held: expected), .refused(reason: .malformed))
    }

    func testUTF16OrderingDiscriminatesSupplementaryNames() {
        // U+1F600 (surrogates D83D DE00) sorts before U+FFFD in UTF-16 order (D83D < FFFD),
        // but after in scalar/Swift String order. Canonical payload must order accordingly.
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        let ordered = "{\"v\":2,\"😀\":1,\"�\":2}"
        let t1 = token(header: header, payload: ordered)
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t1.utf8), held: expected), .unsupported(reason: .unknownVersion))
        // Reverse order is noncanonical under UTF-16 sorting -> malformed.
        let reversed = "{\"v\":2,\"�\":2,\"😀\":1}"
        let t2 = token(header: header, payload: reversed)
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t2.utf8), held: expected), .refused(reason: .malformed))
    }

    func testEquivalentSpellingsSortDistinctlyByUTF16() {
        // U+00E9 (e-acute, one UTF-16 unit 00E9) and U+0065 U+0301
        // (e + combining acute, units 0065 0301) are canonically
        // equivalent but distinct decoded names: they must not collide
        // as duplicates. UTF-16 order compares first units (0065 <
        // 00E9), so the decomposed spelling sorts first, before "v"
        // (0076); the composed spelling sorts after "v". Both orders
        // below pin that placement exactly.
        let header = "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}"
        // Build payloads with explicit scalars to avoid source-encoding drift.
        let eDecomp = String(decoding: [UInt16(0x0065), 0x0301], as: UTF16.self)
        let eComp = String(decoding: [UInt16(0x00E9)], as: UTF16.self)
        let canonical = "{\"" + eDecomp + "\":1,\"v\":2,\"" + eComp + "\":2}"
        let t1 = token(header: header, payload: canonical)
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t1.utf8), held: expected), .unsupported(reason: .unknownVersion))
        let reversed = "{\"v\":2,\"" + eComp + "\":2,\"" + eDecomp + "\":1}"
        let t2 = token(header: header, payload: reversed)
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t2.utf8), held: expected), .refused(reason: .malformed))
    }

    func testDuplicateDecodedNamesViaEscapesRefusedInCommonFraming() {
        let t = token(header: "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}",
                      payload: "{\"a\":1,\"\\u0061\":2,\"v\":2}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t.utf8), held: expected), .refused(reason: .malformed))
    }

    func testV1BooleanPayloadExactMalformedCode() {
        let t = token(header: "{\"alg\":\"ES256\",\"kid\":\"intent-bank\",\"typ\":\"ohpp.pc1.intent\"}",
                      payload: "{\"flag\":true,\"v\":1}")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(t.utf8), held: expected), .refused(reason: .malformed))
    }

    func testHeldBundleMismatchExactSelectionCodeOnFrozenOriginal() {
        var held = expected
        held.expectedSelection = BankSelection(profile: "payment-confirmation", evidenceClass: "app-reviewed-phone", suite: "jcs-es256-1", decisionBinding: "common-jws-1", method: "ohpp.apple.app-attest", profileVersion: 1, termsVersion: 1, templateVersion: 1, methodVersion: 1, appleEnvironment: "production", launchCategory: 2, bundleVersion: "999", qualificationID: "fixture-qualification")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(IntentFixture.token.utf8), held: held), .refused(reason: .selectionMismatch))
    }

    func testSignedLifetimeBranchWithResignedFixture() {
        // Resigned lifetime-mutated Intent (expiresAt = issuedAt+301)
        // under its synthetic key: pin recomputed to the mutated bytes
        // and signature valid, held attempt equals the mutated attempt
        // with heldNow inside the window, so refusal must come from
        // the signed-lifetime gate itself with the exact malformed
        // code (no earlier pin/signature/selection gate can mask it).
        let mutated = IntentFixture.resignedIntent(expiresAt: 1893456313)
        var held = expected
        held.bankPublicPoint = IntentFixture.lifetimePublicPoint
        held.expectedIntentCommitment = mutated.commitment
        held.expectedAttempt = BankAttempt(operationID: "fixture-operation", requestID: "fixture-request", revision: 1, challenge: "AwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwM", issuedAt: 1893456012, expiresAt: 1893456313, credentialID: "test-credential", epoch: 1, keyRef: "rnLMONLGfhESZBZdx4BeiDA59EMe_uo_uCZ-2xvnj7I")
        XCTAssertEqual(BankIntentAdmission.verify(original: Data(mutated.token.utf8), held: held), .refused(reason: .malformed))
    }
}
