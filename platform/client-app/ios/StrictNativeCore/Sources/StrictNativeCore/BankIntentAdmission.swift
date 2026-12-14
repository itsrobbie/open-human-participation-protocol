import CryptoKit
import Foundation
import JavaScriptCore

/// Exact held scope (all eight members must match).
public struct BankScope: Sendable, Equatable {
    public var environment: String
    public var bankID: String
    public var resolverID: String
    public var tenantID: String
    public var subjectID: String
    public var registrationID: String
    public var bankOrigin: String
    public var resolverOrigin: String
    public init(environment: String, bankID: String, resolverID: String, tenantID: String, subjectID: String, registrationID: String, bankOrigin: String, resolverOrigin: String) {
        self.environment = environment; self.bankID = bankID; self.resolverID = resolverID
        self.tenantID = tenantID; self.subjectID = subjectID; self.registrationID = registrationID
        self.bankOrigin = bankOrigin; self.resolverOrigin = resolverOrigin
    }
}

/// Exact held attempt facts (window checked only against heldNowSeconds).
public struct BankAttempt: Sendable, Equatable {
    public let operationID: String
    public let requestID: String
    public let revision: Int64
    public let challenge: String
    public let issuedAt: Int64
    public let expiresAt: Int64
    public let credentialID: String
    public let epoch: Int64
    public let keyRef: String
    /// Complete Scope and Selection from the same Attempt object.
    /// Equality therefore covers every Attempt member; the defaults
    /// exist only so pre-existing call sites that never parse a token
    /// keep compiling — parsers always supply the parsed values and
    /// review admission compares them against the checked Intent.
    public let scope: BankScope
    public let selection: BankSelection
    public init(operationID: String, requestID: String, revision: Int64, challenge: String, issuedAt: Int64, expiresAt: Int64, credentialID: String, epoch: Int64, keyRef: String, scope: BankScope = BankScope(environment: "", bankID: "", resolverID: "", tenantID: "", subjectID: "", registrationID: "", bankOrigin: "", resolverOrigin: ""), selection: BankSelection = BankSelection(profile: "", evidenceClass: "", suite: "", decisionBinding: "", method: "", profileVersion: 0, termsVersion: 0, templateVersion: 0, methodVersion: 0, appleEnvironment: "", launchCategory: 0, bundleVersion: "", qualificationID: "")) {
        self.operationID = operationID; self.requestID = requestID; self.revision = revision
        self.challenge = challenge; self.issuedAt = issuedAt; self.expiresAt = expiresAt
        self.credentialID = credentialID; self.epoch = epoch; self.keyRef = keyRef
        self.scope = scope; self.selection = selection
    }
}

/// Exact held selection selectors (options validated for shape, compared by pin/fields at owner boundary).
public struct BankSelection: Sendable, Equatable {
    public let profile: String
    public let evidenceClass: String
    public let suite: String
    public let decisionBinding: String
    public let method: String
    public let profileVersion: Int64
    public let termsVersion: Int64
    public let templateVersion: Int64
    public let methodVersion: Int64
    public let appleEnvironment: String
    public let launchCategory: Int64
    public let bundleVersion: String
    public let qualificationID: String
    public init(profile: String, evidenceClass: String, suite: String, decisionBinding: String, method: String, profileVersion: Int64, termsVersion: Int64, templateVersion: Int64, methodVersion: Int64, appleEnvironment: String, launchCategory: Int64, bundleVersion: String, qualificationID: String) {
        self.profile = profile; self.evidenceClass = evidenceClass; self.suite = suite
        self.decisionBinding = decisionBinding; self.method = method
        self.profileVersion = profileVersion; self.termsVersion = termsVersion
        self.templateVersion = templateVersion; self.methodVersion = methodVersion
        self.appleEnvironment = appleEnvironment; self.launchCategory = launchCategory
        self.bundleVersion = bundleVersion; self.qualificationID = qualificationID
    }
}

