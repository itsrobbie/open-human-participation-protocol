using System.Text;
using System.Text.Json;
using OHPP.OfflineStrictIntegration;

namespace Bank.Tests.OfflineStrict;

/// <summary>Unit 1 fixture-only payment method ohpp.test-bank-v5-frame v1.
/// Proof is a bounded Ed25519 JWS (typ ohpp.test-bank-v5-frame.v1) over JCS
/// {v,ref,binding,method,bankAttempt,decision,decisionTime[,frame]}.
/// Approve carries only frame (base64url original complete v5 frame); decline
/// carries none. Caps: header 256, payload 24KiB, compact 36KiB, frame 16KiB.
/// Establishes zero v5 claims and zero posting authority; Bank re-verifies
/// the originals under its held authority.</summary>
public static class StrictPaymentFrameMethod
{
    public const string MethodId = "ohpp.test-bank-v5-frame";
    public const string ProfileId = "ohpp.test-bank-payment";
    public const string ActionTypeId = "ohpp.test-bank-intent";
    public const string ProducerKid = "bank-frame-producer-1";
    public const string ProducerPrincipal = "fixture-bank-producer";
    public const string ScopedSubmitGrant = "submit:ohpp.test-bank-v5-frame:v1";
    public const string Typ = "ohpp.test-bank-v5-frame.v1";
    public const string AttemptDomain = "ohpp.test-bank-v5-frame.1.attempt";
    public const int MaxHeaderBytes = 256;
    public const int MaxPayloadBytes = 24 * 1024;
    public const int MaxCompactBytes = 36 * 1024;
    public const int MaxFrameBytes = 16 * 1024;
    public static readonly string[] RequiredClaims = new[] { "action-reviewed", "decision-bound" };

    // Held expectations shared by resolver-side, SDK-side and producer-side
    // checks. Intent bytes / attempt canonical bytes are Bank-held originals,
    // never taken from the proof or the frame beyond equality checks.
    public sealed class Held
    {
        public required byte[] ExpectedIntentBytes;
        public required Dictionary<string, object?> ExpectedAttempt;
        public required long ExpectedOpened, ExpectedUntil;
        public string? ExpectedBinding;
        public required byte[] ExpectedProducerPub;
    }

    public sealed class Capture
    {
        public string? Decision;
        public string? ProofCommit;
        public byte[]? FrameBytes;
    }

    public static string AttemptCommitment(Dictionary<string, object?> attempt)
        => StrictJson.Commitment(AttemptDomain, StrictJson.Jcs(attempt));

    static Dictionary<string, object?> RefOf(Dictionary<string, object?> payload)
        => (Dictionary<string, object?>)payload["ref"]!;

