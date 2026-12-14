import CryptoKit
import Foundation
import JavaScriptCore

/// Shared bounded compact/JCS machinery for Bank Intent and
/// ReviewAdmission admission. Extracted verbatim (only visibility
/// widened from private to internal) from the QA-passed Intent slice
/// so both verifiers use one parser core; no behaviour change.
/// Private bounded JSON reader for the frozen v1 subset (objects, arrays,
/// strings, unsigned safe integers only). Enforces depth/array/duplicate
/// bounds during the scan and re-encodes canonically for byte comparison.
enum BoundedJSON {
    indirect enum Value {
        case object([(String, Value)])
        case array([Value])
        case string(String)
        case integer(Int64)
    }

    static func parse(_ data: Data) -> Value? {
        let bytes = [UInt8](data)
        var parser = Parser(bytes: bytes)
        guard let value = parser.parseValue(depth: 1), parser.atEnd else { return nil }
        return value
    }

    static func reencode(_ value: Value) -> Data {
        var out: [UInt8] = []
        write(value, into: &out)
        return Data(out)
    }

    private static func write(_ v: Value, into out: inout [UInt8]) {
        switch v {
        case .integer(let n): out.append(contentsOf: Array(String(n).utf8))
        case .string(let s): writeString(s, into: &out)
        case .array(let items):
            out.append(0x5B)
            for (i, item) in items.enumerated() { if i > 0 { out.append(0x2C) }; write(item, into: &out) }
            out.append(0x5D)
        case .object(let fields):
            out.append(0x7B)
            for (i, f) in fields.enumerated() {
                if i > 0 { out.append(0x2C) }
                writeString(f.0, into: &out); out.append(0x3A); write(f.1, into: &out)
            }
            out.append(0x7D)
        }
    }

    static func writeString(_ s: String, into out: inout [UInt8]) {
        out.append(0x22)
        for scalar in s.unicodeScalars {
            switch scalar.value {
            case 0x22: out.append(contentsOf: Array("\\\"".utf8))
            case 0x5C: out.append(contentsOf: Array("\\\\".utf8))
            case 0x08: out.append(contentsOf: Array("\\b".utf8))
            case 0x0C: out.append(contentsOf: Array("\\f".utf8))
            case 0x0A: out.append(contentsOf: Array("\\n".utf8))
            case 0x0D: out.append(contentsOf: Array("\\r".utf8))
            case 0x09: out.append(contentsOf: Array("\\t".utf8))
            case 0x00..<0x20:
                out.append(contentsOf: Array(String(format: "\\u%04x", scalar.value).utf8))
            default:
                out.append(contentsOf: Array(String(scalar).utf8))
            }
        }
        out.append(0x22)
    }

    private struct Parser {
        let bytes: [UInt8]
        var pos = 0
        var atEnd: Bool { pos == bytes.count }
        func peek() -> UInt8? { pos < bytes.count ? bytes[pos] : nil }

        mutating func parseValue(depth: Int) -> Value? {
            guard depth <= 16, let b = peek() else { return nil }
            if b == 0x7B { return parseObject(depth: depth) }
            if b == 0x5B { return parseArray(depth: depth) }
            if b == 0x22 { return parseString().map(Value.string) }
            if b >= 0x30 && b <= 0x39 { return parseInteger().map(Value.integer) }
            return nil
        }

        mutating func parseObject(depth: Int) -> Value? {
            pos += 1
            var fields: [(String, Value)] = []
            var seen = Set<String>()
            if peek() == 0x7D { pos += 1; return .object(fields) }
            while true {
                guard peek() == 0x22, let name = parseString(), seen.insert(name).inserted else { return nil }
                guard peek() == 0x3A else { return nil }; pos += 1
                guard let value = parseValue(depth: depth + 1) else { return nil }
                fields.append((name, value))
                if peek() == 0x7D { pos += 1; break }
                guard peek() == 0x2C else { return nil }; pos += 1
            }
            fields.sort { $0.0 < $1.0 }
            return .object(fields)
        }

