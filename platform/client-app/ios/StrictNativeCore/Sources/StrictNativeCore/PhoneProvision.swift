import Foundation

/// Installed only by the independently qualified native configuration.
/// A restart can restore a read capability, never an actionable session.
@MainActor public protocol PhoneAdmissionSource: AnyObject {
    func next() async throws -> PhoneAdmission
    func current() -> Bool
    func enrollmentRecord(for finish: Data) async throws -> BankRecordRef
    func save(_ enrollment: VerifiedPhoneEnrollment) throws
}

public enum PhoneAdmission {
    case enrollment(PhoneEnrollmentRoutes)
    case recovery(PhoneOutcomeReader)
    case review(PhoneRoutes, HeldBankContext, HeldBankReviewContext, VerifiedPhoneEnrollment)
}

/// Native process-local dependency injection. No decoded HTTP or Dart
/// value can supply an authority. A lost mandate requires fresh installation.
@MainActor public final class PhoneProvision {
    private var source: PhoneAdmissionSource?
    private let invalidate: () -> Void

    public init(invalidate: @escaping () -> Void) {
        self.invalidate = invalidate
    }

    public var current: PhoneAdmissionSource? {
        guard let source else { return nil }
        guard source.current() else { withdraw(); return nil }
        return source
    }

    public func install(_ authority: PhoneAdmissionSource) -> Bool {
        guard source == nil, authority.current() else { return false }
        source = authority
        return true
    }

    public func withdraw() {
        guard source != nil else { return }
        source = nil
        invalidate()
    }
}