    // ---- Producer ----
    public static string CreateProof(
        Dictionary<string, object?> refDict, string binding,
        string decision, long decisionTime,
        Dictionary<string, object?> bankAttempt,
        byte[]? frameBytes,
        string kid, byte[] privSeed32)
    {
        var payload = new Dictionary<string, object?>
        {
            ["v"] = 1L, ["ref"] = refDict, ["binding"] = binding,
            ["method"] = new Dictionary<string, object?> { ["id"] = MethodId, ["version"] = 1L },
            ["bankAttempt"] = AttemptCommitment(bankAttempt),
            ["decision"] = decision, ["decisionTime"] = decisionTime,
        };
        if (decision == "approve")
            payload["frame"] = StrictJson.B64uEncode(frameBytes ?? throw new ArgumentException("approve requires frame"));
        var header = new Dictionary<string, object?> { ["alg"] = "Ed25519", ["kid"] = kid, ["typ"] = Typ };
        var h = StrictJson.B64uEncode(StrictJson.Jcs(header));
        var pl = StrictJson.B64uEncode(StrictJson.Jcs(payload));
        var signingInput = h + "." + pl;
        var sig = StrictEd25519.Sign(privSeed32, Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + StrictJson.B64uEncode(sig);
    }

    public static Dictionary<string, object?>? ParsePayload(byte[] proof)
    {
        try
        {
            var s = Encoding.ASCII.GetString(proof);
            if (s.Length > MaxCompactBytes) return null;
            var parts = s.Split('.');
            if (parts.Length != 3) return null;
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            if (payloadBytes.Length > MaxPayloadBytes) return null;
            using var doc = JsonDocument.Parse(payloadBytes);
            return StrictJson.Obj(doc.RootElement);
        }
        catch { return null; }
    }

    public static string? ProofKidOrNull(byte[] proof)
    {
        try
        {
            var s = Encoding.ASCII.GetString(proof);
            var parts = s.Split('.');
            if (parts.Length != 3) return null;
            var hb = StrictJson.B64uDecodeStrict(parts[0]);
            using var d = JsonDocument.Parse(hb);
            return d.RootElement.GetProperty("kid").GetString();
        }
        catch { return null; }
    }

    // ---- Shared strict checks. Returns decision on success, else "E06"/"E11". ----
    static string CheckCommon(byte[] proofBytes, Held held, string? expectedBinding, long? acceptanceOverride, out string? decision, out byte[]? frameBytes)
    {
        decision = null; frameBytes = null;
        try
        {
            var s = Encoding.ASCII.GetString(proofBytes);
            if (s.Length > MaxCompactBytes) return "E06";
            var parts = s.Split('.');
            if (parts.Length != 3) return "E06";
            var headerBytes = StrictJson.B64uDecodeStrict(parts[0]);
            if (headerBytes.Length < 1 || headerBytes.Length > MaxHeaderBytes) return "E06";
            StrictJson.RequireCanonical(headerBytes);
            using var hdoc = JsonDocument.Parse(headerBytes);
            StrictJson.RequireExactKeys(hdoc.RootElement, "alg", "kid", "typ");
            if (hdoc.RootElement.GetProperty("alg").GetString() != "Ed25519") return "E06";
            if (hdoc.RootElement.GetProperty("kid").GetString() != ProducerKid) return "E06";
            if (hdoc.RootElement.GetProperty("typ").GetString() != Typ) return "E06";
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            if (payloadBytes.Length < 1 || payloadBytes.Length > MaxPayloadBytes) return "E06";
            StrictJson.RequireCanonical(payloadBytes);
            using var pdoc = JsonDocument.Parse(payloadBytes);
            var root = pdoc.RootElement;
            var dec = root.GetProperty("decision").GetString();
            if (dec != "approve" && dec != "decline") return "E06";
            if (dec == "approve")
                StrictJson.RequireExactKeys(root, "v", "ref", "binding", "method", "bankAttempt", "decision", "decisionTime", "frame");
            else
                StrictJson.RequireExactKeys(root, "v", "ref", "binding", "method", "bankAttempt", "decision", "decisionTime");
            if (root.GetProperty("v").GetInt64() != 1) return "E06";
            var binding = root.GetProperty("binding").GetString();
            if (expectedBinding != null && binding != expectedBinding) return "E06";
            var m = root.GetProperty("method");
            StrictJson.RequireExactKeys(m, "id", "version");
            if (m.GetProperty("id").GetString() != MethodId || m.GetProperty("version").GetInt64() != 1) return "E11";
            if (root.GetProperty("bankAttempt").GetString() != AttemptCommitment(held.ExpectedAttempt)) return "E06";
            var dt = root.GetProperty("decisionTime").GetInt64();
            var acceptance = acceptanceOverride ?? dt;
            if (!(held.ExpectedOpened <= dt && dt <= acceptance)) return "E06";
            if (acceptance >= held.ExpectedUntil) return "E06";
            var sig = StrictJson.B64uDecodeStrict(parts[2]);
            if (sig.Length != 64) return "E06";
            if (!StrictEd25519.VerifyStrict(held.ExpectedProducerPub, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig)) return "E06";
            if (dec == "approve")
            {
                frameBytes = StrictJson.B64uDecodeStrict(root.GetProperty("frame").GetString()!);
                if (frameBytes.Length < 1 || frameBytes.Length > MaxFrameBytes) return "E06";
                var link = CheckFrameLinks(frameBytes, held, root.GetProperty("ref"));
                if (link != "ok") return "E06";
            }
            decision = dec;
            return "ok";
        }
        catch { return "E06"; }
    }

    // Frame must contain the exact held Intent and its enclosed Attempt must
    // equal the held attempt; inner decision choice must be confirm.
    static string CheckFrameLinks(byte[] frameBytes, Held held, JsonElement proofRef)
    {
        try
        {
            StrictJson.RequireCanonical(frameBytes);
            using var fdoc = JsonDocument.Parse(frameBytes);
            var froot = fdoc.RootElement;
            StrictJson.RequireExactKeys(froot, "evidence", "requestId", "status", "v");
            if (froot.GetProperty("v").GetInt64() != 1 || froot.GetProperty("status").GetString() != "complete") return "E06";
            var evEl = froot.GetProperty("evidence");
            JsonElement ev;
            if (evEl.ValueKind == JsonValueKind.Object) ev = evEl.Clone();
            else
            {
                var evBytes = StrictJson.B64uDecodeStrict(evEl.GetString()!);
                StrictJson.RequireCanonical(evBytes);
                using var edoc = JsonDocument.Parse(evBytes);
                ev = edoc.RootElement.Clone();
            }
            StrictJson.RequireExactKeys(ev, "decision", "intent", "manifest", "proofs", "receipt", "review", "v");
            if (ev.GetProperty("v").GetInt64() != 1) return "E06";
            var intent = ev.GetProperty("intent").GetString()!;
            if (!string.Equals(intent, Encoding.ASCII.GetString(held.ExpectedIntentBytes), StringComparison.Ordinal)) return "E06";
            var proofs = ev.GetProperty("proofs");
            if (proofs.GetArrayLength() != 1) return "E06";
            // Enclosed Attempt from the held Intent payload (independent of frame claims).
            var attemptFromIntent = AttemptFromIntent(held.ExpectedIntentBytes);
            if (attemptFromIntent == null) return "E06";
            if (!StrictJson.Jcs(attemptFromIntent).AsSpan().SequenceEqual(StrictJson.Jcs(held.ExpectedAttempt))) return "E06";
            // Inner decision choice must agree with the outer approve, and its
            // attempt must also equal the held attempt.
            var intentDigest = StrictJson.Commitment("ohpp.pc1.intent", held.ExpectedIntentBytes);
            var decToken = ev.GetProperty("decision").GetString()!;
            var decPayload = PayloadOf(decToken);
            if (decPayload == null || decPayload!.Value.GetProperty("intentDigest").GetString() != intentDigest) return "E06";
            var receiptPayload = PayloadOf(ev.GetProperty("receipt").GetString()!);
            if (receiptPayload == null || receiptPayload!.Value.GetProperty("intentDigest").GetString() != intentDigest) return "E06";
            if (decPayload == null || decPayload!.Value.GetProperty("choice").GetString() != "confirm") return "E06";
            if (decPayload!.Value.TryGetProperty("attempt", out var decAttempt))
            {
                var decAttemptDict = StrictJson.Obj(decAttempt);
                if (!StrictJson.Jcs(decAttemptDict).AsSpan().SequenceEqual(StrictJson.Jcs(held.ExpectedAttempt))) return "E06";
            }
            else return "E06";
            return "ok";
        }
        catch { return "E06"; }
    }

    public static JsonElement? PayloadOf(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return null;
            var pb = StrictJson.B64uDecodeStrict(parts[1]);
            using var d = JsonDocument.Parse(pb);
            return d.RootElement.Clone();
        }
        catch { return null; }
    }

