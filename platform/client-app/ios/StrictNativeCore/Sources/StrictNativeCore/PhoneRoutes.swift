import Foundation

/// The provider owns independent pins and durable operations. A reservation
/// records only operation identity for read-only recovery before submission.
/// Never restore a choice, signature, nonce or clock from this record.
@MainActor public protocol PhoneCustody: AnyObject {
    func commitment(for request: BankReviewRequestBinding) async throws -> String
    func reserveRead(scope: BankScope, operationID: String) throws
    func archive(preReceipt: Data, resolverState: Data) throws
    func reportExit(operationID: String, cause: String, recovery: PhoneRecovery)
    func postingLinks(operationID: String) -> PhonePostingLinks?
}

@MainActor public final class PhoneEnrollmentRoutes: EnrollmentTransport {
    private let bank: PhoneTLS
    private let current: () -> Bool
    public var bankPeer: PhonePeer? { bank.peer }
    public let authority: EnrollmentAuthority
    public let origins: PhoneOrigins

    public init?(bank: PhoneTLS, origins: PhoneOrigins, authority: EnrollmentAuthority, current: @escaping () -> Bool) {
        guard bank.purpose == .enrollment, bank.resource == authority.enrollmentID, bank.scope == authority.scope,
              bank.origin == origins.bank, bank.pin == origins.bankAnchor,
              bank.scope.resolverOrigin == origins.resolver else { return nil }
        self.bank = bank
        self.current = current
        self.authority = authority
        self.origins = origins
    }

    public func prepare() async throws { try await bank.prepare(current: current) }

    public func start() async throws -> Data {
        try await bank.send(.start, current: current).token("start")
    }

    public func finish(original: Data, authorized: @escaping @MainActor () -> Bool) async throws -> Data {
        try await bank.send(.finish, original, dispatch: authorized, current: current).token("grant")
    }
}

@MainActor public final class PhoneOutcomeReader {
    private let reader: PhoneTLS
    private let signer: PhoneAuthority
    private let current: () -> Bool
    private let initiation: String
    private let custody: PhoneCustody
    public let intent: CheckedBankIntent
    public let origins: PhoneOrigins

    public init?(reader: PhoneTLS, origins: PhoneOrigins, signer: PhoneAuthority, intent: CheckedBankIntent,
                 initiation: String, custody: PhoneCustody, current: @escaping () -> Bool) {
        guard reader.purpose == .reader, reader.resource == intent.attempt.operationID,
              reader.scope == intent.scope, reader.origin == origins.bank, reader.pin == origins.bankAnchor,
              intent.scope.resolverOrigin == origins.resolver, BankIntentAdmission.isD32OrNonce(initiation)
        else { return nil }
        self.reader = reader
        self.origins = origins
        self.signer = signer
        self.intent = intent
        self.initiation = initiation
        self.custody = custody
        self.current = current
    }

    public func read() async -> String {
        do {
            let state = try await reader.send(.outcome, current: current)
            return try signer.outcome(state.body, intent: intent, initiation: initiation,
                                      links: custody.postingLinks(operationID: intent.attempt.operationID))
        } catch { return "unknown" }
    }

    func distinct(from identity: PhoneTLS, and authority: PhoneAuthority) -> Bool {
        reader.clientPin != identity.clientPin && signer.point != authority.point
    }
}

/// Bound at construction to one provisioned pending attempt. The provider
/// delivers the independently verified Intent, never terms from a push.
@MainActor public final class PhoneRoutes: PhoneTransport {
    private let bank, resolver: PhoneTLS
    private let receiptKey: PhoneAuthority
    private let policy: String
    private let custody: PhoneCustody
    private let current: () -> Bool
    private let noticeAuthorized: () -> Bool
    private var ended = false
    private var begun, confirmed: Data?
    private var submitted = false
    private var intent: CheckedBankIntent { outcome.intent }
    public let outcome: PhoneOutcomeReader
    public var bankPeer: PhonePeer? { bank.peer }
    public var resolverPeer: PhonePeer? { resolver.peer }

