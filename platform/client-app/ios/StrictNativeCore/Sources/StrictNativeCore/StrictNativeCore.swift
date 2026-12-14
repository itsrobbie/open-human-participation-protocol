import Foundation

/// Capability/qualification fact for the held payment key, supplied by the
/// caller's trust source. Unknown or unqualified never enables signing.
public enum KeyQualification: Sendable {
    case qualified
    case unknown
    case unqualified
}

/// Fixed key requirements handed to the (future) Security adapter.
/// Distinct held facts: credential ID, enrollment epoch, enrolled key
/// reference (D32 string from the enrollment record), and exact point.
public struct PaymentKeyRequirements: Sendable, Equatable {
    public let keyID: String
    public let epoch: Int
    public let keyRef: String
    public let expectedPoint: Data
    public let scope: String
    public let target: String
    public let requiresPasscodeBoundKey: Bool
    public init(keyID: String, epoch: Int, keyRef: String, expectedPoint: Data, scope: String = "", target: String = "") {
        self.keyID = keyID
        self.epoch = epoch
        self.keyRef = keyRef
        self.expectedPoint = expectedPoint
        self.scope = scope
        self.target = target
        self.requiresPasscodeBoundKey = true
    }
}

/// Detached owned signing original: exactly two non-empty canonical
/// base64url segments joined by one dot, with decoded header <= 512 bytes,
/// decoded payload <= 16 KiB and outer compact <= 24 KiB. Transport
/// framing only; JCS/Decision semantics were validated upstream.
public struct HeldSigningInput: Sendable, Equatable {
    public let bytes: Data
    public init?(bytes: Data) {
        guard bytes.count <= 24 * 1024 else { return nil }
        // Explicit detached copy first; validate only the owned copy.
        let owned = Data(bytes)
        self.bytes = owned
        guard let text = String(data: owned, encoding: .utf8) else { return nil }
        let parts = text.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 2 else { return nil }
        for part in parts {
            guard !part.isEmpty else { return nil }
            guard part.allSatisfy({ c in (c >= "A" && c <= "Z") || (c >= "a" && c <= "z") || (c >= "0" && c <= "9") || c == "-" || c == "_" }) else { return nil }
            guard let decoded = Self.decodeCanonical(part) else { return nil }
            _ = decoded
        }
        guard let header = Self.decodeCanonical(parts[0]), header.count <= 512 else { return nil }
        guard let payload = Self.decodeCanonical(parts[1]), payload.count <= 16 * 1024 else { return nil }
    }
    private static func decodeCanonical(_ s: Substring) -> Data? {
        var b64 = String(s).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        guard let data = Data(base64Encoded: b64) else { return nil }
        // Canonical trailing-bit/round-trip check.
        let re = data.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        return re == String(s) ? data : nil
    }
}

/// Monotonic milliseconds; nil means continuity unavailable.
public protocol StrictMonotonicClockMS: Sendable {
    func nowMilliseconds() -> Int64?
}

/// Signer boundary with real callback. Production implementation (later
/// slice) owns Security; tests deliver through this same callback.
public protocol StrictSigningEngine: Sendable {
    func sign(bytes: Data, requirements: PaymentKeyRequirements, completion: @escaping @Sendable (Data?) -> Void)
}

/// Immutable held review inputs. Session identity is process-local and
/// independently qualified by the caller, bound to attempt/generation/
/// enrollment; it is never self-asserted by the session alone.
public struct HeldReview: Sendable {
    public let sessionID: String
    public let generation: Int
    public let target: String
    public let scope: String
    public let attemptID: String
    public let credentialID: String
    public let epoch: Int
    public let keyRef: String
    public let expectedPaymentPoint: Data
    public let signingInput: HeldSigningInput
    public let qualification: KeyQualification
    public let validFromMS: Int64
    public let validUntilMSExclusive: Int64