    public static Dictionary<string, object?>? AttemptFromIntent(byte[] intentBytes)
    {
        var payload = PayloadOf(Encoding.ASCII.GetString(intentBytes));
        if (payload == null || !payload!.Value.TryGetProperty("attempt", out var att)) return null;
        return StrictJson.Obj(att);
    }

    // ---- Resolver-side verification ----
    public static string VerifyForResolver(byte[] proofBytes, Held held, string expectedBinding, long acceptance)
    {
        var verdict = CheckCommon(proofBytes, held, expectedBinding, acceptance, out _, out _);
        return verdict;
    }

    // ---- SDK-side verification (sole capture point for Bank delivery) ----
    public static OHPP.Sdk.EvidenceMethodReport VerifyForSdk(
        OHPP.Protocol.Models.EvidenceMethodDescriptor descriptor,
        ReadOnlySpan<byte> expectedContext,
        ReadOnlySpan<byte> originalBytes,
        DateTimeOffset referenceTime,
        Held held, Capture capture)
    {
        capture.Decision = null; capture.ProofCommit = null; capture.FrameBytes = null;
        try
        {
            if (descriptor.Profile.Id != ProfileId || descriptor.Method.Id != MethodId)
                return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Unsupported);
            // Recompute binding from the held preimage and require agreement
            // with the proof claim (checked inside CheckCommon via expectedBinding).
            string recomputed;
            JsonElement ctxRef = default, ctxMethod = default;
            using (var cdoc = JsonDocument.Parse(expectedContext.ToArray()))
            {
                recomputed = StrictJson.Commitment("ohpp.strict.1.binding", StrictJson.JcsElement(cdoc.RootElement));
                ctxRef = cdoc.RootElement.GetProperty("ref").Clone();
                ctxMethod = cdoc.RootElement.GetProperty("method").Clone();
            }
            var verdict = CheckCommon(originalBytes.ToArray(), held, recomputed, referenceTime.ToUnixTimeSeconds(), out var decision, out var frameBytes);
            if (verdict == "E11") return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Unsupported);
            if (verdict != "ok") return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
            // Proof ref/method must equal preimage ref/method exactly.
            var payload = ParsePayload(originalBytes.ToArray());
            if (payload == null) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
            if (payload["ref"] is not Dictionary<string, object?> proofRef) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
            if (!StrictJson.Jcs(proofRef).AsSpan().SequenceEqual(StrictJson.JcsElement(ctxRef))) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
            var proofMethod = payload["method"] as Dictionary<string, object?>;
            if (proofMethod == null || !StrictJson.Jcs(proofMethod).AsSpan().SequenceEqual(StrictJson.JcsElement(ctxMethod))) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
            capture.Decision = decision;
            capture.ProofCommit = StrictJson.Commitment("ohpp.strict.1.proof", originalBytes.ToArray());
            capture.FrameBytes = frameBytes;
            var claims = new List<OHPP.Protocol.Models.VerifiedEvidenceClaim>
            {
                new("decision-bound", ProducerPrincipal, "synthetic bound choice only"),
            };
            if (decision == "approve") claims.Add(new OHPP.Protocol.Models.VerifiedEvidenceClaim("action-reviewed", ProducerPrincipal, "simulated review only"));
            return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Checked, claims);
        }
        catch { return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Invalid); }
    }
}
