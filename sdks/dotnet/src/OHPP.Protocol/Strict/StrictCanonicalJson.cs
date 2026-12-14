using System.Text;
using System.Text.Json;

namespace OHPP.Protocol.Strict;

/// <summary>
/// Accepted strict intake. Holds exactly one owned snapshot of the capped
/// original bytes; the snapshot is validated and retained from that single
/// copy, so caller-buffer mutation cannot desynchronize the checked bytes
/// from the retained original. No parsed tree is exposed (no consumer yet).
/// </summary>
public sealed class StrictCanonicalJsonIntake
{
    private readonly byte[] _owned;

    internal StrictCanonicalJsonIntake(byte[] ownedSnapshot) => _owned = ownedSnapshot;

    /// <summary>Read-only view over the private owned snapshot bytes.</summary>
    public ReadOnlySpan<byte> Original => _owned.AsSpan();

    /// <summary>An explicit detached copy; mutating it cannot affect the snapshot.</summary>
    public byte[] DetachedCopy() => _owned.ToArray();

}

/// <summary>
/// Bounded canonical original JSON intake for ST-04. Structural scanning
/// uses Utf8JsonReader over one capped owned snapshot; explicit checks
/// enforce the bounds (body 262144, depth 12, 32 members, 64 elements,
/// 4096 raw name-content bytes before decoding, 175000 decoded string
/// bytes, integer-only lexemes capped at 9007199254740991), strict scalar
/// text (lowercase-required control escapes, literal supplementary
/// scalars, no lone surrogates, no raw controls or invalid UTF-8), and
/// finally explicit JCS canonical comparison. Literals true/false/null
/// pass this generic boundary; closed route validation stays separate.
/// </summary>
public static class StrictCanonicalJson
{
    public const int MaxBodyBytes = 262144;
    public const int MaxDepth = 12;
    public const int MaxMembersPerObject = 32;
    public const int MaxArrayElements = 64;
    public const int MaxPropertyNameBytes = 4096;
    public const int MaxStringBytes = 175000;
    public const long MaxInteger = 9007199254740991L;

    public static bool TryIntake(ReadOnlySpan<byte> bytes, out StrictCanonicalJsonIntake? intake)
    {
        intake = null;
        if (bytes.Length == 0 || bytes.Length > MaxBodyBytes) return false;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return false;
        if (bytes[^1] == (byte)'\n') return false;
        var owned = bytes.ToArray();
        if (!ValidateStructure(owned)) return false;
        if (!CanonicalEquals(owned)) return false;
        intake = new StrictCanonicalJsonIntake(owned);
        return true;
    }

    private sealed class Frame
    {
        public bool IsObject;
        public int Children;
        public string? LastName;
    }

    private static bool ValidateStructure(byte[] owned)
    {
        var reader = new Utf8JsonReader(owned.AsSpan(), new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
        });
        try
        {
            var stack = new Stack<Frame>();
            var sawAny = false;
            var completedRoot = false;
            while (reader.Read())
            {
                sawAny = true;
                if (completedRoot) return false;
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        if (stack.Count + 1 > MaxDepth) return false;
                        if (!CountChild(stack)) return false;
                        stack.Push(new Frame { IsObject = true });
                        break;
                    case JsonTokenType.EndObject:
                        if (stack.Count == 0 || !stack.Peek().IsObject) return false;
                        stack.Pop();
                        if (stack.Count == 0) completedRoot = true;
                        break;
                    case JsonTokenType.StartArray:
                        if (stack.Count + 1 > MaxDepth) return false;
                        if (!CountChild(stack)) return false;
                        stack.Push(new Frame { IsObject = false });
                        break;
                    case JsonTokenType.EndArray:
                        if (stack.Count == 0 || stack.Peek().IsObject) return false;
                        stack.Pop();
                        if (stack.Count == 0) completedRoot = true;
                        break;
                    case JsonTokenType.PropertyName:
                        if (stack.Count == 0 || !stack.Peek().IsObject) return false;
                        // ValueSpan excludes the delimiting quotes, so its
                        // length is exactly the raw name content size.
                        var rawContent = reader.ValueSpan.Length;
                        if (rawContent > MaxPropertyNameBytes) return false;
                        if (!DecodedWithinLimit(reader)) return false;
                        var name = reader.GetString();
                        if (name is null) return false;
                        if (Encoding.UTF8.GetByteCount(name) > MaxStringBytes) return false;
                        if (!ScalarsValid(name)) return false;
                        var frame = stack.Peek();
                        if (frame.LastName is not null && string.CompareOrdinal(frame.LastName, name) >= 0) return false;
                        frame.LastName = name;
                        frame.Children++;
                        if (frame.Children > MaxMembersPerObject) return false;
                        break;
                    case JsonTokenType.String:
                        if (!CountChild(stack)) return false;
                        if (!DecodedWithinLimit(reader)) return false;
                        var s = reader.GetString();
                        if (s is null || Encoding.UTF8.GetByteCount(s) > MaxStringBytes) return false;
                        if (!ScalarsValid(s)) return false;
                        if (stack.Count == 0) completedRoot = true;
                        break;
                    case JsonTokenType.Number:
                        if (!CountChild(stack)) return false;
                        if (!IntegerLexemeOk(reader)) return false;
                        if (stack.Count == 0) completedRoot = true;
                        break;
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                        if (!CountChild(stack)) return false;
                        if (stack.Count == 0) completedRoot = true;
                        break;
                    default:
                        return false;
                }
            }
            return sawAny && completedRoot && stack.Count == 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    // One guarded increment applied before every value (including
    // container starts, before descending): a value inside an array
    // counts against that array's element limit immediately.
    private static bool CountChild(Stack<Frame> stack)
    {
        if (stack.Count == 0 || stack.Peek().IsObject) return true;
        stack.Peek().Children++;
        return stack.Peek().Children <= MaxArrayElements;
    }


