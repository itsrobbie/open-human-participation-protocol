import CryptoKit
import Foundation
import Network
import Security

/// A locally provisioned certificate for exactly one resource and purpose.
/// The server remains responsible for checking current principal grants.
@MainActor public final class PhoneTLS {
    public enum Purpose {
        case enrollment, review, producer, reader

        func permits(_ route: BankRoute) -> Bool {
            switch self {
            case .enrollment: return route == .start || route == .finish
            case .review: return route == .begin || route == .confirm || route == .abandon
            case .producer: return route == .decision
            case .reader: return route == .outcome
            }
        }
    }

    let origin, resource: String
    let scope: BankScope
    let purpose: Purpose
    let pin, clientPin: Data
    private let certificate: SecCertificate
    private let identity: SecIdentity
    private(set) var peer: PhonePeer?

    public init?(origin: String, anchor: Data, identity: SecIdentity?, clientPin: Data,
                 scope: BankScope, resource: String, purpose: Purpose) {
        var leaf: SecCertificate?
        guard BankIntentAdmission.isOrigin(origin), BankIntentAdmission.isID(resource),
              origin == (purpose == .producer ? scope.resolverOrigin : scope.bankOrigin),
              !anchor.isEmpty, anchor.count <= 16384,
              let cert = SecCertificateCreateWithData(nil, anchor as CFData),
              SecCertificateCopyData(cert) as Data == anchor,
              let identity, SecIdentityCopyCertificate(identity, &leaf) == errSecSuccess,
              let leaf, Data(SHA256.hash(data: SecCertificateCopyData(leaf) as Data)) == clientPin
        else { return nil }
        self.origin = origin
        self.scope = scope
        self.resource = resource
        self.purpose = purpose
        self.identity = identity
        self.certificate = cert
        self.clientPin = clientPin
        pin = Data(SHA256.hash(data: anchor))
    }

    func prepare(current: @escaping @MainActor () -> Bool) async throws {
        _ = try await perform(nil, current: current)
    }

    func send(_ route: BankRoute, _ body: Data = Data(),
              dispatch: @escaping @MainActor () -> Bool = { true },
              current: @escaping @MainActor () -> Bool) async throws -> BankHTTPReply {
        guard purpose.permits(route) else { throw PhoneWireError.refused }
        let call = try BankHTTPCall(route, id: resource, origin: origin, body: body)
        guard let result = try await perform(call, dispatch: dispatch, current: current) else { throw PhoneWireError.refused }
        return result
    }

    private func perform(_ call: BankHTTPCall?, dispatch: @escaping @MainActor () -> Bool = { true }, current: @escaping @MainActor () -> Bool) async throws -> BankHTTPReply? {
        guard current(), !Task.isCancelled else { throw PhoneWireError.interrupted }
        let exchange = TLSExchange()
        let reply = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                exchange.start(host: String(origin.dropFirst(8)), root: certificate, identity: identity,
                               call: call, dispatch: dispatch, current: current, continuation: continuation)
            }
        } onCancel: {
            Task { @MainActor in exchange.cancel() }
        }
        guard !Task.isCancelled, current(), let observed = exchange.peer else { throw PhoneWireError.interrupted }
        peer = observed
        return reply
    }
}

/// All completion paths run on the main queue. The handshake is fresh
/// per call. Application bytes are withheld until both TLS challenges
/// have completed and the owning ceremony reauthorizes actual dispatch.
@MainActor private final class TLSExchange {
    private var connection: NWConnection?
    private var verified = false
    private var challenged = false
    private var started = false
    private var response = Data()
    private var pending: CheckedContinuation<BankHTTPReply?, Error>?
    private(set) var peer: PhonePeer?