/// Immutable verified terms snapshot (minor units, exact labels preserved).
public struct BankTerms: Sendable, Equatable {
    public let requesterLabel: String
    public let beneficiaryLabel: String
    public let sourceID: String
    public let destinationID: String
    public let reference: String
    public let destinationRevision: Int64
    public let action: String
    public let execution: String
    public let currency: String
    public var amountMinor: Int64
    public var feeMinor: Int64
    public var totalMinor: Int64
    public init(requesterLabel: String, beneficiaryLabel: String, sourceID: String, destinationID: String, reference: String, destinationRevision: Int64, action: String, execution: String, currency: String, amountMinor: Int64, feeMinor: Int64, totalMinor: Int64) {
        self.requesterLabel = requesterLabel; self.beneficiaryLabel = beneficiaryLabel
        self.sourceID = sourceID; self.destinationID = destinationID; self.reference = reference
        self.destinationRevision = destinationRevision; self.action = action; self.execution = execution
        self.currency = currency; self.amountMinor = amountMinor; self.feeMinor = feeMinor; self.totalMinor = totalMinor
    }
}

/// One ordered display field derived from checked terms (never from unverified input).
public struct BankDisplayField: Sendable, Equatable {
    public let key: String
    public let label: String
    public let value: String
    public init(key: String, label: String, value: String) { self.key = key; self.label = label; self.value = value }
    public var spoken: String { "\(label): \(value)" }
}

/// Independently held Bank context. No conclusion uses an assumed current
/// time, grant, or policy: window checks use only heldNowSeconds facts.
public struct HeldBankContext: Sendable {
    public var expectedIntentCommitment: String
    public var bankPublicPoint: Data
    public var expectedKid: String
    public var expectedScope: BankScope
    public var expectedAttempt: BankAttempt
    public var expectedSelection: BankSelection
    public var expectedTerms: BankTerms
    public var expectedFloorDigest: String
    public var expectedCapabilitiesDigest: String
    public var heldNowSeconds: Int64
    public var maxAmountMinor: Int64
    public var maxTotalMinor: Int64
    public init(expectedIntentCommitment: String, bankPublicPoint: Data, expectedKid: String, expectedScope: BankScope, expectedAttempt: BankAttempt, expectedSelection: BankSelection, expectedTerms: BankTerms, expectedFloorDigest: String, expectedCapabilitiesDigest: String, heldNowSeconds: Int64, maxAmountMinor: Int64, maxTotalMinor: Int64) {
        self.expectedIntentCommitment = expectedIntentCommitment
        self.bankPublicPoint = Data(bankPublicPoint)
        self.expectedKid = expectedKid
        self.expectedScope = expectedScope
        self.expectedAttempt = expectedAttempt
        self.expectedSelection = expectedSelection
        self.expectedTerms = expectedTerms
        self.expectedFloorDigest = expectedFloorDigest
        self.expectedCapabilitiesDigest = expectedCapabilitiesDigest
        self.heldNowSeconds = heldNowSeconds
        self.maxAmountMinor = maxAmountMinor
        self.maxTotalMinor = maxTotalMinor
    }
}

/// Checked Intent: retained detached original, commitment, terms, ordered display fields.
public struct CheckedBankIntent: Sendable {
    public let original: Data
    public let intentCommitment: String
    public let scope: BankScope
    public let attempt: BankAttempt
    public let selection: BankSelection
    public let terms: BankTerms
    /// Verified floor/capabilities digests carried from the checked
    /// Intent payload; review admission requires both grants to match.
    public let floorDigest: String
    public let capabilitiesDigest: String
    public let displayFields: [BankDisplayField]
    fileprivate init(original: Data, intentCommitment: String, scope: BankScope, attempt: BankAttempt, selection: BankSelection, terms: BankTerms, floorDigest: String, capabilitiesDigest: String) {
        self.original = Data(original)
        self.intentCommitment = intentCommitment
        self.scope = scope
        self.attempt = attempt
        self.selection = selection
        self.terms = terms
        self.floorDigest = floorDigest
        self.capabilitiesDigest = capabilitiesDigest
        self.displayFields = BankIntentAdmission.displayFields(for: terms, scope: scope)
    }
}

