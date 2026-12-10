using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bank.Tests.OfflineStrict;

/// <summary>
/// Loads the frozen v5 JSON appendix, verifies its SHA-256 against the
/// pinned digest, and builds the positive complete frame deterministically
/// from fixed originals and independent fixture context. The default source
/// is the test-local bundled copy (<c>FrozenAppendix.json</c> next to this
/// test project, copied to the test output directory), so a fresh checkout
/// runs offline with no private local path. Only the exact synthetic JSON
/// appendix bytes are bundled; no surrounding contract prose is copied. This
/// C# check is the single authoritative digest check; Make does not duplicate
/// it at parse time. For local frozen-contract development only, an explicit
/// <c>OHPP_FROZEN_V5_PATH</c> env var may still point at a markdown candidate
/// (the appendix byte range after the json fence is extracted, then the same
/// pinned digest must match), so an override can never substitute different
/// appendix content. No bytes are printed.
/// </summary>
public sealed class FrozenFixture
{
    public const string ExpectedAppendixSha256 = "1c1098cdb9017d94adf2e23d0fed06336a0985d23403a9eb472129bf913f41da";

    public required string AppendixPath { get; init; }
    public required JsonDocument Appendix { get; init; }

    /// <summary>Test-local bundled appendix file name (synthetic JSON only).</summary>
    public const string BundledAppendixFileName = "FrozenAppendix.json";

    public static FrozenFixture Load()
    {
        var overridePath = Environment.GetEnvironmentVariable("OHPP_FROZEN_V5_PATH");
        if (!string.IsNullOrEmpty(overridePath))
        {
            if (!File.Exists(overridePath))
                throw new InvalidOperationException("Frozen v5 appendix is missing; the gate fails closed, never skips.");

            // Exact original byte range by fence lines, not a decoded string with
            // TrimStart: everything after the "```json" line, up to and including
            // the LF that precedes the closing fence. Keep bytes intact.
            var raw = File.ReadAllBytes(overridePath);
            var open = FindFenceLine(raw, Encoding.ASCII.GetBytes("```json"));
            if (open.Start < 0)
                throw new InvalidOperationException("Frozen appendix opening fence not found; the gate fails closed.");
            var close = FindFenceLine(raw, Encoding.ASCII.GetBytes("```"), open.End);
            if (close.Start < 0)
                throw new InvalidOperationException("Frozen appendix closing fence not found; the gate fails closed.");
            var overrideBytes = new byte[close.Start - open.End];
            Array.Copy(raw, open.End, overrideBytes, 0, overrideBytes.Length);
            return FromAppendixBytes(overridePath, overrideBytes);
        }

        var bundledPath = ResolveBundledAppendixPath();
        return FromAppendixBytes(bundledPath, File.ReadAllBytes(bundledPath));
    }

    private static FrozenFixture FromAppendixBytes(string path, byte[] appendixBytes)
    {
        var digest = Convert.ToHexString(SHA256.HashData(appendixBytes)).ToLowerInvariant();
        if (digest != ExpectedAppendixSha256)
            throw new InvalidOperationException("Frozen v5 appendix digest mismatch; the gate fails closed.");
        var doc = JsonDocument.Parse(appendixBytes);
        return new FrozenFixture { AppendixPath = path, Appendix = doc };
    }

