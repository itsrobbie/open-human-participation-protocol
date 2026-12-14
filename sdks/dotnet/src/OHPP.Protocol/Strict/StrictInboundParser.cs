using System.Collections;
using System.Text;
using System.Text.Json;

namespace OHPP.Protocol.Strict;

/// <summary>
/// Generic ST-06 closed typed INBOUND parsing for Offer/Open/Read requests
/// (DEV2 wire slice). Consumes ONLY a previously checked canonical intake
/// original (StrictCanonicalJsonIntake): projection happens after caller
/// authentication; this type performs no authentication, no authority
/// inference, no action-semantics parsing/reserialization (action bytes
/// stay opaque B64u), and no approval/payment meaning. Output is immutable.
/// Distinguishes unsupported positive version (ST-15 E04) from malformed
/// known shape (E03). Cancel/recorded-proof state deliberately excluded.
/// </summary>
public static class StrictInboundParser
{
    public enum Failure { None, UnsupportedVersion, Malformed }

    public sealed record Result(
        Failure Failure,
        StrictOfferRequest? Offer,
        StrictOpenRequest? Open,
        StrictReadRequest? Read)
    {
        public bool Ok => Failure == Failure.None;
        public static Result Unsupported() => new(Failure.UnsupportedVersion, null, null, null);
        public static Result Bad() => new(Failure.Malformed, null, null, null);
    }

    public static Result ParseOffer(StrictCanonicalJsonIntake intake)
    {
        if (!RootObject(intake)) return Result.Bad();
        using var doc = ParseDoc(intake);
        if (doc is null) return Result.Bad();
        var r = doc.RootElement;
        if (!TryVersion(r, out var f)) return new Result(f, null, null, null);
        if (!Closed(r, "v", "operation", "attempt")) return Result.Bad();
        if (!TryOperation(Get(r, "operation"), out var op)) return Result.Bad();
        if (!TryD32(GetString(r, "attempt"), out var attempt)) return Result.Bad();
        return new Result(Failure.None, new StrictOfferRequest(op, attempt), null, null);
    }

    public static Result ParseOpen(StrictCanonicalJsonIntake intake)
    {
        if (!RootObject(intake)) return Result.Bad();
        using var doc = ParseDoc(intake);
        if (doc is null) return Result.Bad();
        var r = doc.RootElement;
        if (!TryVersion(r, out var f)) return new Result(f, null, null, null);
        if (!Closed(r, "v", "operation", "attempt", "offer", "method", "action")) return Result.Bad();
        if (!TryOperation(Get(r, "operation"), out var op)) return Result.Bad();
        if (!TryD32(GetString(r, "attempt"), out var attempt)) return Result.Bad();
        if (!TryD32(GetString(r, "offer"), out var offer)) return Result.Bad();
        if (!TryVId(Get(r, "method"), out var method)) return Result.Bad();
        if (!TryB64uRange(GetString(r, "action"), 1, 32768, out var action)) return Result.Bad();
        return new Result(Failure.None, null, new StrictOpenRequest(op, attempt, offer, method, action), null);
    }

    public static Result ParseRead(StrictCanonicalJsonIntake intake)
    {
        if (!RootObject(intake)) return Result.Bad();
        using var doc = ParseDoc(intake);
        if (doc is null) return Result.Bad();
        var r = doc.RootElement;
        if (!TryVersion(r, out var f)) return new Result(f, null, null, null);
        if (!Closed(r, "v", "ref", "commit")) return Result.Bad();
        if (!TryRef(Get(r, "ref"), out var refr)) return Result.Bad();
        if (!TryD32(GetString(r, "commit"), out var commit)) return Result.Bad();
        return new Result(Failure.None, null, null, new StrictReadRequest(refr, commit));
    }

    // ---- helpers (projection only; no semantics beyond ST-04/ST-06 forms) ----

    private static JsonDocument? ParseDoc(StrictCanonicalJsonIntake intake)
    {
        try { return JsonDocument.Parse(intake.Original.ToArray()); }
        catch { return null; }
    }

    private static bool RootObject(StrictCanonicalJsonIntake intake)
    {
        using var doc = ParseDoc(intake);
        return doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object;
    }