public enum BankIntentRefusal: Sendable, Equatable {
    case malformed
    case wrongPurpose
    case signatureInvalid
    case pinMismatch
    case scopeMismatch
    case attemptMismatch
    case termsMismatch
    case selectionMismatch
    case digestMismatch
    case outsideWindow
    case limitsExceeded
}

public enum BankIntentUnsupported: Sendable, Equatable {
    case unknownVersion
}

public enum BankIntentResult: Sendable {
    case admitted(CheckedBankIntent)
    case refused(reason: BankIntentRefusal)
    case unsupported(reason: BankIntentUnsupported)
}

/// Exact Bank Intent admission (bounded slice).
///
/// Caps first (24 KiB compact, detached copy), canonical segment/header
/// framing, CryptoKit ES256 verification over the untouched ASCII
/// first-two-segments signing input under the held Bank point, canonical
/// JCS byte equality via a private bounded reader, closed v1 shapes, and
/// complete held-context equality (pin, scope, attempt, selection,
/// floor/capabilities digests, terms + limits, held window). Unknown
/// signed versions yield unsupported with no projection. Begin/Confirm,
/// grants beyond held facts, session activation and signing are later.
public enum BankIntentAdmission {
    private static let maxCompactBytes = 24 * 1024
    private static let maxHeaderBytes = 512
    private static let maxPayloadBytes = 16 * 1024
    private static let maxDepth = 16
    private static let maxArrayElements = 16
    private static let maxInteger: Int64 = 9007199254740991