    // Decoded UTF-8 length budget checked before materializing a string:
    // unescaped raw length directly; escaped tokens use a bounded scan
    // that counts decoded bytes without unescaping the whole string.
    // A cheap upper bound on decoded length is the raw length itself
    // (escapes never expand beyond their raw form except \uXXXX surrogate
    // pairs, handled explicitly), so over-limit raw always fails fast and
    // admissible escaped text is measured exactly by the bounded scan.
    private static bool DecodedWithinLimit(Utf8JsonReader reader)
    {
        var raw = reader.ValueSpan;
        if (!ContainsEscape(raw)) return raw.Length <= MaxStringBytes;
        return EscapedDecodedLength(raw) is int len && len <= MaxStringBytes;
    }

    private static bool ContainsEscape(ReadOnlySpan<byte> raw)
    {
        foreach (var b in raw) if (b == (byte)'\\') return true;
        return false;
    }

    // Bounded decoded byte count for an escaped JSON string token span
    // (quotes already excluded by ValueSpan). Returns null on malformed
    // escapes; the reader has already validated the token, so this only
    // measures. Surrogate pairs count as their 4-byte UTF-8 scalar once.
    private static int? EscapedDecodedLength(ReadOnlySpan<byte> raw)
    {
        var total = 0;
        var i = 0;
        while (i < raw.Length)
        {
            var b = raw[i++];
            if (b == (byte)'\\')
            {
                if (i >= raw.Length) return null;
                var e = raw[i++];
                switch (e)
                {
                    case (byte)'"': case (byte)'\\': case (byte)'/':
                    case (byte)'b': case (byte)'f': case (byte)'n':
                    case (byte)'r': case (byte)'t':
                        total += 1;
                        break;
                    case (byte)'u':
                        if (i + 4 > raw.Length) return null;
                        if (!TryHex4(raw.Slice(i, 4), out var unit)) return null;
                        i += 4;
                        if (char.IsHighSurrogate((char)unit))
                        {
                            if (i + 6 > raw.Length || raw[i] != (byte)'\\' || raw[i + 1] != (byte)'u') return null;
                            if (!TryHex4(raw.Slice(i + 2, 4), out var low) || !char.IsLowSurrogate((char)low)) return null;
                            i += 6;
                            total += 4;
                        }
                        else if (char.IsLowSurrogate((char)unit)) return null;
                        else total += unit < 0x80 ? 1 : unit < 0x800 ? 2 : 3;
                        break;
                    default: return null;
                }
            }
            else if (b < 0x80) total += 1;
            else
            {
                // Count one UTF-8 scalar by lead byte; reader validated it.
                var extra = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : 1;
                if (i + extra > raw.Length) return null;
                total += extra + 1;
                i += extra;
            }
            if (total > MaxStringBytes) return total;
        }
        return total;
    }

    private static bool TryHex4(ReadOnlySpan<byte> h, out int value)
    {
        value = 0;
        foreach (var c in h)
        {
            var d = c switch
            {
                >= (byte)'0' and <= (byte)'9' => c - (byte)'0',
                >= (byte)'a' and <= (byte)'f' => c - (byte)'a' + 10,
                >= (byte)'A' and <= (byte)'F' => c - (byte)'A' + 10,
                _ => (byte)255,
            };
            if (d == 255) return false;
            value = value * 16 + d;
        }
        return true;
    }