    public init(
        sessionID: String, generation: Int, target: String, scope: String,
        attemptID: String, credentialID: String, epoch: Int, keyRef: String,
        expectedPaymentPoint: Data, signingInput: HeldSigningInput,
        qualification: KeyQualification,
        validFromMS: Int64, validUntilMSExclusive: Int64
    ) {
        self.sessionID = sessionID
        self.generation = generation
        self.target = target
        self.scope = scope
        self.attemptID = attemptID
        self.credentialID = credentialID
        self.epoch = epoch
        self.keyRef = keyRef
        // Detach-copy the point so externally backed storage cannot alias held facts.
        self.expectedPaymentPoint = Data(expectedPaymentPoint)
        self.signingInput = signingInput
        self.qualification = qualification
        self.validFromMS = validFromMS
        self.validUntilMSExclusive = validUntilMSExclusive
    }

    public var requirements: PaymentKeyRequirements {
        PaymentKeyRequirements(keyID: credentialID, epoch: epoch, keyRef: keyRef, expectedPoint: expectedPaymentPoint, scope: scope, target: target)
    }
}

public enum StrictTerminalReason: Sendable, Equatable {
    case declined
    case expired
    case unavailable
    case interrupted
    case revoked
    case signerFailure
    case signed
    case refused
}

public enum StrictSessionOutcome: Sendable, Equatable {
    case signed(Data)
    case declined
    case refused
    /// Nonterminal: a competing Confirm/Decline arrived while the first
    /// choice is still signing. The pending operation is unaffected.
    case alreadyInProgress
    case terminal(StrictTerminalReason)
    case suppressedLate
}

/// Process-local qualified session identity. The caller mints/binds this
/// from independently held attempt/generation/enrollment facts; the
/// session only accepts operations presenting this exact identity.
public struct QualifiedSessionBinding: Sendable, Equatable {
    public let sessionID: String
    public let generation: Int
    public let target: String
    public let scope: String
    public let attemptID: String
    public let credentialID: String
    public let epoch: Int
    public let keyRef: String
    public init(held: HeldReview) {
        sessionID = held.sessionID
        generation = held.generation
        target = held.target
        scope = held.scope
        attemptID = held.attemptID
        credentialID = held.credentialID
        epoch = held.epoch
        keyRef = held.keyRef
    }
    public init(sessionID: String, generation: Int, target: String = "", scope: String = "", attemptID: String, credentialID: String, epoch: Int, keyRef: String) {
        self.sessionID = sessionID
        self.generation = generation
        self.target = target
        self.scope = scope
        self.attemptID = attemptID
        self.credentialID = credentialID
        self.epoch = epoch
        self.keyRef = keyRef
    }
    func matches(_ held: HeldReview) -> Bool {
        sessionID == held.sessionID && generation == held.generation && target == held.target && scope == held.scope
            && attemptID == held.attemptID && credentialID == held.credentialID && epoch == held.epoch && keyRef == held.keyRef
    }
}

/// Single production async path: reserve under lock -> signer off-lock ->
/// completion recheck of pending op, binding, qualification and exclusive
/// millisecond window -> deliver once. First terminal reason wins;
/// duplicates and delayed completions are suppressed. No test shortcuts.
public final class StrictNativeCoreSession: @unchecked Sendable {
    private enum Phase {
        case reviewing
        case signing(continuation: @Sendable (StrictSessionOutcome) -> Void)
        case terminal(StrictTerminalReason)
    }

    private let held: HeldReview
    private let binding: QualifiedSessionBinding
    private let signer: StrictSigningEngine
    private let clock: StrictMonotonicClockMS
    private let lock = NSLock()
    private var phase: Phase = .reviewing

    public init(held: HeldReview, binding: QualifiedSessionBinding, signer: StrictSigningEngine, clock: StrictMonotonicClockMS) {
        self.held = held
        self.binding = binding
        self.signer = signer
        self.clock = clock
    }

    public var terminalOutcome: StrictSessionOutcome? {
        lock.lock(); defer { lock.unlock() }
        guard case .terminal(let reason) = phase else { return nil }
        return Self.outcome(for: reason)
    }