        mutating func parseArray(depth: Int) -> Value? {
            pos += 1
            var items: [Value] = []
            if peek() == 0x5D { pos += 1; return .array(items) }
            while true {
                guard items.count < 16, let item = parseValue(depth: depth + 1) else { return nil }
                items.append(item)
                if peek() == 0x5D { pos += 1; break }
                guard peek() == 0x2C else { return nil }; pos += 1
            }
            return .array(items)
        }

        mutating func parseInteger() -> Int64? {
            guard let first = peek(), first >= 0x30, first <= 0x39 else { return nil }
            var value: Int64 = 0
            if first == 0x30 {
                pos += 1
                if let n = peek(), n >= 0x30, n <= 0x39 { return nil }
                return 0
            }
            while let b = peek(), b >= 0x30, b <= 0x39 {
                let digit = Int64(b - 0x30)
                if value > (9007199254740991 - digit) / 10 { return nil }
                value = value * 10 + digit
                pos += 1
            }
            return value
        }

        mutating func parseString() -> String? {
            guard peek() == 0x22 else { return nil }
            pos += 1
            var out = ""
            while pos < bytes.count {
                let b = bytes[pos]; pos += 1
                if b == 0x22 { return out }
                if b == 0x5C {
                    guard pos < bytes.count else { return nil }
                    let e = bytes[pos]; pos += 1
                    switch e {
                    case 0x22: out.append("\"")
                    case 0x5C: out.append("\\")
                    case 0x2F: out.append("/")
                    case 0x62: out.append("\u{08}")
                    case 0x66: out.append("\u{0C}")
                    case 0x6E: out.append("\n")
                    case 0x72: out.append("\r")
                    case 0x74: out.append("\t")
                    case 0x75:
                        guard let unit = parseHex4() else { return nil }
                        if unit >= 0xD800 && unit <= 0xDBFF {
                            guard pos + 1 < bytes.count, bytes[pos] == 0x5C, bytes[pos + 1] == 0x75 else { return nil }
                            pos += 2
                            guard let low = parseHex4(), low >= 0xDC00, low <= 0xDFFF else { return nil }
                            let scalar = 0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00)
                            guard let s = UnicodeScalar(scalar) else { return nil }
                            out.append(Character(s))
                        } else if unit >= 0xDC00 && unit <= 0xDFFF { return nil }
                        else {
                            guard let s = UnicodeScalar(unit) else { return nil }
                            out.append(Character(s))
                        }
                    default: return nil
                    }
                } else if b < 0x20 { return nil }
                else if b < 0x80 { out.append(Character(UnicodeScalar(b))) }
                else {
                    // One strict UTF-8 scalar.
                    let start = pos - 1
                    let lead = b
                    let extra: Int
                    if lead >= 0xC2 && lead <= 0xDF { extra = 1 }
                    else if lead >= 0xE0 && lead <= 0xEF { extra = 2 }
                    else if lead >= 0xF0 && lead <= 0xF4 { extra = 3 }
                    else { return nil }
                    guard start + extra < bytes.count else { return nil }
                    var scalar = Int(lead & (extra == 1 ? 0x1F : extra == 2 ? 0x0F : 0x07))
                    for k in 1...extra {
                        let c = bytes[start + k]
                        guard c >= 0x80 && c <= 0xBF else { return nil }
                        scalar = (scalar << 6) | Int(c & 0x3F)
                    }
                    let minScalar = extra == 1 ? 0x80 : extra == 2 ? 0x800 : 0x10000
                    guard scalar >= minScalar, scalar <= 0x10FFFF, !(scalar >= 0xD800 && scalar <= 0xDFFF),
                          let s = UnicodeScalar(scalar) else { return nil }
                    out.append(Character(s))
                    pos = start + extra + 1
                }
            }
            return nil
        }

