import CryptoKit
import Foundation

/// Supplied only for a provisioned Attester's approved enrollment mandate.
/// The trusted Bank interval becomes nil on suspension, retirement or loss
/// of authority. It must never be replaced by local wall time.
public struct EnrollmentAuthority {
    public let scope: BankScope
    let selection: BankSelection
    let qualification: BankRecordRef
    let floor, kid: String
    let point: Data
    let startPin, enrollmentID, credentialID: String
    let epoch: Int
    let interval: () -> ClosedRange<Int64>?

    public init(scope: BankScope, selection: BankSelection, qualification: BankRecordRef,
                floor: String, kid: String, point: Data, startPin: String, enrollmentID: String,
                credentialID: String, epoch: Int, interval: @escaping () -> ClosedRange<Int64>?) {
        self.scope = scope
        self.selection = selection
        self.qualification = qualification
        self.floor = floor
        self.kid = kid
        self.point = point
        self.startPin = startPin
        self.enrollmentID = enrollmentID
        self.credentialID = credentialID
        self.epoch = epoch
        self.interval = interval
    }
}

@MainActor public protocol EnrollmentTransport {
    var bankPeer: PhonePeer? { get }
    func start() async throws -> Data
    /// Return the original Bank Grant for independent admission. Never
    /// promote a completed Finish or the response alone to current status.
    func finish(original: Data, authorized: @escaping @MainActor () -> Bool) async throws -> Data
}

@MainActor public final class PhoneEnrollment {
    public enum Failure: Error { case unavailable }
    private let current: () -> Bool
    private let authority: EnrollmentAuthority
    private let issued, expiry: Int64
    private var consumed = false
    private var candidate: (point: Data, api: String, finish: Data)?
    public let start: Data

    public init?(start: Data, authority a: EnrollmentAuthority, current: @escaping () -> Bool) {
        guard start.count <= 24576, let token = String(data: start, encoding: .ascii),
              BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.enroll-start", original: start) == a.startPin
        else { return nil }
        let parts = token.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, BankIntentAdmission.isID(a.kid),
              let input = HeldSigningInput(bytes: Data(parts.prefix(2).joined(separator: ".").utf8)),
              let raw = BankIntentAdmission.decodeCanonicalShared(parts[2]),
              Self.signed(input.bytes, raw, point: a.point) == start,
              let header = BankIntentAdmission.decodeCanonicalShared(parts[0]),
              header == Self.header("enroll-start", a.kid),
              let payload = BankIntentAdmission.decodeCanonicalShared(parts[1]),
              let body = BoundedJSON.parse(payload), BoundedJSON.reencode(body) == payload,
              body.fields?.count == 12, body.integerField("v") == 1,
              body.stringField("purpose") == "enroll-payment-key",
              let challenge = body.stringField("challenge"), BankIntentAdmission.isD32OrNonce(challenge),
              let scope = body.objectField("scope"), BankIntentAdmission.parseScopeShared(scope) == a.scope,
              let selection = body.objectField("selection"), BankIntentAdmission.parseSelectionShared(selection) == a.selection,
              let ref = body.objectField("qualification"), ref.fields?.count == 2,
              ref.stringField("id") == a.qualification.id, a.selection.qualificationID == a.qualification.id,
              ref.stringField("digest") == a.qualification.digest, BankIntentAdmission.isD32OrNonce(a.qualification.digest),
              body.stringField("floorDigest") == a.floor, BankIntentAdmission.isD32OrNonce(a.floor),
              body.stringField("enrollId") == a.enrollmentID, BankIntentAdmission.isID(a.enrollmentID),
              body.stringField("credentialId") == a.credentialID, BankIntentAdmission.isID(a.credentialID),
              body.integerField("epoch") == Int64(a.epoch), (1...Int(Int32.max)).contains(a.epoch),
              let first = body.integerField("issuedAt"), let end = body.integerField("expiresAt"),
              end > first, end - first <= 300 else { return nil }
        issued = first
        expiry = end
        authority = a
        self.start = start
        self.current = current
        guard live else { return nil }
    }

    public var live: Bool {
        guard current(), !Task.isCancelled, let interval = authority.interval(),
              interval.lowerBound >= issued, interval.upperBound < expiry else { return false }
        return interval.upperBound - interval.lowerBound <= 2
    }

    public static func keyScope(_ scope: BankScope) -> String {
        BankIntentAdmission.commitmentShared(domain: "ohpp.local.payment-key-scope",
            original: BoundedJSON.reencode(BankReviewOwner.scopeValue(scope)))
    }