    private static func outcome(for reason: StrictTerminalReason) -> StrictSessionOutcome {
        switch reason {
        case .declined: return .declined
        case .refused: return .refused
        default: return .terminal(reason)
        }
    }

    private enum WindowCheck { case valid, expired, unavailable }

    private func windowCheck() -> WindowCheck {
        guard let now = clock.nowMilliseconds() else { return .unavailable }
        return (held.validFromMS <= now && now < held.validUntilMSExclusive) ? .valid : .expired
    }

    /// Cancel/revoke at any time. If signing is pending, report terminal
    /// interruption immediately (continuation consumed once) even if the
    /// adapter never calls back; late callbacks then deliver nothing.
    public func cancel(reason: StrictTerminalReason) {
        lock.lock()
        var continuation: (@Sendable (StrictSessionOutcome) -> Void)?
        switch phase {
        case .reviewing:
            phase = .terminal(reason)
        case .signing(let pending):
            phase = .terminal(reason)
            continuation = pending
        case .terminal:
            break
        }
        lock.unlock()
        continuation?(Self.outcome(for: reason))
    }

    public func revoke() { cancel(reason: .revoked) }

    public func decline() -> StrictSessionOutcome {
        lock.lock(); defer { lock.unlock() }
        switch phase {
        case .terminal(let reason):
            return Self.outcome(for: reason)
        case .signing:
            // First choice already reserved; competing decline is a
            // nonterminal busy refusal, leaving the pending op intact.
            return .alreadyInProgress
        case .reviewing:
            break
        }
        guard binding.matches(held), held.epoch >= 1, held.qualification == .qualified else {
            phase = .terminal(.refused); return .refused
        }
        switch windowCheck() {
        case .valid:
            phase = .terminal(.declined); return .declined
        case .expired:
            phase = .terminal(.expired); return .terminal(.expired)
        case .unavailable:
            phase = .terminal(.unavailable); return .terminal(.unavailable)
        }
    }

    /// The one production confirmation path.
    public func confirm(completion: @escaping @Sendable (StrictSessionOutcome) -> Void) {
        lock.lock()
        switch phase {
        case .terminal(let reason):
            lock.unlock()
            completion(Self.outcome(for: reason))
            return
        case .signing:
            lock.unlock()
            completion(.alreadyInProgress)
            return
        case .reviewing:
            break
        }
        guard binding.matches(held), held.epoch >= 1, held.qualification == .qualified,
              held.expectedPaymentPoint.count == 65, held.expectedPaymentPoint.first == 0x04 else {
            phase = .terminal(.refused)
            lock.unlock()
            completion(.refused)
            return
        }
        switch windowCheck() {
        case .expired:
            phase = .terminal(.expired)
            lock.unlock()
            completion(.terminal(.expired))
            return
        case .unavailable:
            phase = .terminal(.unavailable)
            lock.unlock()
            completion(.terminal(.unavailable))
            return
        case .valid:
            break
        }
        phase = .signing(continuation: completion)
        let bytes = held.signingInput.bytes
        let requirements = held.requirements
        lock.unlock()

        signer.sign(bytes: bytes, requirements: requirements) { [weak self] signature in
            guard let self else { return }
            self.lock.lock()
            guard case .signing = self.phase else {
                // Duplicate/late callback after consumption: deliver nothing.
                self.lock.unlock()
                return
            }
            // Capture continuation and move to terminal before delivery (exactly once).
            let continuation: @Sendable (StrictSessionOutcome) -> Void
            if case .signing(let pending) = self.phase { continuation = pending } else { continuation = { _ in } }
            switch self.windowCheck() {
            case .unavailable:
                self.phase = .terminal(.unavailable)
                self.lock.unlock()
                continuation(.terminal(.unavailable))
                return
            case .expired:
                self.phase = .terminal(.expired)
                self.lock.unlock()
                continuation(.terminal(.expired))
                return
            case .valid:
                break
            }
            guard self.binding.matches(self.held), self.held.qualification == .qualified else {
                self.phase = .terminal(.refused)
                self.lock.unlock()
                continuation(.refused)
                return
            }
            guard let signature, signature.count == 64 else {
                self.phase = .terminal(.signerFailure)
                self.lock.unlock()
                continuation(.terminal(.signerFailure))
                return
            }
            self.phase = .terminal(.signed)
            self.lock.unlock()
            continuation(.signed(signature))
        }
    }
}