        mutating func parseHex4() -> UInt32? {
            guard pos + 4 <= bytes.count else { return nil }
            var v: UInt32 = 0
            for _ in 0..<4 {
                let c = bytes[pos]; pos += 1
                let d: UInt32
                switch c {
                case 0x30...0x39: d = UInt32(c - 0x30)
                case 0x61...0x66: d = UInt32(c - 0x61 + 10)
                case 0x41...0x46: d = UInt32(c - 0x41 + 10)
                default: return nil
                }
                v = v * 16 + d
            }
            return v
        }
    }
}

extension BoundedJSON.Value {
    var fields: [(String, BoundedJSON.Value)]? {
        if case .object(let f) = self { return f }
        return nil
    }
    func stringField(_ key: String) -> String? {
        if case .object(let f) = self, let hit = f.first(where: { $0.0 == key }), case .string(let s) = hit.1 { return s }
        return nil
    }
    func integerField(_ key: String) -> Int64? {
        if case .object(let f) = self, let hit = f.first(where: { $0.0 == key }), case .integer(let n) = hit.1 { return n }
        return nil
    }
    func objectField(_ key: String) -> BoundedJSON.Value? {
        if case .object(let f) = self, let hit = f.first(where: { $0.0 == key }), case .object = hit.1 { return hit.1 }
        return nil
    }
}


extension BankIntentResult: Equatable {
    public static func == (lhs: BankIntentResult, rhs: BankIntentResult) -> Bool {
        switch (lhs, rhs) {
        case (.admitted(let a), .admitted(let b)):
            return a.original == b.original && a.intentCommitment == b.intentCommitment && a.scope == b.scope && a.attempt == b.attempt && a.selection == b.selection && a.terms == b.terms && a.displayFields == b.displayFields
        case (.refused(let a), .refused(let b)): return a == b
        case (.unsupported(let a), .unsupported(let b)): return a == b
        default: return false
        }
    }
}

/// Bounded general canonical JSON used only for common version framing.
/// Supports objects/arrays/strings/booleans/null and canonical numbers
/// (RFC 8785 serialization) with duplicate detection; no v1 semantics.
enum GeneralJSON {
    indirect enum Value {
        case object([([UInt16], Value)])
        case array([Value])
        case string(String)
        case bool(Bool)
        case null
        case number(String) // canonical RFC 8785 number text
    }
    static func parse(_ data: Data) -> Value? {
        var parser = Parser(bytes: [UInt8](data))
        guard let v = parser.parseValue(depth: 1), parser.atEnd else { return nil }
        return v
    }
    static func reencode(_ v: Value) -> Data {
        var out: [UInt8] = []
        write(v, into: &out)
        return Data(out)
    }
    private static func write(_ v: Value, into out: inout [UInt8]) {
        switch v {
        case .bool(let b): out.append(contentsOf: Array((b ? "true" : "false").utf8))
        case .null: out.append(contentsOf: Array("null".utf8))
        case .number(let n): out.append(contentsOf: Array(n.utf8))
        case .string(let str): BoundedJSON.writeString(str, into: &out)
        case .array(let items):
            out.append(0x5B)
            for (i, item) in items.enumerated() { if i > 0 { out.append(0x2C) }; write(item, into: &out) }
            out.append(0x5D)
        case .object(let fields):
            out.append(0x7B)
            for (i, f) in fields.enumerated() {
                if i > 0 { out.append(0x2C) }
                // Names re-encoded from their UTF-16 units via String(decoding:as:).
                BoundedJSON.writeString(String(decoding: f.0, as: UTF16.self), into: &out); out.append(0x3A); write(f.1, into: &out)
            }
            out.append(0x7D)
        }
    }
    // RFC 8785 numbers use ECMAScript Number::toString. The Parser below
    // owns exactly one fresh, lazily created JSContext per parse, reused
    // for every number in that parse (never a global context and never
    // one context per number). Conversion uses only typed
    // JSValue(double:in:) + toString(): no evaluateScript, no bridge
    // objects and no untrusted source ever enters the context.