    public init?(bank: PhoneTLS, resolver: PhoneTLS, receiptKey: PhoneAuthority, policy: String,
                 outcome: PhoneOutcomeReader, custody: PhoneCustody, current: @escaping () -> Bool,
                 noticeAuthorized: @escaping () -> Bool) {
        let intent = outcome.intent
        let origins = outcome.origins
        guard bank.purpose == .review, resolver.purpose == .producer,
              bank.resource == intent.attempt.requestID, resolver.resource == bank.resource,
              bank.scope == intent.scope, resolver.scope == intent.scope,
              bank.pin == origins.bankAnchor, resolver.pin == origins.resolverAnchor,
              bank.origin == origins.bank, resolver.origin == origins.resolver,
              bank.clientPin != resolver.clientPin, outcome.distinct(from: bank, and: receiptKey),
              outcome.distinct(from: resolver, and: receiptKey), BankIntentAdmission.isID(policy)
        else { return nil }
        self.bank = bank
        self.resolver = resolver
        self.receiptKey = receiptKey
        self.policy = policy
        self.outcome = outcome
        self.custody = custody
        self.current = current
        self.noticeAuthorized = noticeAuthorized
    }

    public func prepare() async throws {
        guard !ended, begun == nil else { throw PhoneWireError.refused }
        try await bank.prepare(current: current)
        try await resolver.prepare(current: current)
    }

    public func review(_ request: BankReviewRequestBinding,
                       authorized: @escaping @MainActor () -> Bool) async throws -> PhoneGrant {
        guard !ended, request.requestID == bank.resource, request.operationID == intent.attempt.operationID,
              request.intentDigest == intent.intentCommitment, confirmed == nil,
              request.phase == (begun == nil ? "begin" : "confirm") else { throw PhoneWireError.refused }
        let route: BankRoute = begun == nil ? .begin : .confirm
        let reply = try await bank.send(route, request.requestBytes, dispatch: authorized, current: current)
        let original = try reply.token("review")
        let pin = try await custody.commitment(for: request)
        guard !ended, current(), !Task.isCancelled,
              pin == BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.review-admission", original: original)
        else { throw PhoneWireError.refused }
        if route == .begin { begun = original } else { confirmed = original }
        return PhoneGrant(binding: request, original: original, authenticatedPin: pin)
    }

    public func submit(_ value: PhoneEvidence, authorized: @escaping @MainActor () -> Bool) async throws {
        guard !ended, !submitted, current(), value.intent == intent.original,
              value.begin == begun, value.confirm == confirmed else { throw PhoneWireError.refused }
        submitted = true
        let submission = try value.encode(export: false)
        try custody.reserveRead(scope: intent.scope, operationID: intent.attempt.operationID)
        let state = try await resolver.send(.decision, submission, dispatch: authorized, current: current)
        guard !ended else { throw PhoneWireError.interrupted }
        _ = try receiptKey.receipt(state.body, intent: intent, submission: submission, policy: policy)
        try custody.archive(preReceipt: value.preReceipt(), resolverState: state.bytes)
    }

    public func exit(_ value: PhoneExit) {
        guard !ended, value.attempt == intent.attempt else { return }
        ended = true
        custody.reportExit(operationID: intent.attempt.operationID, cause: value.cause, recovery: value.recovery)
        guard value.recovery == .retire, let nonce = value.nonce, noticeAuthorized() else { return }
        let body = BoundedJSON.reencode(.object([("cause", .string(value.cause)),
            ("sessionNonce", .string(nonce)), ("v", .integer(1))]))
        // This best-effort notice is never a retirement command or proof.
        Task { [bank, noticeAuthorized] in
            _ = try? await bank.send(.abandon, body, current: noticeAuthorized)
        }
    }
}