/// Strict DER <-> raw (r||s) conversion for P-256 ES256 signatures.
/// Bounds the envelope before any narrowing/copying, enforces minimal
/// positive integers with 1 <= r,s < n (P-256 order) in both directions,
/// and preserves S exactly (no low-S normalization). Representation only.
public enum StrictDERConversion {
    // P-256 order n (32-byte big-endian).
    private static let order: [UInt8] = [
        0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        0xBC, 0xE6, 0xFA, 0xAD, 0xA7, 0x17, 0x9E, 0x84,
        0xF3, 0xB9, 0xCA, 0xC2, 0xFC, 0x63, 0x25, 0x51,
    ]

    private static func scalarInRange(_ padded32: [UInt8]) -> Bool {
        if padded32.allSatisfy({ $0 == 0 }) { return false }
        for i in 0..<32 {
            if padded32[i] < order[i] { return true }
            if padded32[i] > order[i] { return false }
        }
        return false // equal to n is out of range
    }

    public static func rawFromDER(_ der: Data) -> Data? {
        guard der.count >= 8, der.count <= 74 else { return nil }
        let b = [UInt8](der)
        guard b[0] == 0x30 else { return nil }
        let declared = Int(b[1])
        guard declared == b.count - 2, declared <= 72 else { return nil }
        var i = 2
        func readScalar() -> [UInt8]? {
            guard i + 1 < b.count, b[i] == 0x02 else { return nil }
            let len = Int(b[i + 1])
            guard len >= 1, len <= 33, i + 2 + len <= b.count else { return nil }
            var raw = Array(b[(i + 2)..<(i + 2 + len)])
            i += 2 + len
            if raw.first! & 0x80 != 0 { return nil }
            if raw.count > 1 && raw[0] == 0x00 {
                if raw[1] & 0x80 == 0 { return nil }
                raw.removeFirst()
            }
            guard raw.count <= 32 else { return nil }
            let padded = Array(repeating: 0, count: 32 - raw.count) + raw
            return scalarInRange(padded) ? padded : nil
        }
        guard let r = readScalar(), let s = readScalar(), i == b.count else { return nil }
        return Data(r + s)
    }

    public static func derFromRaw(_ raw: Data) -> Data? {
        guard raw.count == 64 else { return nil }
        // Detach-copy the bounded 64 bytes first: callers may pass a Data
        // slice with nonzero startIndex, and fixed ranges would trap.
        let owned = Data(raw)
        let r = Array(owned[owned.startIndex..<(owned.startIndex + 32)])
        let s = Array(owned[(owned.startIndex + 32)..<(owned.startIndex + 64)])
        guard scalarInRange(r), scalarInRange(s) else { return nil }
        func encode(_ scalar: [UInt8]) -> [UInt8]? {
            var bytes = scalar
            while bytes.count > 1 && bytes.first == 0x00 && bytes[1] & 0x80 == 0 { bytes.removeFirst() }
            if bytes.first! & 0x80 != 0 { bytes.insert(0, at: 0) }
            guard bytes.count <= 33, !bytes.allSatisfy({ $0 == 0 }) else { return nil }
            return [0x02, UInt8(bytes.count)] + bytes
        }
        guard let ri = encode(r), let si = encode(s) else { return nil }
        let body = ri + si
        guard body.count <= 72 else { return nil }
        return Data([0x30, UInt8(body.count)] + body)
    }
}
