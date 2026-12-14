import CryptoKit
import Foundation

public struct PhonePostingLinks {
    let decision, receipt, evidence: String
    public init(decision: String, receipt: String, evidence: String) {
        self.decision = decision
        self.receipt = receipt
        self.evidence = evidence
    }
}

/// The provisioner selects a purpose-specific, issuer-scoped key history.
/// No embedded header, proof or unverified result can select an authority.
public struct PhoneAuthority {
    let kid, clock: String
    let point: Data
    let validity: Range<Int64>

    public init?(kid: String, point: Data, clock: String, validity: Range<Int64>) {
        guard BankIntentAdmission.isID(kid), BankIntentAdmission.isID(clock),
              !validity.isEmpty, point.count == 65,
              (try? P256.Signing.PublicKey(x963Representation: point)) != nil else { return nil }
        self.kid = kid
        self.point = point
        self.clock = clock
        self.validity = validity
    }

    private func verify(_ compact: String, role: String) throws -> BoundedJSON.Value {
        guard compact.utf8.count <= 24576, BankIntentAdmission.isID(kid) else { throw PhoneWireError.refused }
        let parts = compact.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, let input = HeldSigningInput(bytes: Data(parts.prefix(2).joined(separator: ".").utf8)),
              let header = BankIntentAdmission.decodeCanonicalShared(parts[0]),
              header == BoundedJSON.reencode(.object([("alg", .string("ES256")), ("kid", .string(kid)),
                                                     ("typ", .string("ohpp.pc1." + role))])),
              let raw = BankIntentAdmission.decodeCanonicalShared(parts[2]),
              PhoneEnrollment.signed(input.bytes, raw, point: point) == Data(compact.utf8),
              let payload = BankIntentAdmission.decodeCanonicalShared(parts[1]),
              let value = BoundedJSON.parse(payload), BoundedJSON.reencode(value) == payload,
              value.integerField("v") == 1 else { throw PhoneWireError.refused }
        return value
    }

    private func interval(_ value: BoundedJSON.Value?) throws -> ClosedRange<Int64> {
        guard let value, value.fields?.count == 3, BankIntentAdmission.isID(clock),
              value.stringField("sourceId") == clock, let lo = value.integerField("lo"), let hi = value.integerField("hi"),
              lo <= hi, hi - lo <= 2000, validity.contains(lo), validity.contains(hi) else { throw PhoneWireError.refused }
        return lo...hi
    }

    func receipt(_ state: BoundedJSON.Value, intent: CheckedBankIntent, submission: Data, policy: String) throws -> Data {
        let attempt = intent.attempt
        guard state.integerField("v") == 1, state.fields?.count == 4, state.stringField("requestId") == attempt.requestID,
              state.stringField("status") == "complete", let frame = state.objectField("evidence"),
              let fields = frame.fields, fields.count == 7,
              frame.stringField("intent").map({ Data($0.utf8) }) == intent.original,
              BoundedJSON.reencode(.object(fields.filter { !["intent", "receipt"].contains($0.0) })) == submission,
              let compact = frame.stringField("receipt"), let decision = frame.stringField("decision"),
              let manifest = frame.objectField("manifest") else { throw PhoneWireError.refused }
        let signed = try verify(compact, role: "receipt")
        let received = try interval(signed.objectField("received"))
        let checked = try interval(signed.objectField("checked"))
        guard signed.fields?.count == 10, signed.stringField("result") == "checked",
              BankIntentAdmission.isID(signed.stringField("receiptId") ?? ""), BankIntentAdmission.isID(policy),
              signed.stringField("appraisalPolicyId") == policy, signed.stringField("intentDigest") == intent.intentCommitment,
              let original = signed.objectField("attempt"),
              BoundedJSON.reencode(original) == BoundedJSON.reencode(BankReviewOwner.attemptValue(attempt)),
              signed.stringField("decisionDigest") == BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.decision", original: Data(decision.utf8)),
              signed.stringField("manifestDigest") == BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.manifest", original: BoundedJSON.reencode(manifest)),
              received.lowerBound / 1000 >= attempt.issuedAt, received.upperBound <= checked.lowerBound,
              checked.upperBound / 1000 < attempt.expiresAt else { throw PhoneWireError.refused }
        return Data(compact.utf8)
    }

    func outcome(_ state: BoundedJSON.Value, intent: CheckedBankIntent, initiation: String,
                 links: PhonePostingLinks?) throws -> String {
        let attempt = intent.attempt
        guard state.integerField("v") == 1, state.stringField("operationId") == attempt.operationID else {
            throw PhoneWireError.refused
        }
        if state.fields?.count == 3 && state.stringField("status") == "open" { return "checking" }
        guard state.fields?.count == 4, state.stringField("status") == "terminal",
              let token = state.stringField("outcome") else { throw PhoneWireError.refused }
        let signed = try verify(token, role: "bank-outcome")
        let effective = try interval(signed.objectField("effective"))
        guard let scope = signed.objectField("scope"), BankIntentAdmission.parseScopeShared(scope) == intent.scope,
              signed.stringField("operationId") == attempt.operationID,
              BankIntentAdmission.isD32OrNonce(initiation), signed.stringField("initiationDigest") == initiation,
              signed.integerField("revision") == attempt.revision, (signed.integerField("order") ?? 0) > 0,
              signed.integerField("effectiveAt") == effective.lowerBound / 1000,
              BankIntentAdmission.isID(signed.stringField("receiptId") ?? ""),
              BankIntentAdmission.isID(signed.stringField("transitionId") ?? "") else { throw PhoneWireError.refused }
        switch signed.stringField("outcome") {
        case "posted":
            guard signed.fields?.count == 19, let links,
                  [links.decision, links.receipt, links.evidence].allSatisfy(BankIntentAdmission.isD32OrNonce),
                  signed.stringField("requestId") == attempt.requestID,
                  signed.stringField("intentDigest") == intent.intentCommitment,
                  signed.stringField("decisionDigest") == links.decision,
                  signed.stringField("receiptDigest") == links.receipt,
                  signed.stringField("evidenceRecordDigest") == links.evidence,
                  BankIntentAdmission.isID(signed.stringField("postingId") ?? ""),
                  signed.stringField("currency") == "GBP", signed.integerField("total") == intent.terms.totalMinor
            else { throw PhoneWireError.refused }
            return "posted"
        case "cancelled", "closed-no-effect":
            let cancelled = signed.stringField("outcome") == "cancelled"
            guard signed.fields?.count == 12,
                  signed.stringField("reason") == (cancelled ? "authorized-cancel" : "reconciled-no-effect")
            else { throw PhoneWireError.refused }
            return "no-effect"
        default: throw PhoneWireError.refused
        }
    }
}