    public static func verify(original: Data, held: HeldBankContext) -> BankIntentResult {
        guard original.count <= maxCompactBytes else { return .refused(reason: .malformed) }
        let owned = Data(original)
        guard let text = String(data: owned, encoding: .utf8),
              text.allSatisfy({ $0.isASCII }) else { return .refused(reason: .malformed) }
        let parts = text.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, parts.allSatisfy({ !$0.isEmpty }) else { return .refused(reason: .malformed) }
        // Encoded-length caps before decoding any segment. Signature width
        // is opaque at common framing (bounded only by the compact envelope).
        guard parts[0].count <= 683, parts[1].count <= 21846, parts[2].count <= 32768 else {
            return .refused(reason: .malformed)
        }
        guard let headerData = decodeCanonical(parts[0]), headerData.count <= maxHeaderBytes,
              let payloadData = decodeCanonical(parts[1]), payloadData.count <= maxPayloadBytes,
              let signature = decodeCanonical(parts[2]) else {
            return .refused(reason: .malformed)
        }
        // Common framing: bounded RFC 8785 canonical JSON for header and
        // payload (general JSON incl. booleans/null/fractions), closed
        // header with ID fields, positive safe integer v. No v1 grammar,
        // ASCII, number-type or signature-width rules apply here.
        guard let headerGeneral = GeneralJSON.parse(headerData), GeneralJSON.reencode(headerGeneral) == headerData,
              let payloadGeneral = GeneralJSON.parse(payloadData), GeneralJSON.reencode(payloadGeneral) == payloadData else {
            return .refused(reason: .malformed)
        }
        guard headerGeneral.fields?.count == 3,
              headerGeneral.stringField("alg") != nil, isID(headerGeneral.stringField("alg") ?? ""),
              headerGeneral.stringField("kid") != nil, isID(headerGeneral.stringField("kid") ?? ""),
              headerGeneral.stringField("typ") != nil, isID(headerGeneral.stringField("typ") ?? "") else {
            return .refused(reason: .malformed)
        }
        guard let version = payloadGeneral.positiveVersion else { return .refused(reason: .malformed) }
        guard version == 1 else { return .unsupported(reason: .unknownVersion) }
        // v1 branch only now: ASCII/integer JSON grammar, ES256 role, 64B sig.
        guard headerGeneral.stringField("alg") == "ES256",
              headerGeneral.stringField("typ") == "ohpp.pc1.intent",
              headerGeneral.stringField("kid") == held.expectedKid,
              signature.count == 64 else {
            return .refused(reason: .wrongPurpose)
        }
        guard let headerValue = BoundedJSON.parse(headerData), BoundedJSON.reencode(headerValue) == headerData,
              let payloadValue = BoundedJSON.parse(payloadData), BoundedJSON.reencode(payloadValue) == payloadData else {
            return .refused(reason: .malformed)
        }
        // Commitment + exact pin over original bytes.
        let commitment = intentCommitment(of: owned)
        guard commitment == held.expectedIntentCommitment else { return .refused(reason: .pinMismatch) }
        // Signature over untouched signing input (hashing overload, once).
        guard let publicKey = try? P256.Signing.PublicKey(x963Representation: held.bankPublicPoint),
              let esig = try? P256.Signing.ECDSASignature(rawRepresentation: signature) else {
            return .refused(reason: .signatureInvalid)
        }
        let signingInput = Data("\(parts[0]).\(parts[1])".utf8)
        guard publicKey.isValidSignature(esig, for: signingInput) else { return .refused(reason: .signatureInvalid) }
        // Closed v1 shapes.
        guard let intent = parseIntent(payloadValue) else { return .refused(reason: .malformed) }
        guard intent.scope == held.expectedScope else { return .refused(reason: .scopeMismatch) }
        guard selectionMatches(intent.selection, held.expectedSelection) else { return .refused(reason: .selectionMismatch) }
        guard attemptMatches(intent.attempt, held.expectedAttempt) else { return .refused(reason: .attemptMismatch) }
        guard intent.floorDigest == held.expectedFloorDigest,
              intent.capabilitiesDigest == held.expectedCapabilitiesDigest else {
            return .refused(reason: .digestMismatch)
        }
        guard intent.terms == held.expectedTerms else { return .refused(reason: .termsMismatch) }
        // Held limits with checked arithmetic.
        let t = intent.terms
        guard t.amountMinor >= 1, t.amountMinor <= held.maxAmountMinor,
              t.feeMinor == 0, t.totalMinor == t.amountMinor + t.feeMinor,
              t.totalMinor <= held.maxTotalMinor, t.currency == "GBP" else {
            return .refused(reason: .limitsExceeded)
        }
        // Signed lifetime: expiresAt == issuedAt + 300 (checked, safe bounds).
        let signedAttempt = intent.attempt
        let (expectedExpiry, overflow) = signedAttempt.issuedAt.addingReportingOverflow(300)
        guard !overflow, signedAttempt.expiresAt == expectedExpiry,
              signedAttempt.issuedAt >= 0, signedAttempt.expiresAt <= maxInteger else {
            return .refused(reason: .malformed)
        }
        // Window only from held facts (half-open [issuedAt, expiresAt)).
        let now = held.heldNowSeconds
        guard signedAttempt.issuedAt <= now && now < signedAttempt.expiresAt else {
            return .refused(reason: .outsideWindow)
        }
        let checked = CheckedBankIntent(
            original: owned,
            intentCommitment: commitment,
            scope: intent.scope,
            attempt: intent.attempt,
            selection: intent.selection,
            terms: t,
            floorDigest: intent.floorDigest,
            capabilitiesDigest: intent.capabilitiesDigest)
        return .admitted(checked)
    }

    private struct ParsedIntent {
        let scope: BankScope
        let attempt: BankAttempt
        let selection: BankSelection
        let terms: BankTerms
        let floorDigest: String
        let capabilitiesDigest: String
    }

