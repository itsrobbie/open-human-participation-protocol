import CryptoKit
import Foundation

enum PhoneWireError: Error { case refused, interrupted, timeout }

public enum BankRoute: String, Sendable {
    case start, finish, begin, confirm, abandon, outcome, decision

    func path(_ id: String) -> String {
        let prefix = "/ohpp-strict/payment/v1/"
        switch self {
        case .start, .finish: return prefix + "enrollments/" + id + "/" + rawValue
        case .begin, .confirm: return prefix + "attempts/" + id + "/review/" + rawValue
        case .abandon: return prefix + "attempts/" + id + "/abandon"
        case .outcome: return prefix + "operations/" + id
        case .decision: return prefix + "requests/" + id + "/decision"
        }
    }
}

struct BankHTTPReply {
    let body: BoundedJSON.Value
    let bytes: Data

    func token(_ key: String) throws -> Data {
        guard body.fields?.count == 2, let token = body.stringField(key),
              (1...24576).contains(token.utf8.count), token.utf8.allSatisfy({ (33...126).contains($0) })
        else { throw PhoneWireError.refused }
        return Data(token.utf8)
    }
}

private func b64url(_ data: Data) -> String {
    data.base64EncodedString().replacingOccurrences(of: "+", with: "-")
        .replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
}

/// A single origin-form request per connection. Route, method, identity
/// and scope come from provisioning, never a received URL.
struct BankHTTPCall: Sendable {
    let route: BankRoute
    let host, id: String
    let bytes, body: Data
    var limit: Int { route == .decision ? 384 * 1024 : 32 * 1024 }

    init(_ route: BankRoute, id: String, origin: String, body: Data = Data()) throws {
        let get = route == .start || route == .outcome
        guard BankIntentAdmission.isOrigin(origin), BankIntentAdmission.isID(id), get == body.isEmpty,
              body.count <= (route == .decision ? 384 * 1024 : route == .finish ? 96 * 1024 : 1024)
        else { throw PhoneWireError.refused }
        self.route = route
        self.id = id
        self.body = body
        host = String(origin.dropFirst(8))
        var headers = [(get ? "GET " : "POST ") + route.path(id) + " HTTP/1.1", "Host: " + host,
                       "Accept: application/json", "Connection: close"]
        if !get { headers += ["Content-Type: application/json", "Content-Length: \(body.count)"] }
        bytes = Data((headers.joined(separator: "\r\n") + "\r\n\r\n").utf8) + body
    }

    /// nil needs more bytes. EOF before a complete reply is always failure.
    func read(_ data: Data) throws -> BankHTTPReply? {
        guard data.count <= limit + 8192 else { throw PhoneWireError.refused }
        guard let end = data.range(of: Data("\r\n\r\n".utf8)) else {
            guard data.count <= 8192 else { throw PhoneWireError.refused }
            return nil
        }
        guard data.distance(from: data.startIndex, to: end.upperBound) <= 8192,
              let text = String(data: data[..<end.lowerBound], encoding: .ascii) else { throw PhoneWireError.refused }
        let lines = text.components(separatedBy: "\r\n")
        guard lines.first == "HTTP/1.1 200 OK", lines.count <= 64 else { throw PhoneWireError.refused }
        var fields = [String: String]()
        for line in lines.dropFirst() {
            guard line.utf8.allSatisfy({ (32...126).contains($0) }), let colon = line.firstIndex(of: ":"),
                  colon != line.startIndex else { throw PhoneWireError.refused }
            let key = line[..<colon].lowercased()
            guard key.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "-" }), fields[key] == nil,
                  !["transfer-encoding", "content-encoding", "location", "trailer", "upgrade"].contains(key)
            else { throw PhoneWireError.refused }
            fields[key] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        guard fields["content-type"] == "application/json", fields["cache-control"] == "no-store",
              let size = fields["content-length"], let count = Int(size), String(count) == size,
              (1...limit).contains(count) else { throw PhoneWireError.refused }
        let body = data[end.upperBound...]
        guard body.count >= count else { return nil }
        guard body.count == count, let json = BoundedJSON.parse(Data(body)),
              BoundedJSON.reencode(json) == body, json.integerField("v") == 1 else { throw PhoneWireError.refused }
        return BankHTTPReply(body: json, bytes: Data(body))
    }
}

extension PhoneEvidence {
    /// Producer input only. The separately authenticated Resolver must
    /// return a checked Receipt before a complete Evidence object can exist.
    public func preReceipt() throws -> Data { try encode(export: true) }

    func encode(export: Bool) throws -> Data {
        guard (1...8192).contains(assertion.count) else { throw PhoneWireError.refused }
        func token(_ original: Data) throws -> BoundedJSON.Value {
            guard (1...24576).contains(original.count), let value = String(data: original, encoding: .ascii),
                  original.allSatisfy({ (33...126).contains($0) }) else { throw PhoneWireError.refused }
            return .string(value)
        }
        let digest = BankIntentAdmission.commitmentShared(domain: "ohpp.pc1.apple.pay-assertion", original: assertion)
        let slot = BoundedJSON.Value.object([("digest", .string(digest)),
            ("format", .string("apple-app-attest-assertion-cbor-1")),
            ("id", .string("app-assertion")), ("length", .integer(Int64(assertion.count)))])
        let manifest = BoundedJSON.Value.object([("method", .string("ohpp.apple.app-attest")),
            ("methodVersion", .integer(1)), ("slots", .array([slot]))])
        var fields: [(String, BoundedJSON.Value)] = []
        if export { fields.append(("begin", try token(begin))) }
        fields.append(("decision", try token(decision)))
        if export { fields.append(("intent", try token(intent))) }
        fields += [("manifest", manifest), ("proofs", .array([.string(b64url(assertion))])),
                   ("review", try token(confirm)), ("v", .integer(1))]
        return BoundedJSON.reencode(.object(fields))
    }
}