    private static bool TryVersion(JsonElement r, out Failure failure)
    {
        failure = Failure.Malformed;
        var v = Get(r, "v");
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n)) return false;
        // Integer lexeme shape already enforced by canonical intake.
        if (n == 1) { failure = Failure.None; return true; }
        if (n > 1) { failure = Failure.UnsupportedVersion; return false; }
        return false; // 0 / negative: malformed known shape (E03)
    }

    private static bool Closed(JsonElement obj, params string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return false;
            if (!allowed.Contains(p.Name, StringComparer.Ordinal)) return false;
        }
        return seen.Count == allowed.Length && allowed.All(seen.Contains);
    }

    private static JsonElement Get(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) ? v : default;

    private static string? GetString(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static bool TryId(string? s, out string id)
    {
        id = "";
        if (string.IsNullOrEmpty(s) || s.Length > 128) return false;
        if (!(s[0] is >= 'a' and <= 'z')) return false;
        foreach (var c in s) if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) return false;
        id = s; return true;
    }

    private static bool IsB64uCanonical(string s, int expectedLength)
    {
        if (s.Length != expectedLength) return false;
        foreach (var c in s) if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        // Canonical trailing bits + strict decode check.
        try
        {
            var padded = s.Replace('-', '+').Replace('_', '/');
            padded += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
            var bytes = Convert.FromBase64String(padded);
            if (bytes.Length * 4 / 3 < s.Length) { /* length sanity below */ }
            var reencoded = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return string.Equals(reencoded, s, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool TryD32(string? s, out string d32)
    {
        d32 = "";
        if (s is null) return false;
        // 32 bytes -> 43 unpadded base64url chars.
        if (!IsB64uCanonical(s, 43)) return false;
        // decoded length must be exactly 32
        try
        {
            var padded = s.Replace('-', '+').Replace('_', '/') + "=";
            if (Convert.FromBase64String(padded).Length != 32) return false;
        }
        catch { return false; }
        d32 = s; return true;
    }

    private static bool TryB64uRange(string? s, int minBytes, int maxBytes, out string value)
    {
        value = "";
        if (string.IsNullOrEmpty(s)) return false;
        // Encoded-length bound BEFORE any normalization/decode allocation:
        // unpadded B64 length for n bytes is ceil(n*8/6); refuse above the
        // maximum for maxBytes (32768 -> 43691 chars) without decoding.
        var maxEncoded = (maxBytes * 8 + 5) / 6;
        if (s.Length > maxEncoded) return false;
        if (s.Length % 4 == 1) return false;
        foreach (var c in s) if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        try
        {
            var padded = s.Replace('-', '+').Replace('_', '/');
            padded += (s.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => "" };
            var bytes = Convert.FromBase64String(padded);
            if (bytes.Length < minBytes || bytes.Length > maxBytes) return false;
            var reencoded = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (!string.Equals(reencoded, s, StringComparison.Ordinal)) return false;
            value = s; return true;
        }
        catch { return false; }
    }

    private static bool TryTime(JsonElement e, out long t)
    {
        t = 0;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var n)) return false;
        if (n < 0 || n > StrictCanonicalJson.MaxInteger) return false;
        t = n; return true;
    }

    private static bool TryPositive(JsonElement e, out long t)
    {
        t = 0;
        if (!TryTime(e, out var n) || n < 1) return false;
        t = n; return true;
    }

    private static bool TryVId(JsonElement e, out StrictVId vid)
    {
        vid = new StrictVId("", 0);
        if (e.ValueKind != JsonValueKind.Object || !Closed(e, "id", "version")) return false;
        if (!TryId(GetString(e, "id"), out var id)) return false;
        var ver = Get(e, "version");
        if (ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt64(out var n) || n < 1 || n > 2147483647L) return false;
        vid = new StrictVId(id, n);
        return true;
    }

    private static bool TryString(JsonElement obj, string name, out string value)
    {
        value = GetString(obj, name) ?? "";
        return GetString(obj, name) is not null;
    }

    private static bool TryOperation(JsonElement e, out StrictOperation op)
    {
        op = null!;
        if (e.ValueKind != JsonValueKind.Object) return false;
        if (!Closed(e, "id", "requester", "resolver", "origin", "scope", "target", "generation",
                "created", "deadline", "actionType", "action", "policy", "profile", "methods", "claims")) return false;
        if (!TryD32(GetString(e, "id"), out var id)) return false;
        if (!TryId(GetString(e, "requester"), out var requester)) return false;
        if (!TryId(GetString(e, "resolver"), out var resolver)) return false;
        if (!TryString(e, "origin", out var origin)) return false;
        if (!TryId(GetString(e, "scope"), out var scope)) return false;
        if (!TryId(GetString(e, "target"), out var target)) return false;
        if (!TryPositive(Get(e, "generation"), out var generation)) return false;
        if (!TryTime(Get(e, "created"), out var created)) return false;
        if (!TryTime(Get(e, "deadline"), out var deadline)) return false;
        if (!TryVId(Get(e, "actionType"), out var actionType)) return false;
        if (!TryD32(GetString(e, "action"), out var action)) return false;
        if (!TryVId(Get(e, "policy"), out var policy)) return false;
        if (!TryVId(Get(e, "profile"), out var profile)) return false;
        // methods: 1..64 exact distinct pairs, order preserved.
        var methodsEl = Get(e, "methods");
        if (methodsEl.ValueKind != JsonValueKind.Array) return false;
        var methods = new List<StrictVId>();
        var seenMethods = new HashSet<(string, long)>();
        foreach (var m in methodsEl.EnumerateArray())
        {
            if (!TryVId(m, out var vid)) return false;
            if (!seenMethods.Add((vid.Id, vid.Version))) return false;
            methods.Add(vid);
        }
        if (methods.Count is < 1 or > 64) return false;
        // claims: 1..64 distinct Ids sorted lexically by ASCII byte (= ordinal here, ASCII-only).
        var claimsEl = Get(e, "claims");
        if (claimsEl.ValueKind != JsonValueKind.Array) return false;
        var claims = new List<string>();
        foreach (var c in claimsEl.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.String || !TryId(c.GetString(), out var claim)) return false;
            claims.Add(claim);
        }
        if (claims.Count is < 1 or > 64) return false;
        for (var i = 1; i < claims.Count; i++)
            if (string.CompareOrdinal(claims[i - 1], claims[i]) >= 0) return false;
        op = new StrictOperation(id, requester, resolver, origin, scope, target, generation,
            created, deadline, actionType, action, policy, profile, methods.ToArray(), claims.ToArray());
        return true;
    }

    private static bool TryRef(JsonElement e, out StrictRef refr)
    {
        refr = null!;
        if (e.ValueKind != JsonValueKind.Object) return false;
        if (!Closed(e, "requester", "resolver", "origin", "scope", "target", "generation", "operation", "attempt")) return false;
        if (!TryId(GetString(e, "requester"), out var requester)) return false;
        if (!TryId(GetString(e, "resolver"), out var resolver)) return false;
        if (!TryString(e, "origin", out var origin)) return false;
        if (!TryId(GetString(e, "scope"), out var scope)) return false;
        if (!TryId(GetString(e, "target"), out var target)) return false;
        if (!TryPositive(Get(e, "generation"), out var generation)) return false;
        if (!TryD32(GetString(e, "operation"), out var operation)) return false;
        if (!TryD32(GetString(e, "attempt"), out var attempt)) return false;
        refr = new StrictRef(requester, resolver, origin, scope, target, generation, operation, attempt);
        return true;
    }
}