    private static func parseIntent(_ root: BoundedJSON.Value) -> ParsedIntent? {
        guard Set(root.fields?.map({ $0.0 }) ?? []) == ["v", "attempt", "terms", "capabilitiesDigest", "floorDigest"],
              let attemptObj = root.objectField("attempt"),
              let termsObj = root.objectField("terms"),
              let floor = root.stringField("floorDigest"),
              let caps = root.stringField("capabilitiesDigest"),
              let scopeObj = attemptObj.objectField("scope"),
              let selectionObj = attemptObj.objectField("selection"),
              let enrollmentObj = attemptObj.objectField("enrollment"),
              let scope = parseScopeShared(scopeObj),
              let selection = parseSelectionShared(selectionObj),
              let terms = parseTerms(termsObj),
              let attemptID = attemptObj.stringField("operationId"), isID(attemptID),
              let requestID = attemptObj.stringField("requestId"), isID(requestID),
              let revision = attemptObj.integerField("revision"), revision >= 1,
              let challenge = attemptObj.stringField("challenge"), isD32OrNonce(challenge),
              let issuedAt = attemptObj.integerField("issuedAt"),
              let expiresAt = attemptObj.integerField("expiresAt"),
              let credentialID = enrollmentObj.stringField("credentialId"), isID(credentialID),
              let epoch = enrollmentObj.integerField("epoch"), epoch >= 1,
              let keyRef = enrollmentObj.stringField("keyRef"), isD32OrNonce(keyRef),
              isD32OrNonce(floor), isD32OrNonce(caps),
              Set(attemptObj.fields?.map({ $0.0 }) ?? []) == ["challenge", "enrollment", "expiresAt", "issuedAt", "operationId", "requestId", "revision", "scope", "selection"],
              Set(enrollmentObj.fields?.map({ $0.0 }) ?? []) == ["credentialId", "epoch", "keyRef"]
        else { return nil }
        let attempt = BankAttempt(operationID: attemptID, requestID: requestID, revision: revision, challenge: challenge, issuedAt: issuedAt, expiresAt: expiresAt, credentialID: credentialID, epoch: epoch, keyRef: keyRef, scope: scope, selection: selection)
        return ParsedIntent(scope: scope, attempt: attempt, selection: selection, terms: terms, floorDigest: floor, capabilitiesDigest: caps)
    }

    static func parseScopeShared(_ o: BoundedJSON.Value) -> BankScope? {
        guard Set(o.fields?.map({ $0.0 }) ?? []) == ["environment", "bankId", "resolverId", "tenantId", "subjectId", "registrationId", "bankOrigin", "resolverOrigin"],
              o.stringField("environment") == "demo-isolated",
              let b = o.stringField("bankId"), isID(b),
              let r = o.stringField("resolverId"), isID(r),
              let t = o.stringField("tenantId"), isID(t),
              let s = o.stringField("subjectId"), isID(s),
              let reg = o.stringField("registrationId"), isID(reg),
              let bo = o.stringField("bankOrigin"), isOrigin(bo),
              let ro = o.stringField("resolverOrigin"), isOrigin(ro)
        else { return nil }
        return BankScope(environment: "demo-isolated", bankID: b, resolverID: r, tenantID: t, subjectID: s, registrationID: reg, bankOrigin: bo, resolverOrigin: ro)
    }