    private static string ResolveBundledAppendixPath()
    {
        var besideTests = Path.Combine(AppContext.BaseDirectory, BundledAppendixFileName);
        if (File.Exists(besideTests))
            return besideTests;

        // Fallback for unusual output layouts: walk up from the test output
        // directory to the repository-root-relative fixture location. The
        // pinned digest check in FromAppendixBytes still guards the bytes.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName,
                "demo/mock-apps/dotnet/bank/tests/Bank.Tests.OfflineStrict", BundledAppendixFileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            "Bundled frozen v5 appendix (" + BundledAppendixFileName + ") is missing; the gate fails closed, never skips.");
    }

    private readonly struct FenceLine(int start, int end) { public int Start { get; } = start; public int End { get; } = end; }

    private static FenceLine FindFenceLine(byte[] haystack, byte[] marker, int from = 0)
    {
        // Find a line whose content (without trailing \r\n) equals the fence.
        var lineStart = from;
        while (lineStart <= haystack.Length)
        {
            var nl = Array.IndexOf(haystack, (byte)'\n', lineStart);
            var lineEnd = nl < 0 ? haystack.Length : nl;
            var contentEnd = lineEnd;
            if (contentEnd > lineStart && haystack[contentEnd - 1] == (byte)'\r') contentEnd--;
            var content = haystack.AsSpan(lineStart, contentEnd - lineStart);
            if (content.SequenceEqual(marker))
                return new FenceLine(lineStart, nl < 0 ? lineEnd : nl + 1);
            if (nl < 0) break;
            lineStart = nl + 1;
        }
        return new FenceLine(-1, -1);
    }

    public string Token(string name) => Appendix.RootElement.GetProperty("tokens").GetProperty(name).GetProperty("original").GetString()!;

    public string ProofB64() => ProofB64ForCase("positive");

    public string ProofB64ForCase(string caseName) => Appendix.RootElement.GetProperty("native").GetProperty("assertions").GetProperty(Case(caseName).GetProperty("proof").GetString()!).GetProperty("proofB64").GetString()!;

    public JsonElement Manifest() => ManifestForCase("positive");

    public JsonElement ManifestForCase(string caseName) => Case(caseName).GetProperty("manifest");

    public string ExpectedEvidenceDigest() => ExpectedEvidenceDigestForCase("positive");

    public string ExpectedEvidenceDigestForCase(string caseName) => Case(caseName).GetProperty("evidenceDigest").GetString()!;

    /// <summary>Explicit provider originals built in the fixture. Sequence 2
    /// is a pure selection-order model input only; it never passes provider
    /// cryptographic verification and is confined to selection tests.</summary>
    public IReadOnlyList<FixtureProviderOriginal> ProviderOriginalsForTest()
    {
        var token = Token("ProviderStatus");
        var segment = token.Split('.')[1];
        var decoded = Base64UrlDecode(segment)!;
        using var doc = JsonDocument.Parse(decoded);
        var payload = doc.RootElement;
        var first = new FixtureProviderOriginal(
            payload.GetProperty("authorityId").GetString()!,
            payload.GetProperty("kind").GetString()!,
            payload.GetProperty("resourceId").GetString()!,
            payload.GetProperty("sequence").GetInt32(),
            payload.GetProperty("state").GetString()!,
            token,
            new FixtureClockInterval(
                payload.GetProperty("observed").GetProperty("sourceId").GetString()!,
                payload.GetProperty("observed").GetProperty("lo").GetInt64(),
                payload.GetProperty("observed").GetProperty("hi").GetInt64()),
            payload.GetProperty("effectiveAt").GetInt64(),
            payload.GetProperty("validUntil").GetInt64());
        var revoked = new FixtureProviderOriginal(
            "test-resolver",
            "registration",
            "test-registration",
            2,
            "revoked",
            token + ".model-sequence-2",
            new FixtureClockInterval("test-resolver-clock", 1893456035000L, 1893456035000L),
            1893456035000L,
            1893456070000L);
        return new[] { first, revoked };
    }


    /// <summary>Step 5X: dedicated ephemeral provider-status test signer.
    /// Separate from the frozen receipt-resolver verification key and cannot
    /// be confused with a frozen original. Used only by synthetic
    /// validity-variant tests; preprovisioned purpose grant is supplied
    /// alongside it in those tests. The private scalar is held here (test
    /// data) and never leaves the fixture.</summary>
    private static readonly System.Security.Cryptography.ECDsa TestSigner = CreateTestSigner();

    private static System.Security.Cryptography.ECDsa CreateTestSigner()
    {
        var ecdsa = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        return ecdsa;
    }

    public static string TestSignerPinnedPointBase64Url()
    {
        var parameters = TestSigner.ExportParameters(false);
        var point = new byte[65];
        point[0] = 0x04;
        parameters.Q.X!.CopyTo(point, 1);
        parameters.Q.Y!.CopyTo(point, 33);
        return Convert.ToBase64String(point).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static string SignProviderStatusPayload(byte[] payloadJson)
    {
        var header = Encoding.UTF8.GetBytes("{\"alg\":\"ES256\",\"kid\":\"provider-status-test\",\"typ\":\"ohpp.pc1.provider-status\"}");
        var headerB64 = Convert.ToBase64String(header).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var payloadB64 = Convert.ToBase64String(payloadJson).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var signingInput = Encoding.ASCII.GetBytes(headerB64 + "." + payloadB64);
        var raw = TestSigner.SignData(
            signingInput, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return headerB64 + "." + payloadB64 + "." + Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static byte[] DerToRaw(byte[] der)
    {
        var raw = new byte[64];
        var idx = 0;
        if (der[idx++] != 0x30) throw new InvalidOperationException("der");
        var len = der[idx++];
        if (len >= 0x80) throw new InvalidOperationException("der len");
        if (der[idx++] != 0x02) throw new InvalidOperationException("der int");
        var rLen = der[idx++];
        var r = der.AsSpan(idx, rLen);
        var rOff = 0;
        while (rOff < rLen && r[rOff] == 0 && rLen - rOff > 32) rOff++;
        r.Slice(rOff).CopyTo(raw.AsSpan(32 - (rLen - rOff)));
        idx += rLen;
        if (der[idx++] != 0x02) throw new InvalidOperationException("der int");
        var sLen = der[idx++];
        var s = der.AsSpan(idx, sLen);
        var sOff = 0;
        while (sOff < sLen && s[sOff] == 0 && sLen - sOff > 32) sOff++;
        s.Slice(sOff).CopyTo(raw.AsSpan(64 - (sLen - sOff)));
        return raw;
    }

    /// <summary>Baseline first import without recursing through IndependentContext.</summary>
    public FixtureStatusImport FirstProviderImportForBaseline(FixtureScope scope)
    {
        var token = Token("ProviderStatus");
        var regClock = new FixtureClockInterval("test-bank-clock", 1893455999000L, 1893455999000L);
        var template = new FixtureStatusImport(
            "fixture-provider-status-import-1",
            scope,
            "test-resolver",
            "test-registration",
            1,
            "",
            "",
            regClock,
            1);
        var observationDigest = Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token));
        var canonical = CanonicalStatusImportBytes(template, null, observationDigest);
        return template with
        {
            ObservationDigest = observationDigest,
            RefDigest = Commitment("ohpp.pc1.record.status-import", canonical),
            CanonicalOriginal = canonical,
        };
    }

    /// <summary>Step 5AA: ordered provider prefix used by the verifier.
    /// Positive retains the first provider import as the prefix head; the
    /// duplicate and higher-sequence entries stay later in durable order so
    /// first-import selection is explicit and a later duplicate can never
    /// replace the first.</summary>
    public IReadOnlyList<FixtureStatusImport> ProviderImportPrefixForTest(FixtureScope scope)
    {
        // Self-contained prefix construction: does not call IndependentContext
        // or ProviderImportsForTest (both would recurse). Mirrors the ordered
        // durable imports: first (order 1), duplicate (order 20), higher
        // sequence 2 (order 20). Positive retains the first import as head.
        // Scope object: reuse caller-provided scope when available, else
        // reconstruct from IndependentContext-free fixture scope is avoided;
        // tests pass the same scope instance from IndependentContext via the
        // caller, so equality holds. To keep recursion-free, when scope is
        // null-equivalent we fall back to a minimal equal scope built from
        // the frozen appendix scope record.
        var token = Token("ProviderStatus");
        var statusEl = Appendix.RootElement.GetProperty("records").GetProperty("snapshots").GetProperty("status");
        var regImp = statusEl.GetProperty("registrationImport");
        var regClock = new FixtureClockInterval(
            regImp.GetProperty("sourceId").GetString()!,
            regImp.GetProperty("lo").GetInt64(),
            regImp.GetProperty("hi").GetInt64());
        var firstTemplate = new FixtureStatusImport(
            "fixture-provider-status-import-1",
            scope,
            "test-resolver",
            "test-registration",
            1,
            "",
            "",
            regClock,
            1);
        var firstObs = Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token));
        var first = firstTemplate with
        {
            ObservationDigest = firstObs,
            RefDigest = Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(firstTemplate, null, firstObs)),
        };
        var duplicate = new FixtureStatusImport(
            "fixture-provider-status-import-2",
            scope,
            "test-resolver",
            "test-registration",
            1,
            first.ObservationDigest,
            Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(
                new FixtureStatusImport("fixture-provider-status-import-2", scope, "test-resolver", "test-registration", 1, first.ObservationDigest, "", new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L), 20),
                null,
                first.ObservationDigest)),
            new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L),
            20);
        var higher = new FixtureStatusImport(
            "fixture-provider-status-import-3",
            scope,
            "test-resolver",
            "test-registration",
            2,
            Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token + ".model-sequence-2")),
            Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(
                new FixtureStatusImport("fixture-provider-status-import-3", scope, "test-resolver", "test-registration", 2, "", "", new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L), 20),
                null,
                Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token + ".model-sequence-2")))),
            new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L),
            20);
        return new[] { first, duplicate, higher }.OrderBy(i => i.Order).ToList();
    }

    /// <summary>Explicit durable imports. The order-20 entry for sequence 1
    /// is the defensive duplicate of the exact bytes; it must collapse onto
    /// the first import and never refresh ref, order or clock.</summary>
    public IReadOnlyList<FixtureStatusImport> ProviderImportsForTest()
    {
        var context = IndependentContext();
        var token = Token("ProviderStatus");
        var statusEl = Appendix.RootElement.GetProperty("records").GetProperty("snapshots").GetProperty("status");
        var regClock = new FixtureClockInterval(
            statusEl.GetProperty("registrationImport").GetProperty("sourceId").GetString()!,
            statusEl.GetProperty("registrationImport").GetProperty("lo").GetInt64(),
            statusEl.GetProperty("registrationImport").GetProperty("hi").GetInt64());
        var firstTemplate = new FixtureStatusImport(
            "fixture-provider-status-import-1",
            context.Scope,
            "test-resolver",
            "test-registration",
            1,
            "",
            "",
            regClock,
            1);
        var firstObs = Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token));
        var first = firstTemplate with
        {
            ObservationDigest = firstObs,
            RefDigest = Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(firstTemplate, null, firstObs)),
        };
        var duplicate = new FixtureStatusImport(
            "fixture-provider-status-import-2",
            context.Scope,
            "test-resolver",
            "test-registration",
            1,
            first.ObservationDigest,
            Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(
                new FixtureStatusImport("fixture-provider-status-import-2", context.Scope, "test-resolver", "test-registration", 1, first.ObservationDigest, "", new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L), 20),
                null,
                first.ObservationDigest)),
            new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L),
            20);
        var higher = new FixtureStatusImport(
            "fixture-provider-status-import-3",
            context.Scope,
            "test-resolver",
            "test-registration",
            2,
            Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token + ".model-sequence-2")),
            Commitment("ohpp.pc1.record.status-import", CanonicalStatusImportBytes(
                new FixtureStatusImport("fixture-provider-status-import-3", context.Scope, "test-resolver", "test-registration", 2, "", "", new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L), 20),
                null,
                Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(token + ".model-sequence-2")))),
            new FixtureClockInterval("test-bank-clock", 1893456035000L, 1893456035000L),
            20);
        return new[] { first, duplicate, higher };
    }

    private byte[] JcsWrapperBytes(FixtureContext context, string id, int sequence, int order, FixtureClockInterval clock)
    {
        return CanonicalStatusImportBytes(
            new FixtureStatusImport(id, context.Scope, "test-resolver", "test-registration", sequence, "placeholder", "", clock, order),
            null,
            "placeholder");
    }

    /// <summary>Step 5X: canonical StatusImport wrapper bytes for the v5
    /// shape {v,id,scope,authorityId,resourceId,sequence,observationDigest,
    /// clock,order}, JCS ordinal order: authorityId, clock, id, observationDigest,
    /// order, resourceId, scope, sequence, v. The observation digest is the
    /// real C(provider-status, original bytes) commitment, never a placeholder,
    /// so the recomputed typed ref equals the documented digest for the
    /// frozen first import.</summary>
    public static byte[] CanonicalStatusImportBytes(FixtureStatusImport import, FixtureProviderOriginal? original, string observationDigest)
    {
        var scope = import.Scope;
        var authorityId = original?.AuthorityId ?? import.AuthorityId;
        var resourceId = original?.ResourceId ?? import.ResourceId;
        var sequence = original?.Sequence ?? import.Sequence;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("authorityId", authorityId);
            w.WritePropertyName("clock");
            w.WriteStartObject();
            w.WriteNumber("hi", import.Clock.HiMs);
            w.WriteNumber("lo", import.Clock.LoMs);
            w.WriteString("sourceId", import.Clock.SourceId);
            w.WriteEndObject();
            w.WriteString("id", import.Id);
            w.WriteString("observationDigest", observationDigest);
            w.WriteNumber("order", import.Order);
            w.WriteString("resourceId", resourceId);
            w.WritePropertyName("scope");
            w.WriteStartObject();
            w.WriteString("bankId", scope.BankId);
            w.WriteString("bankOrigin", scope.BankOrigin);
            w.WriteString("environment", scope.Environment);
            w.WriteString("registrationId", scope.RegistrationId);
            w.WriteString("resolverId", scope.ResolverId);
            w.WriteString("resolverOrigin", scope.ResolverOrigin);
            w.WriteString("subjectId", scope.SubjectId);
            w.WriteString("tenantId", scope.TenantId);
            w.WriteEndObject();
            w.WriteNumber("sequence", sequence);
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static byte[]? Base64UrlDecode(string segment)
    {
        try
        {
            var padded = segment.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public string DecisionTokenForCase(string caseName) => Token(Case(caseName).GetProperty("decision").GetString()!);

    public string ReceiptTokenForCase(string caseName) => Token(Case(caseName).GetProperty("receipt").GetString()!);

    private JsonElement Case(string caseName) => Appendix.RootElement.GetProperty("cases").GetProperty(caseName);

    /// <summary>Evidence commitment per v5 R-03: C(domain, bytes) = base64url
    /// (SHA-256 over UTF-8 JCS of {data:B64(bytes), domain:domain}), no LF.
    /// Used by the fixture itself to prove the constructed Evidence is canonical.</summary>
    public static string Commitment(string domain, ReadOnlySpan<byte> bytes)
    {
        var data = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            // JCS key order is ordinal: "data" < "domain".
            w.WriteStartObject();
            w.WriteString("data", data);
            w.WriteString("domain", domain);
            w.WriteEndObject();
        }
        var hash = SHA256.HashData(ms.ToArray());
        return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>Builds canonical JCS bytes for the positive Evidence value:
    /// {decision, intent, manifest, proofs, receipt, review, v} with every
    /// nested object recursively sorted ordinal. Returns the Evidence bytes
    /// and asserts the recomputed commitment equals the frozen
    /// cases.positive.evidenceDigest before any verifier call.</summary>
    public byte[] BuildCanonicalEvidence() => BuildCanonicalEvidenceForCase("positive");

    /// <summary>Builds canonical JCS Evidence bytes for the named frozen case
    /// (positive, wrongIntent, doubleHash). Uses the case entry's decision,
    /// receipt, manifest and proof names with the shared Intent and
    /// ReviewConfirm tokens. Asserts the recomputed commitment equals the
    /// frozen cases.{case}.evidenceDigest before any verifier call; a case
    /// mismatch is a fixture failure, never a verifier verdict.</summary>
    public byte[] BuildCanonicalEvidenceForCase(string caseName)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("decision", DecisionTokenForCase(caseName));
            w.WriteString("intent", Token("Intent"));
            w.WritePropertyName("manifest");
            WriteOrdinal(w, ManifestForCase(caseName));
            w.WritePropertyName("proofs");
            w.WriteStartArray();
            w.WriteStringValue(ProofB64ForCase(caseName));
            w.WriteEndArray();
            w.WriteString("receipt", ReceiptTokenForCase(caseName));
            w.WriteString("review", Token("ReviewConfirm"));
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        var evidence = ms.ToArray();
        var actual = Commitment("ohpp.pc1.evidence", evidence);
        var expected = ExpectedEvidenceDigestForCase(caseName);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Canonical Evidence commitment mismatch for case '{caseName}'; fixture refuses to call the verifier with a non-canonical frame.");
        return evidence;
    }

    /// <summary>Builds the v5 complete resolver frame for the positive case as
    /// canonical JCS: root fields ordinal evidence, requestId, status, v and
    /// nested Evidence exactly as BuildCanonicalEvidence. No received payload
    /// is consulted; only fixed frozen originals enter the frame.</summary>
    public byte[] BuildPositiveCompleteFrame() => BuildCompleteFrameForCase("positive");

    /// <summary>Builds the v5 complete resolver frame for the named frozen
    /// case as canonical JCS, using only that case's frozen originals.</summary>
    public byte[] BuildCompleteFrameForCase(string caseName)
    {
        var evidence = BuildCanonicalEvidenceForCase(caseName);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WritePropertyName("evidence");
            w.WriteRawValue(Encoding.UTF8.GetString(evidence));
            w.WriteString("requestId", "fixture-request");
            w.WriteString("status", "complete");
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static void WriteOrdinal(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (var p in el.EnumerateObject()) props.Add(p);
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var p in props)
                {
                    w.WritePropertyName(p.Name);
                    WriteOrdinal(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray()) WriteOrdinal(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                w.WriteStringValue(el.GetString());
                break;
            case JsonValueKind.Number:
                if (el.TryGetInt64(out var n)) w.WriteNumberValue(n);
                else w.WriteRawValue(el.GetRawText());
                break;
            case JsonValueKind.True: w.WriteBooleanValue(true); break;
            case JsonValueKind.False: w.WriteBooleanValue(false); break;
            case JsonValueKind.Null: w.WriteNullValue(); break;
            default: throw new InvalidOperationException("Unexpected JSON value.");
        }
    }

    public IReadOnlyList<FixtureGrant> PositiveGrantsForTest(FixtureScope scope)
    {
        // Step 5AB: explicit grants with distinct issuers per role (never
        // kid-as-issuer). Windows are explicit and cover the frozen
        // trusted event clocks: original windows start at 0, current
        // windows end at 1893456070000 (past acceptance), original ends
        // 1893456070000. Provider publication/import stay distinct.
        const long wideLo = 0L;
        const long wideHi = 1893456070000L;
        return new[]
        {
            new FixtureGrant("ohpp.pc1.intent", "test-bank", "intent-bank", scope, "intent-bank", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.decision", "test-attester", "test-credential", scope, "test-credential", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.receipt", "test-resolver", "receipt-resolver", scope, "receipt-resolver", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.review-admission", "test-bank", "review-bank", scope, "review-bank", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.provider-status", "test-resolver", "receipt-resolver", scope, "test-registration", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.bank-registration", "test-bank", "intent-bank", scope, "test-registration", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.resolver-principal", "test-bank", "receipt-resolver", scope, "test-registration", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.provider-status-import", "test-bank", "intent-bank", scope, "test-registration", wideLo, wideHi, wideLo, wideHi),
            // Step 6C: dedicated current relay grant: distinct purpose, never
            // the receipt signing grant. Issuer is the provisioned relay
            // principal, resource is the exact scoped request. Validity
            // window covers the frozen clock set; stale windows refuse.
            new FixtureGrant("ohpp.pc1.relay-intake", "test-resolver", "relay-resolver", scope, "fixture-request", wideLo, wideHi, wideLo, wideHi),
            // Step 6G: separate scoped held cancel + outcome-read capability
            // tied to the exact operation, provable current-clock validity.
            // R2: cancel requires a SECOND independently scoped outcome-read
            // grant; the cancellation officer holds its own (distinct
            // principal from the ledger-owner reader). Original ledger-owner
            // read is unaffected; the twin grant is not a role exception.
            new FixtureGrant("ohpp.pc1.cancel", "test-bank", "cancel-officer", scope, "fixture-operation", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.outcome-read", "test-bank", "ledger-owner", scope, "fixture-operation", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.outcome-read", "test-bank", "cancel-officer", scope, "fixture-operation", wideLo, wideHi, wideLo, wideHi),
            // Step 6S: separate held ledger-writer + BankOutcome signing
            // authority (outcome-read is NOT signing authority). Exact
            // scope, ledger key role, and operation; required for NEW
            // terminal transitions (effect/cancel), never for retrieval.
            new FixtureGrant("ohpp.pc1.bank-outcome", "test-bank", "ledger-writer", scope, "fixture-operation", wideLo, wideHi, wideLo, wideHi),
            // Step 6Q: separate scoped held origination grant: exact
            // initiation resource under the provisioned originator principal
            // (never the relay/cancel/read receipts).
            new FixtureGrant("ohpp.pc1.initiation", "test-bank", "originator", scope, "fixture-init", wideLo, wideHi, wideLo, wideHi),
            // T2B2 historical grants: independently provisioned
            // capabilities and enrollment authorities (pinned kid/issuer/
            // purpose/resource/window in PositiveGrantsForTest, never
            // derived from observed frame contents). Original windows
            // cover the issuance/start clocks; current windows cover
            // acceptance as the fixture matrix requires.
            new FixtureGrant("ohpp.pc1.capabilities", "test-resolver", "cap-resolver", scope, "fixture-capabilities", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.enroll-start", "test-bank", "enroll-bank", scope, "fixture-enroll", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.enroll-grant", "test-bank", "enroll-bank", scope, "fixture-enroll", wideLo, wideHi, wideLo, wideHi),
            // T2B2 Bank status publish grants, one per exact trusted
            // Bank wrapper resource (fixed fixture list; resourceIds
            // mirror held.Status.BankOriginals wrappers policy/
            // qualification/vendor-trust/registration/enrollment).
            new FixtureGrant("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", scope, "fixture-policy", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", scope, "fixture-qualification", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", scope, "fixture-trust", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", scope, "test-registration", wideLo, wideHi, wideLo, wideHi),
            new FixtureGrant("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", scope, "fixture-enrollment-record", wideLo, wideHi, wideLo, wideHi),
        };
    }

    public FixtureStatusObservation? StoredEnrollmentRecordForTest()
    {
        var enrollment = Appendix.RootElement.GetProperty("records").GetProperty("snapshots").GetProperty("status").GetProperty("observations").EnumerateArray()
            .First(o => o.GetProperty("kind").GetString() == "enrollment");
        return new FixtureStatusObservation(
            enrollment.GetProperty("authorityId").GetString()!,
            enrollment.GetProperty("kind").GetString()!,
            enrollment.GetProperty("resourceId").GetString()!,
            enrollment.GetProperty("sequence").GetInt32(),
            enrollment.GetProperty("state").GetString()!,
            enrollment.GetProperty("effectiveAt").GetInt64(),
            enrollment.GetProperty("validUntil").GetInt64());
    }

    public byte[] MutatedMethodAppCanonicalForTest()
    {
        var method = Appendix.RootElement.GetProperty("records").GetProperty("method");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in method.EnumerateObject())
            {
                if (prop.NameEquals("appPoint")) { w.WriteString("appPoint", "BIwzR6sR86Rtc0Sr8jf-pfzSd4H2QBLIMgJzI6KXHz-ru8Dlh9PsiNX4OyGHeA14sRuubOeXseWrong"); continue; }
                w.WritePropertyName(prop.Name);
                WriteOrdinal(w, prop.Value);
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private byte[] CanonicalEnrollmentRecordJson()
    {
        var enrollment = Appendix.RootElement.GetProperty("records").GetProperty("enrollment");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, enrollment);
        }
        return ms.ToArray();
    }

    private byte[] CanonicalMethodJson()
    {
        var method = Appendix.RootElement.GetProperty("records").GetProperty("method");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, method);
        }
        return ms.ToArray();
    }

    private byte[] CanonicalQualificationJson()
    {
        var qualification = Appendix.RootElement.GetProperty("records").GetProperty("qualification");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, qualification);
        }
        return ms.ToArray();
    }

    private byte[] CanonicalFloorJson()
    {
        var floor = Appendix.RootElement.GetProperty("records").GetProperty("snapshots").GetProperty("policy").GetProperty("floor");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, floor);
        }
        return ms.ToArray();
    }

    /// <summary>Exact frozen policy wrapper {v,id,scope,order,clock,observation}
    /// built from the appendix observation, commitment over canonical bytes.</summary>
    private FixtureBankStatusOriginal SyntheticBankOriginal(string kind, string resourceId, int order, FixtureScope scope)
    {
        var id = $"fixture-bank-{kind}-status-1";
        var observed = new FixtureClockInterval("test-bank-clock", 1893456000000L, 1893456000000L);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WritePropertyName("clock");
            w.WriteStartObject();
            w.WriteString("sourceId", observed.SourceId);
            w.WriteNumber("lo", observed.LoMs);
            w.WriteNumber("hi", observed.HiMs);
            w.WriteEndObject();
            w.WriteString("id", id);
            w.WritePropertyName("observation");
            w.WriteStartObject();
            w.WriteString("authorityId", "test-bank");
            w.WriteNumber("effectiveAt", 1893456000000L);
            w.WriteString("kind", kind);
            w.WritePropertyName("observed");
            w.WriteStartObject();
            w.WriteString("sourceId", observed.SourceId);
            w.WriteNumber("lo", observed.LoMs);
            w.WriteNumber("hi", observed.HiMs);
            w.WriteEndObject();
            w.WriteString("resourceId", resourceId);
            w.WritePropertyName("scope");
            w.WriteStartObject();
            w.WriteString("environment", scope.Environment);
            w.WriteString("bankId", scope.BankId);
            w.WriteString("resolverId", scope.ResolverId);
            w.WriteString("tenantId", scope.TenantId);
            w.WriteString("subjectId", scope.SubjectId);
            w.WriteString("registrationId", scope.RegistrationId);
            w.WriteString("bankOrigin", scope.BankOrigin);
            w.WriteString("resolverOrigin", scope.ResolverOrigin);
            w.WriteEndObject();
            w.WriteNumber("sequence", 1);
            w.WriteString("state", "active");
            w.WriteNumber("v", 1);
            w.WriteNumber("validUntil", 1893456070000L);
            w.WriteEndObject();
            w.WriteNumber("order", order);
            w.WritePropertyName("scope");
            w.WriteStartObject();
            w.WriteString("environment", scope.Environment);
            w.WriteString("bankId", scope.BankId);
            w.WriteString("resolverId", scope.ResolverId);
            w.WriteString("tenantId", scope.TenantId);
            w.WriteString("subjectId", scope.SubjectId);
            w.WriteString("registrationId", scope.RegistrationId);
            w.WriteString("bankOrigin", scope.BankOrigin);
            w.WriteString("resolverOrigin", scope.ResolverOrigin);
            w.WriteEndObject();
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        // Canonicalize to JCS ordinal order for nested objects.
        using (var doc = JsonDocument.Parse(ms.ToArray()))
        {
            using var cms = new MemoryStream();
            using (var cw = new Utf8JsonWriter(cms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                WriteOrdinal(cw, doc.RootElement);
            }
            var canonicalized = cms.ToArray();
            ms.Position = 0;
            foreach (var b in canonicalized) ms.WriteByte(b);
            ms.SetLength(canonicalized.Length);
        }
        var canonical = ms.ToArray();
        var observation = new FixtureStatusObservation(
            "test-bank", kind, resourceId, 1, "active", 1893456000000L, 1893456070000L, scope, observed, order);
        return new FixtureBankStatusOriginal(
            id, canonical, observation, order, observed,
            Commitment("ohpp.pc1.record.bank-status-observation", canonical), "test-bank");
    }

    public FixtureBankStatusOriginal BankPolicyOriginalForTest()
    {
        var policy = Appendix.RootElement.GetProperty("records").GetProperty("snapshots").GetProperty("status").GetProperty("observations").EnumerateArray()
            .First(o => o.GetProperty("kind").GetString() == "policy");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            // JCS ordinal order: clock, id, observation, order, scope, v
            w.WriteStartObject();
            w.WritePropertyName("clock"); WriteOrdinal(w, policy.GetProperty("observed"));
            w.WriteString("id", "fixture-bank-policy-status-1");
            w.WritePropertyName("observation"); WriteOrdinal(w, policy);
            w.WriteNumber("order", 2);
            w.WritePropertyName("scope"); WriteOrdinal(w, policy.GetProperty("scope"));
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        var canonical = ms.ToArray();
        var scopeEl2 = policy.GetProperty("scope");
        var observedEl2 = policy.GetProperty("observed");
        var observation = new FixtureStatusObservation(
            policy.GetProperty("authorityId").GetString()!,
            policy.GetProperty("kind").GetString()!,
            policy.GetProperty("resourceId").GetString()!,
            policy.GetProperty("sequence").GetInt32(),
            policy.GetProperty("state").GetString()!,
            policy.GetProperty("effectiveAt").GetInt64(),
            policy.GetProperty("validUntil").GetInt64(),
            new FixtureScope(
                scopeEl2.GetProperty("environment").GetString()!,
                scopeEl2.GetProperty("bankId").GetString()!,
                scopeEl2.GetProperty("resolverId").GetString()!,
                scopeEl2.GetProperty("tenantId").GetString()!,
                scopeEl2.GetProperty("subjectId").GetString()!,
                scopeEl2.GetProperty("registrationId").GetString()!,
                scopeEl2.GetProperty("bankOrigin").GetString()!,
                scopeEl2.GetProperty("resolverOrigin").GetString()!),
            new FixtureClockInterval(
                observedEl2.GetProperty("sourceId").GetString()!,
                observedEl2.GetProperty("lo").GetInt64(),
                observedEl2.GetProperty("hi").GetInt64()),
            2);
        return new FixtureBankStatusOriginal(
            "fixture-bank-policy-status-1",
            canonical,
            observation,
            2,
            observation.Observed!,
            Commitment("ohpp.pc1.record.bank-status-observation", canonical),
            "test-bank");
    }

    public FixtureContext IndependentContext()
    {
        var root = Appendix.RootElement;
        var input = root.GetProperty("input");
        var scopeEl = input.GetProperty("scope");
        var scope = new FixtureScope(
            scopeEl.GetProperty("environment").GetString()!,
            scopeEl.GetProperty("bankId").GetString()!,
            scopeEl.GetProperty("resolverId").GetString()!,
            scopeEl.GetProperty("tenantId").GetString()!,
            scopeEl.GetProperty("subjectId").GetString()!,
            scopeEl.GetProperty("registrationId").GetString()!,
            scopeEl.GetProperty("bankOrigin").GetString()!,
            scopeEl.GetProperty("resolverOrigin").GetString()!);
        var selEl = input.GetProperty("selection");
        var opts = selEl.GetProperty("options");
        var selection = new FixtureSelection(
            selEl.GetProperty("profile").GetString()!,
            selEl.GetProperty("evidenceClass").GetString()!,
            selEl.GetProperty("suite").GetString()!,
            selEl.GetProperty("decisionBinding").GetString()!,
            selEl.GetProperty("method").GetString()!,
            selEl.GetProperty("profileVersion").GetInt32(),
            selEl.GetProperty("termsVersion").GetInt32(),
            selEl.GetProperty("templateVersion").GetInt32(),
            selEl.GetProperty("methodVersion").GetInt32(),
            opts.GetProperty("appleEnvironment").GetString()!,
            opts.GetProperty("launchCategory").GetInt32(),
            opts.GetProperty("bundleVersion").GetString()!,
            opts.GetProperty("qualificationId").GetString()!);
        var termsEl = input.GetProperty("terms");
        var terms = new FixtureTerms(
            termsEl.GetProperty("requesterLabel").GetString()!,
            termsEl.GetProperty("beneficiaryLabel").GetString()!,
            termsEl.GetProperty("sourceId").GetString()!,
            termsEl.GetProperty("destinationId").GetString()!,
            termsEl.GetProperty("reference").GetString()!,
            termsEl.GetProperty("destinationRevision").GetInt32(),
            termsEl.GetProperty("action").GetString()!,
            termsEl.GetProperty("execution").GetString()!,
            termsEl.GetProperty("currency").GetString()!,
            termsEl.GetProperty("amount").GetInt64(),
            termsEl.GetProperty("fee").GetInt64(),
            termsEl.GetProperty("total").GetInt64());
        var initiation = input.GetProperty("initiation");
        var attempt = root.GetProperty("records").GetProperty("intakeContext").GetProperty("attempt");
        var enrollment = root.GetProperty("records").GetProperty("enrollment").GetProperty("enrollment");
        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kp in root.GetProperty("keyPoints").EnumerateObject())
            pinned[kp.Name] = kp.Value.GetString()!;
        var snaps = root.GetProperty("records").GetProperty("snapshots");
        var polSnap = snaps.GetProperty("policy");
        var floor = polSnap.GetProperty("floor");
        var limits = polSnap.GetProperty("limits");
        var policy = new FixturePolicySnapshot(
            root.GetProperty("expectedCommitments").GetProperty("floor").GetString()!,
            floor.GetProperty("policyId").GetString()!,
            floor.GetProperty("limitsId").GetString()!,
            floor.GetProperty("trustSetId").GetString()!,
            floor.GetProperty("qualificationId").GetString()!,
            limits.GetProperty("maxAmount").GetInt64(),
            limits.GetProperty("maxTotal").GetInt64(),
            limits.GetProperty("currency").GetString()!,
            limits.GetProperty("fee").GetInt64(),
            polSnap.GetProperty("mandateId").GetString()!,
            polSnap.GetProperty("mandateRevision").GetInt32(),
            polSnap.GetProperty("mandateLimit").GetInt64())
        {
            PolicyVersion = polSnap.GetProperty("policyVersion").GetInt32(),
        };
        var trustEl = snaps.GetProperty("trust");
        var trust = new FixtureTrustSnapshot(
            trustEl.GetProperty("trustSetId").GetString()!,
            trustEl.GetProperty("descriptor").GetString()!,
            trustEl.GetProperty("appId").GetString()!,
            trustEl.GetProperty("bankAudience").GetString()!,
            trustEl.GetProperty("resolverAudience").GetString()!,
            trustEl.GetProperty("attesterId").GetString()!,
            trustEl.GetProperty("policyId").GetString()!);
        var statusEl = snaps.GetProperty("status");
        var observations = new List<FixtureStatusObservation>();
        // Explicit ordered-log example (the appendix observations carry no
        // order in the JSON; the paper examples pin enrollment order 2 and
        // policy order 2 family). Scope/observed/source order are supplied
        // explicitly at this trust boundary, never derived from the frame.
        var sourceOrders = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["enrollment"] = 2,
            ["policy"] = 2,
            ["qualification"] = 3,
            ["registration"] = 1,
            ["vendor-trust"] = 4,
        };
        foreach (var o in statusEl.GetProperty("observations").EnumerateArray())
        {
            var obsScope = o.GetProperty("scope");
            var observedEl = o.GetProperty("observed");
            observations.Add(new FixtureStatusObservation(
                o.GetProperty("authorityId").GetString()!,
                o.GetProperty("kind").GetString()!,
                o.GetProperty("resourceId").GetString()!,
                o.GetProperty("sequence").GetInt32(),
                o.GetProperty("state").GetString()!,
                o.GetProperty("effectiveAt").GetInt64(),
                o.GetProperty("validUntil").GetInt64(),
                new FixtureScope(
                    obsScope.GetProperty("environment").GetString()!,
                    obsScope.GetProperty("bankId").GetString()!,
                    obsScope.GetProperty("resolverId").GetString()!,
                    obsScope.GetProperty("tenantId").GetString()!,
                    obsScope.GetProperty("subjectId").GetString()!,
                    obsScope.GetProperty("registrationId").GetString()!,
                    obsScope.GetProperty("bankOrigin").GetString()!,
                    obsScope.GetProperty("resolverOrigin").GetString()!),
                new FixtureClockInterval(
                    observedEl.GetProperty("sourceId").GetString()!,
                    observedEl.GetProperty("lo").GetInt64(),
                    observedEl.GetProperty("hi").GetInt64()),
                sourceOrders.TryGetValue(o.GetProperty("kind").GetString()!, out var so) ? so : 0));
        }
        var regImp = statusEl.GetProperty("registrationImport");
        var regClock = new FixtureClockInterval(
            regImp.GetProperty("sourceId").GetString()!,
            regImp.GetProperty("lo").GetInt64(),
            regImp.GetProperty("hi").GetInt64());
        // Typed Bank-owned originals: policy is the frozen wrapper; the
        // other four are explicitly marked independently provisioned
        // synthetic inputs with separate test-bank publishers, exact scope,
        // and unique plausible orders (never claimed as appendix originals).
        var bankOriginals = new List<FixtureBankStatusOriginal> { BankPolicyOriginalForTest() };
        bankOriginals.Add(SyntheticBankOriginal("qualification", "fixture-qualification", 3, scope));
        bankOriginals.Add(SyntheticBankOriginal("vendor-trust", "fixture-trust", 4, scope));
        bankOriginals.Add(SyntheticBankOriginal("registration", "test-registration", 5, scope));
        bankOriginals.Add(SyntheticBankOriginal("enrollment", "fixture-enrollment-record", 6, scope));
        var status = new FixtureStatusSnapshot(observations, regClock, bankOriginals);
        var timeEl = snaps.GetProperty("time");
        var bankEvents = new Dictionary<string, FixtureClockInterval>(StringComparer.Ordinal);
        foreach (var kv in timeEl.GetProperty("bankEvents").EnumerateObject())
            bankEvents[kv.Name] = new FixtureClockInterval(
                kv.Value.GetProperty("sourceId").GetString()!,
                kv.Value.GetProperty("lo").GetInt64(),
                kv.Value.GetProperty("hi").GetInt64());
        var resolverEvents = new Dictionary<string, FixtureClockInterval>(StringComparer.Ordinal);
        foreach (var kv in timeEl.GetProperty("resolverEvents").EnumerateObject())
            resolverEvents[kv.Name] = new FixtureClockInterval(
                kv.Value.GetProperty("sourceId").GetString()!,
                kv.Value.GetProperty("lo").GetInt64(),
                kv.Value.GetProperty("hi").GetInt64());
        // v5: intake is first arrival and Replay.intake equals it; acceptance
        // is the separately ordered durable counter event (order 19). It
        // shares the intake point clock in this appendix but remains a
        // distinct event key. Effect (order 21) is the held simulated
        // irreversible commit clock, provisioned from the appendix effect.
        bankEvents["acceptance"] = bankEvents["intake"];
        if (!bankEvents.ContainsKey("effect"))
        {
            bankEvents["effect"] = new FixtureClockInterval("test-bank-clock", 1893456036000L, 1893456036000L);
        }
        var time = new FixtureTimeSnapshot(bankEvents, resolverEvents);
        var history = new FixtureRegistrationHistory(new[] { regClock });
        var baselineImport = FirstProviderImportForBaseline(scope);
        return new FixtureContext
        {
            FrozenAppendixPath = AppendixPath,
            FrozenAppendixSha256 = ExpectedAppendixSha256,
            Scope = scope,
            Selection = selection,
            Terms = terms,
            MandateId = initiation.GetProperty("mandateId").GetString()!,
            InitiationId = initiation.GetProperty("initiationId").GetString()!,
            OperationId = attempt.GetProperty("operationId").GetString()!,
            RequestId = attempt.GetProperty("requestId").GetString()!,
            Revision = attempt.GetProperty("revision").GetInt32(),
            Challenge = attempt.GetProperty("challenge").GetString()!,
            IssuedAt = attempt.GetProperty("issuedAt").GetInt64(),
            ExpiresAt = attempt.GetProperty("expiresAt").GetInt64(),
            CredentialId = enrollment.GetProperty("credentialId").GetString()!,
            Epoch = enrollment.GetProperty("epoch").GetInt32(),
            KeyRef = enrollment.GetProperty("keyRef").GetString()!,
            PriorPaymentCounter = (uint)input.GetProperty("priorPaymentCounter").GetInt32(),
            AcceptedCounter = root.GetProperty("records").GetProperty("replay").GetProperty("acceptedCounter").GetUInt32(),
            MethodAppPoint = root.GetProperty("records").GetProperty("method").GetProperty("appPoint").GetString()!,
            PinnedKeys = pinned,
            Grants = PositiveGrantsForTest(scope),
            Policy = policy,
            Trust = trust,
            Status = status,
            Time = time,
            ProviderImport = baselineImport,
            // S3D1: baseline actual prefix is the same first record with
            // exact preprovisioned bytes, not the model placeholder trio.
            ProviderImportPrefix = new[] { baselineImport },
            StoredIntent = Token("Intent"),
            StoredBegin = Token("ReviewBegin"),
            StoredCapabilities = Token("Capabilities"),
            StoredFloorCanonical = CanonicalFloorJson(),
            StoredQualificationCanonical = CanonicalQualificationJson(),
            StoredEnrollmentRecordCanonical = CanonicalEnrollmentRecordJson(),
            StoredEnrollmentStart = Token("EnrollmentStart"),
            StoredEnrollmentGrant = Token("EnrollmentGrant"),
            StoredMethodCanonical = CanonicalMethodJson(),
            EnrollmentRecordId = root.GetProperty("records").GetProperty("enrollment").GetProperty("id").GetString()!,
            ProviderOriginal = ProviderOriginalsForTest()[0],
            AcceptanceOrder = 19,
            RegistrationHistory = history,
        };
    }

    /// <summary>Test-data clock helper: returns a copy of the supplied
    /// snapshot with every event clock shifted by <paramref name="deltaMs"/>.
    /// Clock values are fixture test data, never wall-clock instructions.</summary>
    public static FixtureTimeSnapshot ShiftClock(FixtureTimeSnapshot snapshot, long deltaMs)
    {
        static Dictionary<string, FixtureClockInterval> Shift(IReadOnlyDictionary<string, FixtureClockInterval> src, long d)
        {
            var dst = new Dictionary<string, FixtureClockInterval>(StringComparer.Ordinal);
            foreach (var kv in src) dst[kv.Key] = new FixtureClockInterval(kv.Value.SourceId, kv.Value.LoMs + d, kv.Value.HiMs + d);
            return dst;
        }
        return new FixtureTimeSnapshot(Shift(snapshot.BankEvents, deltaMs), Shift(snapshot.ResolverEvents, deltaMs));
    }

    /// <summary>Clone cases: parses the positive frame JSON and reserializes
    /// with the outer v field replaced, without touching nested Evidence.
    /// Produces a well-framed shape with an unknown outer version.</summary>
    public byte[] BuildFrameWithOuterVersion(int version)
    {
        var frame = BuildPositiveCompleteFrame();
        using var doc = JsonDocument.Parse(frame);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.NameEquals("v")) { w.WriteNumber("v", version); continue; }
                w.WritePropertyName(p.Name);
                WriteOrdinal(w, p.Value);
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>Well-framed frame whose nested Evidence manifest methodVersion
    /// is unknown. Framing stays canonical; only the selected method version
    /// is unrecognized (see plan: unknown version/method = Unsupported).</summary>
    public byte[] BuildFrameWithUnknownManifestMethodVersion()
    {
        var evidence = BuildCanonicalEvidence();
        using var doc = JsonDocument.Parse(evidence);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.NameEquals("manifest"))
                {
                    w.WritePropertyName("manifest");
                    w.WriteStartObject();
                    foreach (var mp in p.Value.EnumerateObject())
                    {
                        if (mp.NameEquals("methodVersion")) { w.WriteNumber("methodVersion", 99); continue; }
                        w.WritePropertyName(mp.Name);
                        WriteOrdinal(w, mp.Value);
                    }
                    w.WriteEndObject();
                }
                else if (p.NameEquals("decision") || p.NameEquals("intent") || p.NameEquals("proofs") || p.NameEquals("receipt") || p.NameEquals("review") || p.NameEquals("v"))
                {
                    w.WritePropertyName(p.Name);
                    WriteOrdinal(w, p.Value);
                }
            }
            w.WriteEndObject();
        }
        var mutatedEvidence = ms.ToArray();
        using var frameMs = new MemoryStream();
        using (var fw = new Utf8JsonWriter(frameMs, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            fw.WriteStartObject();
            fw.WritePropertyName("evidence");
            fw.WriteRawValue(Encoding.UTF8.GetString(mutatedEvidence));
            fw.WriteString("requestId", "fixture-request");
            fw.WriteString("status", "complete");
            fw.WriteNumber("v", 1);
            fw.WriteEndObject();
        }
        return frameMs.ToArray();
    }

    /// <summary>Raw complete-frame bytes with a duplicated decoded property
    /// at the root (requestId written twice). Intentionally noncanonical:
    /// v5 framing rejects noncanonical bytes before any semantic check.</summary>
    public byte[] BuildFrameWithDuplicateRootProperty()
    {
        var evidence = BuildCanonicalEvidence();
        var evidenceJson = Encoding.UTF8.GetString(evidence);
        var raw = "{\"evidence\":" + evidenceJson + ",\"requestId\":\"fixture-request\",\"requestId\":\"fixture-request\",\"status\":\"complete\",\"v\":1}";
        return Encoding.UTF8.GetBytes(raw);
    }

    /// <summary>Raw complete-frame bytes with the requestId string replaced by
    /// a noncanonical base64url value (standard base64 characters, padded).
    /// Semantic value is unchanged; the encoding is what violates framing.</summary>
    public byte[] BuildFrameWithNoncanonicalBase64Url()
    {
        var evidence = BuildCanonicalEvidence();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WritePropertyName("evidence");
            w.WriteRawValue(Encoding.UTF8.GetString(evidence));
            // '+' and '/' with padding are not base64url.
            w.WriteString("requestId", "Zm94dHVyZS1yZXF1ZXN0+/==");
            w.WriteString("status", "complete");
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>Well-framed outer version 99 wrapped around bytes that are
    /// also malformed at the common framing layer (duplicate root key).
    /// Framing precedence means Invalid, not Unsupported.</summary>
    public byte[] BuildMalformedSiblingOfUnknownVersionFrame()
    {
        var evidence = BuildCanonicalEvidence();
        var evidenceJson = Encoding.UTF8.GetString(evidence);
        var raw = "{\"evidence\":" + evidenceJson + ",\"requestId\":\"fixture-request\",\"requestId\":\"fixture-request\",\"status\":\"complete\",\"v\":99}";
        return Encoding.UTF8.GetBytes(raw);
    }

    /// <summary>Frame whose nested Evidence slot length is wrong. Framing of
    /// common slot lengths fails before binding checks (Invalid).</summary>
    public byte[] BuildFrameWithWrongSlotLength()
    {
        var evidence = BuildCanonicalEvidence();
        using var doc = JsonDocument.Parse(evidence);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.NameEquals("manifest"))
                {
                    w.WritePropertyName("manifest");
                    w.WriteStartObject();
                    foreach (var mp in p.Value.EnumerateObject())
                    {
                        if (mp.NameEquals("slots"))
                        {
                            w.WritePropertyName("slots");
                            w.WriteStartArray();
                            foreach (var slot in mp.Value.EnumerateArray())
                            {
                                w.WriteStartObject();
                                foreach (var sp in slot.EnumerateObject())
                                {
                                    if (sp.NameEquals("length")) { w.WriteNumber("length", 1); continue; }
                                    w.WritePropertyName(sp.Name);
                                    WriteOrdinal(w, sp.Value);
                                }
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        }
                        else { w.WritePropertyName(mp.Name); WriteOrdinal(w, mp.Value); }
                    }
                    w.WriteEndObject();
                }
                else { w.WritePropertyName(p.Name); WriteOrdinal(w, p.Value); }
            }
            w.WriteEndObject();
        }
        var mutatedEvidence = ms.ToArray();
        using var frameMs = new MemoryStream();
        using (var fw = new Utf8JsonWriter(frameMs, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            fw.WriteStartObject();
            fw.WritePropertyName("evidence");
            fw.WriteRawValue(Encoding.UTF8.GetString(mutatedEvidence));
            fw.WriteString("requestId", "fixture-request");
            fw.WriteString("status", "complete");
            fw.WriteNumber("v", 1);
            fw.WriteEndObject();
        }
        return frameMs.ToArray();
    }

    /// <summary>Frame whose outer v field is a string instead of an unsigned
    /// integer. Wrong common field type is Invalid, not Unsupported.</summary>
    public byte[] BuildFrameWithWrongFieldType()
    {
        var evidence = BuildCanonicalEvidence();
        var evidenceJson = Encoding.UTF8.GetString(evidence);
        var raw = "{\"evidence\":" + evidenceJson + ",\"requestId\":\"fixture-request\",\"status\":\"complete\",\"v\":\"1\"}";
        return Encoding.UTF8.GetBytes(raw);
    }

    /// <summary>Well-framed test-only framing fixture whose unknown method
    /// selector is consistent across every known token payload and the
    /// manifest: the Invalid v1 originals are re-encoded with
    /// method/methodVersion=99 throughout, with no valid signatures. It
    /// exists only to prove Unsupported reaches the dispatch boundary with
    /// a consistent unknown selector. Framing (3-segment canonical
    /// base64url, JCS-shaped payloads, slot/proof lengths) is preserved.</summary>
    public byte[] BuildFrameWithConsistentUnknownMethodVersion()
    {
        static string WithMethodVersion99(string token)
        {
            var segments = token.Split('.');
            var payload = JsonDocument.Parse(Base64UrlDecode(segments[1]));
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                var replaced = ReplacedSelection(payload.RootElement.GetRawText());
                WriteOrdinal(w, replaced);
            }
            var encoded = Base64UrlEncode(ms.ToArray());
            return segments[0] + "." + encoded + "." + segments[2];
        }

        static JsonElement ReplacedSelection(string raw)
        {
            using var doc = JsonDocument.Parse(raw);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.NameEquals("attempt"))
                    {
                        w.WritePropertyName("attempt");
                        w.WriteStartObject();
                        foreach (var ap in p.Value.EnumerateObject())
                        {
                            if (ap.NameEquals("selection"))
                            {
                                w.WritePropertyName("selection");
                                w.WriteStartObject();
                                foreach (var sp in ap.Value.EnumerateObject())
                                {
                                    if (sp.NameEquals("methodVersion")) { w.WriteNumber("methodVersion", 99); continue; }
                                    w.WritePropertyName(sp.Name);
                                    WriteOrdinal(w, sp.Value);
                                }
                                w.WriteEndObject();
                            }
                            else { w.WritePropertyName(ap.Name); WriteOrdinal(w, ap.Value); }
                        }
                        w.WriteEndObject();
                    }
                    else { w.WritePropertyName(p.Name); WriteOrdinal(w, p.Value); }
                }
                w.WriteEndObject();
            }
            return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
        }

        static byte[] Base64UrlDecode(string segment)
        {
            var padded = segment.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            return Convert.FromBase64String(padded);
        }

        static string Base64UrlEncode(byte[] bytes) =>
            Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var positive = JsonDocument.Parse(BuildCanonicalEvidence());
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var p in positive.RootElement.EnumerateObject())
            {
                if (p.NameEquals("manifest"))
                {
                    w.WritePropertyName("manifest");
                    w.WriteStartObject();
                    foreach (var mp in p.Value.EnumerateObject())
                    {
                        if (mp.NameEquals("methodVersion")) { w.WriteNumber("methodVersion", 99); continue; }
                        w.WritePropertyName(mp.Name);
                        WriteOrdinal(w, mp.Value);
                    }
                    w.WriteEndObject();
                }
                else if (p.NameEquals("intent") || p.NameEquals("decision") || p.NameEquals("review") || p.NameEquals("receipt"))
                {
                    w.WriteString(p.Name, WithMethodVersion99(p.Value.GetString()!));
                }
                else { w.WritePropertyName(p.Name); WriteOrdinal(w, p.Value); }
            }
            w.WriteEndObject();
        }

        var mutatedEvidence = ms.ToArray();
        using var frameMs = new MemoryStream();
        using (var fw = new Utf8JsonWriter(frameMs, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            fw.WriteStartObject();
            fw.WritePropertyName("evidence");
            fw.WriteRawValue(Encoding.UTF8.GetString(mutatedEvidence));
            fw.WriteString("requestId", "fixture-request");
            fw.WriteString("status", "complete");
            fw.WriteNumber("v", 1);
            fw.WriteEndObject();
        }
        return frameMs.ToArray();
    }

}