public sealed record StrictVId(string Id, long Version);
public sealed record StrictOperation
{
    internal StrictOperation(string id, string requester, string resolver, string origin, string scope, string target,
        long generation, long created, long deadline, StrictVId actionType, string action,
        StrictVId policy, StrictVId profile, StrictVId[] methods, string[] claims)
    {
        Id = id; Requester = requester; Resolver = resolver; Origin = origin; Scope = scope; Target = target;
        Generation = generation; Created = created; Deadline = deadline; ActionType = actionType; Action = action;
        Policy = policy; Profile = profile;
        Methods = new ImmutableView<StrictVId>(methods);
        Claims = new ImmutableView<string>(claims);
    }

    /// <summary>
    /// Minimal immutable list exposing ONLY IReadOnlyList&lt;T&gt; (plus
    /// IEnumerable). It deliberately does not implement ICollection,
    /// IList, or any SyncRoot surface, and its backing array is never
    /// exposed — no cast can reach mutable storage.
    /// </summary>
    private sealed class ImmutableView<T> : IReadOnlyList<T>
    {
        private readonly T[] _items;
        internal ImmutableView(T[] items) => _items = items.ToArray();
        public T this[int index] => _items[index];
        public int Count => _items.Length;
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items.ToArray()).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public string Id { get; }
    public string Requester { get; }
    public string Resolver { get; }
    public string Origin { get; }
    public string Scope { get; }
    public string Target { get; }
    public long Generation { get; }
    public long Created { get; }
    public long Deadline { get; }
    public StrictVId ActionType { get; }
    public string Action { get; }
    public StrictVId Policy { get; }
    public StrictVId Profile { get; }
    /// <summary>Immutable views; no mutable backing storage is exposed.</summary>
    public IReadOnlyList<StrictVId> Methods { get; }
    public IReadOnlyList<string> Claims { get; }
}
public sealed record StrictRef(
    string Requester, string Resolver, string Origin, string Scope, string Target,
    long Generation, string Operation, string Attempt);
public sealed record StrictOfferRequest(StrictOperation Operation, string Attempt);
public sealed record StrictOpenRequest(StrictOperation Operation, string Attempt, string Offer, StrictVId Method, string Action);
public sealed record StrictReadRequest(StrictRef Ref, string Commit);