    private nonisolated static func b64(_ bytes: Data) -> String {
        bytes.base64EncodedString().replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    static func appKey(_ api: String) -> String? {
        guard api.utf8.count == 44, let raw = Data(base64Encoded: api), raw.count == 32,
              raw.base64EncodedString() == api else { return nil }
        return b64(raw)
    }

    private static func header(_ role: String, _ kid: String) -> Data {
        BoundedJSON.reencode(.object([("alg", .string("ES256")), ("kid", .string(kid)),
                                     ("typ", .string("ohpp.pc1." + role))]))
    }

    nonisolated static func signed(_ input: Data, _ raw: Data, point: Data) -> Data? {
        guard raw.count == 64, point.count == 65, point.first == 4,
              let key = try? P256.Signing.PublicKey(x963Representation: point),
              let signature = try? P256.Signing.ECDSASignature(rawRepresentation: raw),
              key.isValidSignature(signature, for: input) else { return nil }
        let token = input + Data(("." + b64(raw)).utf8)
        return token.count <= 24576 ? token : nil
    }

    static func clientHash(_ stage: String, _ fields: [(String, BoundedJSON.Value)]) -> Data {
        let body = BoundedJSON.reencode(.object(fields))
        let frame = BoundedJSON.reencode(.object([("data", .string(b64(body))),
                                                ("domain", .string("ohpp.pc1.apple." + stage))]))
        return Data(SHA256.hash(data: frame))
    }

    public func finish(attest: AppAttestClient, signer: StrictSigningEngine,
                       createPoint: (String, Int) async throws -> Data) async throws -> Data {
        guard !consumed, live else { throw Failure.unavailable }
        consumed = true
        let a = authority
        let api = try await attest.generateKey()
        guard live, let keyID = Self.appKey(api) else { throw Failure.unavailable }
        let pre = Self.clientHash("pre-key", [("startDigest", .string(a.startPin))])
        let attestation = try await attest.attest(keyID: api, hash: pre)
        guard live, (1...32768).contains(attestation.count) else { throw Failure.unavailable }
        let scope = Self.keyScope(a.scope)
        let point = try await createPoint(scope, a.epoch)
        guard live, point.count == 65, point.first == 4,
              (try? P256.Signing.PublicKey(x963Representation: point)) != nil,
              Self.b64(Data(SHA256.hash(data: point))) != keyID else { throw Failure.unavailable }
        let requirements = PaymentKeyRequirements(keyID: a.credentialID, epoch: a.epoch,
            keyRef: BankReviewOwner.paymentPointCommitment(point), expectedPoint: point,
            scope: scope, target: a.scope.bankOrigin)
        let digest = BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.apple.attestation", original: attestation)
        let payload = BoundedJSON.reencode(.object([
            ("full", .object([("appKeyId", .string(keyID)), ("attestationDigest", .string(digest)),
                              ("paymentPoint", .string(Self.b64(point))), ("startDigest", .string(a.startPin))])),
            ("v", .integer(1))
        ]))
        let input = Data((Self.b64(Self.header("enroll-proof", a.credentialID)) + "." + Self.b64(payload)).utf8)
        let signature: Data? = await withCheckedContinuation { continuation in
            signer.sign(bytes: input, requirements: requirements) { continuation.resume(returning: $0) }
        }
        guard live, let signature, let proof = Self.signed(input, signature, point: point) else { throw Failure.unavailable }
        let proofDigest = BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.enroll-proof", original: proof)
        let hash = Self.clientHash("enroll", [("proofDigest", .string(proofDigest)), ("startDigest", .string(a.startPin))])
        let assertion = try await attest.assertion(keyID: api, hash: hash)
        guard live, (1...8192).contains(assertion.count) else { throw Failure.unavailable }
        let finish = BoundedJSON.reencode(.object([
            ("assertion", .string(Self.b64(assertion))), ("attestation", .string(Self.b64(attestation))),
            ("proof", .string(String(decoding: proof, as: UTF8.self))), ("v", .integer(1))
        ]))

        candidate = (point, api, finish)
        return finish
    }

    /// The record reference comes from independent Bank custody, never
    /// the offered Grant. Only this verified result can enter Runner.
    public func verifyGrant(_ grant: Data, expected: BankRecordRef) throws -> VerifiedPhoneEnrollment {
        let a = authority
        guard live, let candidate, BankIntentAdmission.isID(expected.id),
              BankIntentAdmission.isD32OrNonce(expected.digest) else { throw Failure.unavailable }
        let keyRef = BankReviewOwner.paymentPointCommitment(candidate.point)
        let payload = BoundedJSON.reencode(.object([
            ("enrollId", .string(a.enrollmentID)),
            ("enrollment", .object([("credentialId", .string(a.credentialID)), ("epoch", .integer(Int64(a.epoch))),
                                     ("keyRef", .string(keyRef))])),
            ("record", .object([("digest", .string(expected.digest)), ("id", .string(expected.id))])),
            ("scope", BankReviewOwner.scopeValue(a.scope)), ("startDigest", .string(a.startPin)), ("v", .integer(1))
        ]))
        let input = Data((Self.b64(Self.header("enroll-grant", a.kid)) + "." + Self.b64(payload)).utf8)
        guard grant.count == input.count + 87,
              let signature = BankIntentAdmission.decodeCanonicalShared(Substring(String(decoding: grant.suffix(86), as: UTF8.self))),
              Self.signed(input, signature, point: a.point) == grant else { throw Failure.unavailable }
        return VerifiedPhoneEnrollment(start: start, finish: candidate.finish, grant: grant, record: expected,
            appKeyID: candidate.api, point: candidate.point, authority: a)
    }
}

public struct VerifiedPhoneEnrollment {
    public let start, finish, grant: Data
    public let record: BankRecordRef
    public let appKeyID: String
    public let point: Data
    let authority: EnrollmentAuthority

    @MainActor public func payment(for intent: CheckedBankIntent, review: HeldBankReviewContext) -> HeldPaymentFacts? {
        let a = authority
        let attempt = intent.attempt
        guard intent.scope == a.scope, intent.selection == a.selection, intent.floorDigest == a.floor,
              review.expectedEnrollmentRecord == record, review.expectedQualification == a.qualification,
              attempt.credentialID == a.credentialID, attempt.epoch == a.epoch,
              attempt.keyRef == BankReviewOwner.paymentPointCommitment(point) else { return nil }
        return HeldPaymentFacts(sessionID: UUID().uuidString, generation: 1, target: intent.scope.bankOrigin,
            scope: PhoneEnrollment.keyScope(intent.scope), credentialID: a.credentialID, epoch: a.epoch,
            keyRef: attempt.keyRef, expectedPaymentPoint: point, qualification: .qualified)
    }
}