    private struct Parser {
        let bytes: [UInt8]
        var pos = 0
        // One fresh JSContext per parse, created lazily on the first
        // number and reused for the rest of that parse only.
        var numberContext: JSContext?
        var numberContextTried = false
        mutating func canonicalNumber(_ n: Double) -> String? {
            guard n.isFinite else { return nil }
            if !numberContextTried {
                numberContextTried = true
                numberContext = JSContext()
            }
            guard let ctx = numberContext, let value = JSValue(double: n, in: ctx) else { return nil }
            return value.toString()
        }
        var atEnd: Bool { pos == bytes.count }
        func peek() -> UInt8? { pos < bytes.count ? bytes[pos] : nil }
        mutating func parseValue(depth: Int) -> Value? {
            guard depth <= 16, let b = peek() else { return nil }
            if b == 0x7B { return parseObject(depth: depth) }
            if b == 0x5B { return parseArray(depth: depth) }
            if b == 0x22 { return parseString().map(Value.string) }
            if b == 0x74 { return consume("true") ? .bool(true) : nil }
            if b == 0x66 { return consume("false") ? .bool(false) : nil }
            if b == 0x6E { return consume("null") ? .null : nil }
            if b == 0x2D || (b >= 0x30 && b <= 0x39) { return parseNumber().map(Value.number) }
            return nil
        }
        mutating func consume(_ lit: String) -> Bool {
            let bs = Array(lit.utf8)
            guard pos + bs.count <= bytes.count, Array(bytes[pos..<(pos + bs.count)]) == bs else { return false }
            pos += bs.count; return true
        }
        mutating func parseObject(depth: Int) -> Value? {
            pos += 1
            var fields: [([UInt16], Value)] = []
            var seen = Set<[UInt16]>()
            if peek() == 0x7D { pos += 1; return .object(fields) }
            while true {
                guard peek() == 0x22, let nameString = parseString() else { return nil }
                let name = Array(nameString.utf16)
                guard seen.insert(name).inserted else { return nil }
                guard peek() == 0x3A else { return nil }; pos += 1
                guard let v = parseValue(depth: depth + 1) else { return nil }
                fields.append((name, v))
                if peek() == 0x7D { pos += 1; break }
                guard peek() == 0x2C else { return nil }; pos += 1
            }
            fields.sort { $0.0.lexicographicallyPrecedes($1.0) }
            return .object(fields)
        }
        mutating func parseArray(depth: Int) -> Value? {
            pos += 1
            var items: [Value] = []
            if peek() == 0x5D { pos += 1; return .array(items) }
            while true {
                guard items.count < 16, let item = parseValue(depth: depth + 1) else { return nil }
                items.append(item)
                if peek() == 0x5D { pos += 1; break }
                guard peek() == 0x2C else { return nil }; pos += 1
            }
            return .array(items)
        }
        mutating func parseNumber() -> String? {
            let start = pos
            if peek() == 0x2D { pos += 1 }
            guard let first = peek(), first >= 0x30, first <= 0x39 else { return nil }
            if first == 0x30 { pos += 1 } else { while let c = peek(), c >= 0x30, c <= 0x39 { pos += 1 } }
            if peek() == 0x2E {
                pos += 1
                guard let d = peek(), d >= 0x30, d <= 0x39 else { return nil }
                while let c = peek(), c >= 0x30, c <= 0x39 { pos += 1 }
            }
            if let c = peek(), c == 0x65 || c == 0x45 {
                pos += 1
                if let s = peek(), s == 0x2B || s == 0x2D { pos += 1 }
                guard let d = peek(), d >= 0x30, d <= 0x39 else { return nil }
                while let c2 = peek(), c2 >= 0x30, c2 <= 0x39 { pos += 1 }
            }
            guard let text = String(bytes: bytes[start..<pos], encoding: .utf8),
                  let number = Double(text), number.isFinite else { return nil }
            // RFC 8785 canonical number text (ECMAScript Number::toString
            // via this parse's single lazy JSContext) must match exactly.
            guard let canon = canonicalNumber(number) else { return nil }
            return canon == text ? text : nil
        }
        mutating func parseString() -> String? {
            // Reuse strict scalar rules via a minimal scan (escapes + UTF-8).
            guard peek() == 0x22 else { return nil }
            pos += 1
            var out = ""
            while pos < bytes.count {
                let b = bytes[pos]; pos += 1
                if b == 0x22 { return out }
                if b == 0x5C {
                    guard pos < bytes.count else { return nil }
                    let e = bytes[pos]; pos += 1
                    switch e {
                    case 0x22: out.append("\"")
                    case 0x5C: out.append("\\")
                    case 0x2F: out.append("/")
                    case 0x62: out.append("\u{08}")
                    case 0x66: out.append("\u{0C}")
                    case 0x6E: out.append("\n")
                    case 0x72: out.append("\r")
                    case 0x74: out.append("\t")
                    case 0x75:
                        guard let unit = parseHex4() else { return nil }
                        if unit >= 0xD800 && unit <= 0xDBFF {
                            guard pos + 1 < bytes.count, bytes[pos] == 0x5C, bytes[pos + 1] == 0x75 else { return nil }
                            pos += 2
                            guard let low = parseHex4(), low >= 0xDC00, low <= 0xDFFF else { return nil }
                            let scalar = 0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00)
                            guard let sc = UnicodeScalar(scalar) else { return nil }
                            out.append(Character(sc))
                        } else if unit >= 0xDC00 && unit <= 0xDFFF { return nil }
                        else { guard let sc = UnicodeScalar(unit) else { return nil }; out.append(Character(sc)) }
                    default: return nil
                    }
                } else if b < 0x20 { return nil }
                else if b < 0x80 { out.append(Character(UnicodeScalar(b))) }
                else {
                    let start = pos - 1
                    let lead = b
                    let extra: Int
                    if lead >= 0xC2 && lead <= 0xDF { extra = 1 }
                    else if lead >= 0xE0 && lead <= 0xEF { extra = 2 }
                    else if lead >= 0xF0 && lead <= 0xF4 { extra = 3 }
                    else { return nil }
                    guard start + extra < bytes.count else { return nil }
                    var scalar = Int(lead & (extra == 1 ? 0x1F : extra == 2 ? 0x0F : 0x07))
                    for k in 1...extra {
                        let c = bytes[start + k]
                        guard c >= 0x80 && c <= 0xBF else { return nil }
                        scalar = (scalar << 6) | Int(c & 0x3F)
                    }
                    let minScalar = extra == 1 ? 0x80 : extra == 2 ? 0x800 : 0x10000
                    guard scalar >= minScalar, scalar <= 0x10FFFF, !(scalar >= 0xD800 && scalar <= 0xDFFF),
                          let sc = UnicodeScalar(scalar) else { return nil }
                    out.append(Character(sc))
                    pos = start + extra + 1
                }
            }
            return nil
        }
        mutating func parseHex4() -> UInt32? {
            guard pos + 4 <= bytes.count else { return nil }
            var v: UInt32 = 0
            for _ in 0..<4 {
                let c = bytes[pos]; pos += 1
                let d: UInt32
                switch c {
                case 0x30...0x39: d = UInt32(c - 0x30)
                case 0x61...0x66: d = UInt32(c - 0x61 + 10)
                case 0x41...0x46: d = UInt32(c - 0x41 + 10)
                default: return nil
                }
                v = v * 16 + d
            }
            return v
        }
    }
}

extension GeneralJSON.Value {
    var fields: [([UInt16], GeneralJSON.Value)]? {
        if case .object(let f) = self { return f }
        return nil
    }
    func stringField(_ key: String) -> String? {
        let keyUnits = Array(key.utf16)
        if case .object(let f) = self, let hit = f.first(where: { $0.0 == keyUnits }), case .string(let s) = hit.1 { return s }
        return nil
    }
    var positiveVersion: Int64? {
        guard case .object(let f) = self, let hit = f.first(where: { $0.0 == Array("v".utf16) }), case .number(let n) = hit.1,
              let v = Int64(n), v >= 1, v <= 9007199254740991, String(v) == n else { return nil }
        return v
    }
}