    func start(host: String, root: SecCertificate, identity: SecIdentity, call: BankHTTPCall?, dispatch: @escaping @MainActor () -> Bool,
               current: @escaping @MainActor () -> Bool, continuation: CheckedContinuation<BankHTTPReply?, Error>) {
        pending = continuation
        guard !Task.isCancelled, current(), let client = sec_identity_create(identity) else { cancel(); return }
        let tls = NWProtocolTLS.Options()
        let options = tls.securityProtocolOptions
        sec_protocol_options_set_min_tls_protocol_version(options, .TLSv13)
        sec_protocol_options_set_max_tls_protocol_version(options, .TLSv13)
        sec_protocol_options_set_tls_server_name(options, host)
        sec_protocol_options_set_tls_resumption_enabled(options, false)
        sec_protocol_options_set_peer_authentication_required(options, true)
        sec_protocol_options_add_tls_application_protocol(options, "http/1.1")
        sec_protocol_options_set_verify_block(options, { [weak self] _, ref, done in
            let trust = sec_trust_copy_ref(ref).takeRetainedValue()
            let trusted = SecTrustSetPolicies(trust, SecPolicyCreateSSL(true, host as CFString)) == errSecSuccess &&
                SecTrustSetAnchorCertificates(trust, [root] as CFArray) == errSecSuccess &&
                SecTrustSetAnchorCertificatesOnly(trust, true) == errSecSuccess &&
                SecTrustSetNetworkFetchAllowed(trust, false) == errSecSuccess &&
                SecTrustEvaluateWithError(trust, nil)
            MainActor.assumeIsolated {
                self?.verified = trusted
                done(trusted && self?.pending != nil && current())
            }
        }, .main)
        sec_protocol_options_set_challenge_block(options, { [weak self] _, done in
            MainActor.assumeIsolated {
                guard let self, self.pending != nil, !self.challenged, current() else { done(nil); return }
                self.challenged = true
                done(client)
            }
        }, .main)
        let socket = NWConnection(host: NWEndpoint.Host(host), port: .https,
                                  using: NWParameters(tls: tls, tcp: NWProtocolTCP.Options()))
        connection = socket
        socket.stateUpdateHandler = { [weak self, weak socket] state in
            MainActor.assumeIsolated {
                guard let self, let socket, self.pending != nil else { return }
                switch state {
                case .ready:
                    guard !self.started, self.challenged, self.verified,
                          let metadata = socket.metadata(definition: NWProtocolTLS.definition) as? NWProtocolTLS.Metadata,
                          sec_protocol_metadata_get_negotiated_tls_protocol_version(metadata.securityProtocolMetadata) == .TLSv13,
                          !sec_protocol_metadata_get_early_data_accepted(metadata.securityProtocolMetadata),
                          current() else { self.cancel(); return }
                    self.started = true
                    self.peer = PhonePeer(authority: host, verifiedDNS: host,
                        anchor: Data(SHA256.hash(data: SecCertificateCopyData(root) as Data)),
                        tlsVersion: 0x0304, earlyData: false, redirected: false)
                    guard let call else { self.finish(.success(nil)); return }
                    guard dispatch() else { self.cancel(); return }
                    socket.send(content: call.bytes, completion: .contentProcessed { [weak self] error in
                        MainActor.assumeIsolated {
                            guard error == nil else { self?.cancel(); return }
                            self?.receive(call)
                        }
                    })
                case .failed, .waiting, .cancelled: self.cancel()
                default: break
                }
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 15) { [weak self] in self?.finish(.failure(PhoneWireError.timeout)) }
        socket.start(queue: .main)
    }

    private func receive(_ call: BankHTTPCall) {
        connection?.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [weak self] data, _, eof, error in
            MainActor.assumeIsolated {
                guard let self, self.pending != nil else { return }
                guard error == nil, let data, !data.isEmpty else { self.cancel(); return }
                self.response.append(data)
                do {
                    if let reply = try call.read(self.response) { self.finish(.success(reply)) }
                    else if eof { self.cancel() }
                    else { self.receive(call) }
                } catch { self.finish(.failure(error)) }
            }
        }
    }

    func cancel() { finish(.failure(PhoneWireError.interrupted)) }

    private func finish(_ result: Result<BankHTTPReply?, Error>) {
        guard let continuation = pending else { return }
        pending = nil
        connection?.stateUpdateHandler = nil
        connection?.cancel()
        connection = nil
        continuation.resume(with: result)
    }
}