    static func parseSelectionShared(_ o: BoundedJSON.Value) -> BankSelection? {
        guard Set(o.fields?.map({ $0.0 }) ?? []) == ["profile", "evidenceClass", "suite", "decisionBinding", "method", "profileVersion", "termsVersion", "templateVersion", "methodVersion", "options"],
              o.stringField("profile") == "payment-confirmation",
              o.stringField("evidenceClass") == "app-reviewed-phone",
              o.stringField("suite") == "jcs-es256-1",
              o.stringField("decisionBinding") == "common-jws-1",
              o.stringField("method") == "ohpp.apple.app-attest",
              let pv = o.integerField("profileVersion"), pv == 1,
              let tv = o.integerField("termsVersion"), tv == 1,
              let tplt = o.integerField("templateVersion"), tplt == 1,
              let mv = o.integerField("methodVersion"), mv == 1,
              let opts = o.objectField("options"),
              Set(opts.fields?.map({ $0.0 }) ?? []) == ["appleEnvironment", "launchCategory", "bundleVersion", "qualificationId"],
              opts.stringField("appleEnvironment") == "production",
              opts.integerField("launchCategory") == 2,
              let bundle = opts.stringField("bundleVersion"), isText(bundle),
              let qual = opts.stringField("qualificationId"), isID(qual)
        else { return nil }
        return BankSelection(profile: "payment-confirmation", evidenceClass: "app-reviewed-phone", suite: "jcs-es256-1", decisionBinding: "common-jws-1", method: "ohpp.apple.app-attest", profileVersion: pv, termsVersion: tv, templateVersion: tplt, methodVersion: mv, appleEnvironment: "production", launchCategory: 2, bundleVersion: bundle, qualificationID: qual)
    }

    static func isID(_ v: String) -> Bool {
        guard v.count >= 1, v.count <= 128, v.allSatisfy({ $0.isASCII }) else { return false }
        guard let first = v.first, first.isLetter || first.isNumber else { return false }
        return v.allSatisfy { $0.isLetter || $0.isNumber || $0 == "." || $0 == "_" || $0 == "-" }
    }
    static func isText(_ v: String) -> Bool {
        guard v.count >= 1, v.count <= 128 else { return false }
        guard v.first != " ", v.last != " " else { return false }
        for scalar in v.unicodeScalars {
            guard scalar.value >= 0x20, scalar.value <= 0x7E else { return false }
            if scalar == "<" || scalar == ">" || scalar == "&" { return false }
        }
        return true
    }
    static func isOrigin(_ v: String) -> Bool {
        guard v.hasPrefix("https://") else { return false }
        guard v.allSatisfy({ $0.isASCII }) else { return false }
        let host = String(v.dropFirst(8))
        guard !host.isEmpty, host.count <= 253 else { return false }
        guard !host.contains("/"), !host.contains(":"), !host.contains("@"),
              !host.contains("["), !host.contains("]"), !host.contains("?"), !host.contains("#") else { return false }
        // No leading/trailing dot and no empty labels (split omitting empties would hide them).
        guard !host.hasPrefix("."), !host.hasSuffix("."), !host.contains("..") else { return false }
        let labels = host.split(separator: ".", omittingEmptySubsequences: false)
        guard labels.count >= 2 else { return false }
        // Reject IP literals: all-numeric dotted quads.
        if labels.count == 4, labels.allSatisfy({ !$0.isEmpty && $0.allSatisfy({ $0 >= "0" && $0 <= "9" }) }) { return false }
        for label in labels {
            guard label.count >= 1, label.count <= 63 else { return false }
            guard !label.isEmpty else { return false }
            func isLowerOrDigit(_ c: Character) -> Bool { (c >= "a" && c <= "z") || (c >= "0" && c <= "9") }
            guard let first = label.first, let last = label.last, isLowerOrDigit(first), isLowerOrDigit(last) else { return false }
            guard label.allSatisfy({ isLowerOrDigit($0) || $0 == "-" }) else { return false }
        }
        return true
    }
    static func isD32OrNonce(_ v: String) -> Bool {
        guard v.count == 43 else { return false }
        var b64 = v.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        b64.append("=")
        guard let d = Data(base64Encoded: b64), d.count == 32 else { return false }
        let re = d.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        return re == v
    }

