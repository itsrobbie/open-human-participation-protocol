import CryptoKit
import Foundation
import LocalAuthentication
import Security
import StrictNativeCore

/// One operation, one fresh LAContext. Security runs off the main actor
/// so that scene invalidation can cancel a blocked keychain operation.
final class StrictPaymentKeyAdapter: StrictSigningEngine, @unchecked Sendable {
    private let lock = NSLock()
    private var activeContext: LAContext?
    private var invalidated = false

    private var dismissed = false
    @MainActor var permitted: () -> Bool = { false }

    var promptCancelled: Bool {
        lock.lock(); defer { lock.unlock() }
        return dismissed
    }

    private func allowed() -> Bool {
        DispatchQueue.main.sync { self.permitted() }
    }

    private func recordCancellation() {
        lock.lock(); dismissed = true; lock.unlock()
    }

    static func enrollmentAccessControl() -> SecAccessControl? {
        SecAccessControlCreateWithFlags(
            nil,
            kSecAttrAccessibleWhenPasscodeSetThisDeviceOnly,
            [.privateKeyUsage, .devicePasscode],
            nil)
    }

    // The key reference is a commitment to a point available only AFTER
    // creation. Use full scope and epoch for lookup, then check the exact
    // enrolled point and key commitment separately at every use.
    private static func scopedTag(scope: String, epoch: Int) -> Data {
        Data("ohpp.strict.payment.v1|\(scope)|\(epoch)".utf8)
    }