    private static bool ScalarsValid(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    private static bool IntegerLexemeOk(Utf8JsonReader reader)
    {
        var raw = reader.ValueSpan;
        if (raw.Length == 0) return false;
        if (raw.Length > 1 && raw[0] == (byte)'0') return false;
        long result = 0;
        foreach (var b in raw)
        {
            if (b < (byte)'0' || b > (byte)'9') return false;
            var digit = b - (byte)'0';
            if (result > (MaxInteger - digit) / 10) return false;
            result = result * 10 + digit;
        }
        return true;
    }

    private static bool CanonicalEquals(byte[] owned)
    {
        var reader = new Utf8JsonReader(owned.AsSpan(), new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
        });
        using var ms = new MemoryStream(owned.Length);
        var stack = new Stack<Frame>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        BeforeValue(ms, stack);
                        ms.WriteByte((byte)'{');
                        stack.Push(new Frame { IsObject = true });
                        break;
                    case JsonTokenType.EndObject:
                        stack.Pop();
                        ms.WriteByte((byte)'}');
                        break;
                    case JsonTokenType.StartArray:
                        BeforeValue(ms, stack);
                        ms.WriteByte((byte)'[');
                        stack.Push(new Frame { IsObject = false });
                        break;
                    case JsonTokenType.EndArray:
                        stack.Pop();
                        ms.WriteByte((byte)']');
                        break;
                    case JsonTokenType.PropertyName:
                        if (stack.Peek().Children > 0) ms.WriteByte((byte)',');
                        stack.Peek().Children++;
                        WriteString(ms, reader.GetString()!);
                        ms.WriteByte((byte)':');
                        break;
                    case JsonTokenType.String:
                        BeforeValue(ms, stack);
                        WriteString(ms, reader.GetString()!);
                        break;
                    case JsonTokenType.Number:
                        BeforeValue(ms, stack);
                        ms.Write(reader.ValueSpan);
                        break;
                    case JsonTokenType.True:
                        BeforeValue(ms, stack);
                        ms.Write(Encoding.ASCII.GetBytes("true"));
                        break;
                    case JsonTokenType.False:
                        BeforeValue(ms, stack);
                        ms.Write(Encoding.ASCII.GetBytes("false"));
                        break;
                    case JsonTokenType.Null:
                        BeforeValue(ms, stack);
                        ms.Write(Encoding.ASCII.GetBytes("null"));
                        break;
                    default: return false;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        return ms.Length == owned.Length && ms.ToArray().AsSpan().SequenceEqual(owned.AsSpan());
    }

    private static void BeforeValue(MemoryStream ms, Stack<Frame> stack)
    {
        if (stack.Count == 0) return;
        if (stack.Peek().IsObject)
        {
            // Member value follows the ':' emitted with its name.
            return;
        }
        // Array element: comma between elements, count every element.
        if (stack.Peek().Children > 0) ms.WriteByte((byte)',');
        stack.Peek().Children++;
    }

    private static void WriteString(Stream s, string value)
    {
        s.WriteByte((byte)'"');
        var i = 0;
        while (i < value.Length)
        {
            var c = value[i];
            switch (c)
            {
                case '"': s.Write(Encoding.ASCII.GetBytes("\\\"")); i++; break;
                case '\\': s.Write(Encoding.ASCII.GetBytes("\\\\")); i++; break;
                case '\b': s.Write(Encoding.ASCII.GetBytes("\\b")); i++; break;
                case '\f': s.Write(Encoding.ASCII.GetBytes("\\f")); i++; break;
                case '\n': s.Write(Encoding.ASCII.GetBytes("\\n")); i++; break;
                case '\r': s.Write(Encoding.ASCII.GetBytes("\\r")); i++; break;
                case '\t': s.Write(Encoding.ASCII.GetBytes("\\t")); i++; break;
                default:
                    if (c < 0x20)
                    {
                        s.Write(Encoding.ASCII.GetBytes($"\\u{(int)c:x4}"));
                        i++;
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        s.Write(Encoding.UTF8.GetBytes(value.Substring(i, 2)));
                        i += 2;
                    }
                    else
                    {
                        s.Write(Encoding.UTF8.GetBytes(c.ToString()));
                        i++;
                    }
                    break;
            }
        }
        s.WriteByte((byte)'"');
    }
}