    /// Shared Attempt grammar for Intent and ReviewAdmission (one copy).
    static func parseAttemptShared(_ attemptObj: BoundedJSON.Value) -> BankAttempt? {
        guard let scopeObj = attemptObj.objectField("scope"), let scope = parseScopeShared(scopeObj),
              let selectionObj = attemptObj.objectField("selection"), let selection = parseSelectionShared(selectionObj),
              let enrollmentObj = attemptObj.objectField("enrollment"),
              let attemptID = attemptObj.stringField("operationId"), isID(attemptID),
              let requestID = attemptObj.stringField("requestId"), isID(requestID),
              let revision = attemptObj.integerField("revision"), revision >= 1,
              let challenge = attemptObj.stringField("challenge"), isD32OrNonce(challenge),
              let issuedAt = attemptObj.integerField("issuedAt"),
              let expiresAt = attemptObj.integerField("expiresAt"),
              let credentialID = enrollmentObj.stringField("credentialId"), isID(credentialID),
              let epoch = enrollmentObj.integerField("epoch"), epoch >= 1,
              let keyRef = enrollmentObj.stringField("keyRef"), isD32OrNonce(keyRef),
              Set(attemptObj.fields?.map({ $0.0 }) ?? []) == ["challenge", "enrollment", "expiresAt", "issuedAt", "operationId", "requestId", "revision", "scope", "selection"],
              Set(enrollmentObj.fields?.map({ $0.0 }) ?? []) == ["credentialId", "epoch", "keyRef"]
        else { return nil }
        return BankAttempt(operationID: attemptID, requestID: requestID, revision: revision, challenge: challenge, issuedAt: issuedAt, expiresAt: expiresAt, credentialID: credentialID, epoch: epoch, keyRef: keyRef, scope: scope, selection: selection)
    }

    private static func parseTerms(_ o: BoundedJSON.Value) -> BankTerms? {
        guard Set(o.fields?.map({ $0.0 }) ?? []) == ["requesterLabel", "beneficiaryLabel", "sourceId", "destinationId", "reference", "destinationRevision", "action", "execution", "currency", "amount", "fee", "total"],
              let rl = o.stringField("requesterLabel"), isText(rl),
              let bl = o.stringField("beneficiaryLabel"), isText(bl),
              let src = o.stringField("sourceId"), isID(src),
              let dst = o.stringField("destinationId"), isID(dst),
              let reference = o.stringField("reference"), isID(reference),
              let destRev = o.integerField("destinationRevision"), destRev >= 1,
              o.stringField("action") == "transfer",
              o.stringField("execution") == "now-once",
              o.stringField("currency") == "GBP",
              let amount = o.integerField("amount"), amount >= 1,
              let fee = o.integerField("fee"),
              let total = o.integerField("total"), total >= 1
        else { return nil }
        return BankTerms(requesterLabel: rl, beneficiaryLabel: bl, sourceID: src, destinationID: dst, reference: reference, destinationRevision: destRev, action: "transfer", execution: "now-once", currency: "GBP", amountMinor: amount, feeMinor: fee, totalMinor: total)
    }

