import Foundation
import StrictNativeCore
import XCTest

@MainActor private final class EmptySource: PhoneAdmissionSource {
    enum Unavailable: Error { case absent }
    var valid = false
    func current() -> Bool { valid }
    func next() async throws -> PhoneAdmission { throw Unavailable.absent }
    func enrollmentRecord(for finish: Data) async throws -> BankRecordRef { throw Unavailable.absent }
    func save(_ enrollment: VerifiedPhoneEnrollment) throws { throw Unavailable.absent }
}

final class PhoneProvisionTests: XCTestCase {
    @MainActor func testNativeSourceRequiresCurrentAuthorityAndExplicitWithdrawal() async {
        var invalidations = 0
        let slot = PhoneProvision { invalidations += 1 }
        let first = EmptySource()
        let other = EmptySource()
        XCTAssertNil(slot.current)
        XCTAssertFalse(slot.install(first))
        first.valid = true
        other.valid = true
        XCTAssertTrue(slot.install(first))
        XCTAssertFalse(slot.install(other))
        XCTAssertTrue(slot.current === first)
        first.valid = false
        XCTAssertNil(slot.current)
        XCTAssertEqual(invalidations, 1)
        first.valid = true
        XCTAssertNil(slot.current)
        XCTAssertTrue(slot.install(other))
        slot.withdraw()
        slot.withdraw()
        XCTAssertEqual(invalidations, 2)
        XCTAssertNil(slot.current)
    }
}