    func createPoint(scope: String, epoch: Int) async throws -> Data {
        try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                guard Self.isCanonicalD32(scope), (1...Int(Int32.max)).contains(epoch),
                      self.allowed(), let acl = Self.enrollmentAccessControl() else {
                    continuation.resume(throwing: PhoneEnrollment.Failure.unavailable)
                    return
                }
                let tag = Self.scopedTag(scope: scope, epoch: epoch)
                // Never reuse or silently replace an existing epoch.
                let context = LAContext()
                context.interactionNotAllowed = true
                defer { context.invalidate() }
                let query = Self.lookupQuery(scope: scope, epoch: epoch, context: context)
                let attributes: [String: Any] = [
                    kSecAttrKeyType as String: kSecAttrKeyTypeECSECPrimeRandom,
                    kSecAttrKeySizeInBits as String: 256,
                    kSecAttrTokenID as String: kSecAttrTokenIDSecureEnclave,
                    kSecPrivateKeyAttrs as String: [
                        kSecAttrIsPermanent as String: true,
                        kSecAttrApplicationTag as String: tag,
                        kSecAttrAccessControl as String: acl
                    ] as [String: Any]
                ]
                guard SecItemCopyMatching(query as CFDictionary, nil) == errSecItemNotFound,
                      self.allowed(), let key = SecKeyCreateRandomKey(attributes as CFDictionary, nil),
                      let pub = SecKeyCopyPublicKey(key), let point = self.publicPoint(of: pub) else {
                    continuation.resume(throwing: PhoneEnrollment.Failure.unavailable)
                    return
                }
                continuation.resume(returning: point)
            }
        }
    }

    static func inputsQualified(_ requirements: PaymentKeyRequirements) -> Bool {
        guard isCanonicalD32(requirements.scope) else { return false }
        guard !requirements.target.isEmpty, requirements.target.utf8.count <= 4096 else { return false }
        guard requirements.epoch >= 1, requirements.epoch <= Int(Int32.max) else { return false }
        guard isCanonicalD32(requirements.keyRef) else { return false }
        return true
    }

    static func isCanonicalD32(_ value: String) -> Bool {
        guard value.count == 43 else { return false }
        for c in value {
            let ok = (c >= "A" && c <= "Z") || (c >= "a" && c <= "z") || (c >= "0" && c <= "9") || c == "-" || c == "_"
            if !ok { return false }
        }
        var b64 = value.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        b64.append("=")
        guard let decoded = Data(base64Encoded: b64), decoded.count == 32 else { return false }
        let re = decoded.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        return re == value
    }

    static func lookupQuery(scope: String, epoch: Int, context: LAContext? = nil) -> [String: Any] {
        var query: [String: Any] = [
            kSecClass as String: kSecClassKey,
            kSecAttrApplicationTag as String: scopedTag(scope: scope, epoch: epoch),
            kSecAttrTokenID as String: kSecAttrTokenIDSecureEnclave,
            kSecAttrKeyType as String: kSecAttrKeyTypeECSECPrimeRandom,
            kSecAttrKeyClass as String: kSecAttrKeyClassPrivate,
            kSecReturnRef as String: true,
        ]
        if let context { query[kSecUseAuthenticationContext as String] = context }
        return query
    }

    /// Externally callable scoped invalidation for the later Runner owner:
    /// invalidates the current context; no further use is possible.
    func invalidate() {
        lock.lock()
        let detached = activeContext
        activeContext = nil
        invalidated = true
        lock.unlock()
        detached?.invalidate()
    }

    func sign(bytes: Data, requirements: PaymentKeyRequirements, completion: @escaping @Sendable (Data?) -> Void) {
        guard Self.inputsQualified(requirements) else { completion(nil); return }
        lock.lock()
        if invalidated || activeContext != nil {
            lock.unlock()
            completion(nil)
            return
        }
        let context = LAContext()
        context.touchIDAuthenticationAllowableReuseDuration = 0
        activeContext = context
        lock.unlock()

        DispatchQueue.global(qos: .userInitiated).async {
            self.perform(bytes: bytes, requirements: requirements, context: context, completion: completion)
        }
    }

    private func perform(bytes: Data, requirements: PaymentKeyRequirements, context: LAContext,
                         completion: @escaping @Sendable (Data?) -> Void) {
        let result = signOnce(bytes: bytes, requirements: requirements, context: context)
        // Finalize under lock: detach this operation; discard a result
        // produced after invalidate() won. Invalidate off-lock, deliver once.
        lock.lock()
        let stillCurrent = !invalidated && activeContext === context
        if activeContext === context { activeContext = nil }
        lock.unlock()
        context.invalidate()
        completion(stillCurrent ? result : nil)
    }

    private func signOnce(bytes: Data, requirements: PaymentKeyRequirements, context: LAContext) -> Data? {
        var item: CFTypeRef?
        let query = Self.lookupQuery(scope: requirements.scope, epoch: requirements.epoch, context: context)
        guard allowed() else { return nil }
        let lookup = SecItemCopyMatching(query as CFDictionary, &item)
        if lookup == errSecUserCanceled { recordCancellation() }
        guard lookup == errSecSuccess, item != nil else { return nil }
        guard CFGetTypeID(item!) == SecKeyGetTypeID() else { return nil }
        let key = item as! SecKey
        // Verify known key characteristics via attributes (type/size/token).
        let keyAttrs = SecKeyCopyAttributes(key) as? [String: Any]
        guard (keyAttrs?[kSecAttrKeyType as String] as? String) == (kSecAttrKeyTypeECSECPrimeRandom as String),
              (keyAttrs?[kSecAttrKeySizeInBits as String] as? Int) == 256,
              (keyAttrs?[kSecAttrTokenID as String] as? String) == (kSecAttrTokenIDSecureEnclave as String) else { return nil }
        guard let publicKey = SecKeyCopyPublicKey(key),
              publicPoint(of: publicKey) == requirements.expectedPoint else { return nil }
        guard SecKeyIsAlgorithmSupported(key, .sign, .ecdsaSignatureMessageX962SHA256) else { return nil }
        var error: Unmanaged<CFError>?
        guard allowed() else { return nil }
        guard let der = SecKeyCreateSignature(
            key, .ecdsaSignatureMessageX962SHA256, bytes as CFData, &error) as Data? else {
            if let failure = error?.takeRetainedValue() {
                let code = CFErrorGetCode(failure)
                if code == Int(errSecUserCanceled) ||
                    (CFErrorGetDomain(failure) as String == LAError.errorDomain && code == LAError.userCancel.rawValue) {
                    recordCancellation()
                }
            }
            return nil
        }
        guard let raw = StrictDERConversion.rawFromDER(der),
            StrictDERConversion.derFromRaw(raw) == der else { return nil }
        return raw
    }

    private func publicPoint(of key: SecKey) -> Data? {
        // Only the actual exported full uncompressed point; no hash substitution.
        guard let exported = SecKeyCopyExternalRepresentation(key, nil) as Data?, exported.count == 65,
              exported.first == 0x04 else { return nil }
        return exported
    }
}