    /// Complete legacy sentinel: every Scope and Selection member empty/zero.
    static func isLegacyEmptyScope(_ sc: BankScope) -> Bool {
        sc.environment.isEmpty && sc.bankID.isEmpty && sc.resolverID.isEmpty && sc.tenantID.isEmpty
            && sc.subjectID.isEmpty && sc.registrationID.isEmpty && sc.bankOrigin.isEmpty && sc.resolverOrigin.isEmpty
    }
    static func isLegacyEmptySelection(_ sel: BankSelection) -> Bool {
        sel.profile.isEmpty && sel.evidenceClass.isEmpty && sel.suite.isEmpty && sel.decisionBinding.isEmpty
            && sel.method.isEmpty && sel.profileVersion == 0 && sel.termsVersion == 0 && sel.templateVersion == 0
            && sel.methodVersion == 0 && sel.appleEnvironment.isEmpty && sel.launchCategory == 0
            && sel.bundleVersion.isEmpty && sel.qualificationID.isEmpty
    }
    private static func attemptMatches(_ a: BankAttempt, _ e: BankAttempt) -> Bool {
        // Core members always compared. Embedded Scope/Selection are
        // omitted ONLY for the complete legacy empty sentinel on both
        // sides (explicit absence); scope/selection equality then comes
        // from the explicit top-level guards above. ANY partially
        // populated embedded value is compared in full.
        guard a.operationID == e.operationID, a.requestID == e.requestID, a.revision == e.revision,
              a.challenge == e.challenge, a.issuedAt == e.issuedAt, a.expiresAt == e.expiresAt,
              a.credentialID == e.credentialID, a.epoch == e.epoch, a.keyRef == e.keyRef else { return false }
        // Omission keys off the HELD side being the complete sentinel:
        // parsed Attempts always carry real values (never the sentinel),
        // so a partial held value compares in full against them.
        let legacyOmitted = isLegacyEmptyScope(e.scope) && isLegacyEmptySelection(e.selection)
        if !legacyOmitted {
            guard a.scope == e.scope, a.selection == e.selection else { return false }
        }
        return true
    }
    private static func selectionMatches(_ s: BankSelection, _ e: BankSelection) -> Bool { s == e }

    static func displayFields(for t: BankTerms, scope: BankScope) -> [BankDisplayField] {
        func minor(_ v: Int64) -> String {
            let sign = v < 0 ? "-" : ""
            let a = abs(v)
            return "\(sign)\(t.currency) \(a / 100).\(String(format: "%02lld", a % 100))"
        }
        let actionText: String
        switch (t.action, t.execution) {
        case ("transfer", "now-once"): actionText = "Immediate transfer"
        default: actionText = "\(t.action) (\(t.execution))"
        }
        let executionText = t.execution == "now-once" ? "Execute now, once" : t.execution
        return [
            BankDisplayField(key: "bank", label: "Bank", value: "\(t.requesterLabel) (\(scope.bankOrigin))"),
            BankDisplayField(key: "action", label: "Action", value: actionText),
            BankDisplayField(key: "source", label: "From", value: t.sourceID),
            BankDisplayField(key: "beneficiary", label: "Beneficiary", value: t.beneficiaryLabel),
            BankDisplayField(key: "destination", label: "Destination", value: t.destinationID),
            BankDisplayField(key: "amount", label: "Amount", value: minor(t.amountMinor)),
            BankDisplayField(key: "fee", label: "Fee", value: minor(t.feeMinor)),
            BankDisplayField(key: "total", label: "Total debit", value: minor(t.totalMinor)),
            BankDisplayField(key: "reference", label: "Reference", value: t.reference),
            BankDisplayField(key: "execution", label: "Execution", value: executionText),
            BankDisplayField(key: "destinationRevision", label: "Destination revision", value: "\(t.destinationRevision)"),
        ]
    }

    private static func intentCommitment(of original: Data) -> String {
        let framed = "{\"data\":\"\(b64u(original))\",\"domain\":\"ohpp.pc1.intent\"}"
        return b64u(Data(SHA256.hash(data: Data(framed.utf8))))
    }

    private static func b64u(_ data: Data) -> String {
        data.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    /// Shared commitment `C(domain, original)` for Intent/ReviewAdmission.
    static func commitmentShared(domain: String, original: Data) -> String {
        let framed = "{\"data\":\"\(b64u(original))\",\"domain\":\"\(domain)\"}"
        return b64u(Data(SHA256.hash(data: Data(framed.utf8))))
    }

    static func decodeCanonicalShared(_ s: Substring) -> Data? { decodeCanonical(s) }

    private static func decodeCanonical(_ s: Substring) -> Data? {
        guard !s.isEmpty else { return nil }
        var b64 = String(s).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        guard let data = Data(base64Encoded: b64) else { return nil }
        return b64u(data) == String(s) ? data : nil
    }
}
