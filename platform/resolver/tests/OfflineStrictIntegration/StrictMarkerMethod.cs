using System.Text;
using System.Text.Json;

namespace OHPP.OfflineStrictIntegration;

/// <summary>ST-17 synthetic marker method: ohpp.test-signed-review v1 (+alt v1 shape checks).
/// Proof is compact JWS Ed25519 over JCS payload {v,ref,binding,method,decision,decisionTime,reviewed}.</summary>
public static class StrictMarkerMethod
{
    public const string MethodId = "ohpp.test-signed-review";
    public const string AltMethodId = "ohpp.test-alt-review";
    public const string ActionTypeId = "ohpp.test-marker";
    public const string ProfileId = "ohpp.strict-decision";
    public const string ProducerPrincipal = "fixture-attester";
    public const string ProducerKid = "at-proof-test";

    public static (string Id, long Version) Method = (MethodId, 1L);
    public static (string Id, long Version) Profile = (ProfileId, 1L);
    public static (string Id, long Version) ActionType = (ActionTypeId, 1L);
    public static string[] RequiredClaims = new[] { "action-reviewed", "decision-bound" };

    public static byte[] MarkerAction(string kind, string name, string value)
        => StrictJson.Jcs(new Dictionary<string, object?> { ["kind"] = kind, ["name"] = name, ["value"] = value });

    public static void ValidateMarkerAction(ReadOnlySpan<byte> bytes)
    {
        StrictJson.RequireCanonical(bytes);
        using var doc = JsonDocument.Parse(bytes.ToArray());
        StrictJson.RequireExactKeys(doc.RootElement, "kind", "name", "value");
        if (doc.RootElement.GetProperty("kind").GetString() != "set-marker") throw new StrictJson.CanonException("kind");
        if (!StrictJson.IsId(doc.RootElement.GetProperty("name").GetString()!)) throw new StrictJson.CanonException("name");
        if (!StrictJson.IsId(doc.RootElement.GetProperty("value").GetString()!)) throw new StrictJson.CanonException("value");
    }

    public static Dictionary<string, object?>? ParseProof(ReadOnlySpan<byte> proof)
    {
        try
        {
            var s = Encoding.ASCII.GetString(proof);
            if (s.Length > 4096) return null;
            var parts = s.Split('.');
            if (parts.Length != 3) return null;
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            if (payloadBytes.Length > 2048) return null;
            using var doc = JsonDocument.Parse(payloadBytes);
            return StrictJson.Obj(doc.RootElement);
        }
        catch { return null; }
    }

    public static string CreateProof(
        Dictionary<string, object?> refDict, string binding, (string Id, long Version) method,
        string decision, long decisionTime, bool reviewed, string kid, byte[] privSeed32)
    {
        var typ = method.Id == AltMethodId ? "ohpp.test-alt-review.v1" : "ohpp.test-signed-review.v1";
        var header = new Dictionary<string, object?> { ["alg"] = "Ed25519", ["kid"] = kid, ["typ"] = typ };
        var payload = new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = refDict, ["binding"] = binding,
            ["method"] = new Dictionary<string, object?> { ["id"] = method.Id, ["version"] = method.Version },
            ["decision"] = decision, ["decisionTime"] = decisionTime, ["reviewed"] = reviewed };
        var h = StrictJson.B64uEncode(StrictJson.Jcs(header));
        var pl = StrictJson.B64uEncode(StrictJson.Jcs(payload));
        var signingInput = h + "." + pl;
        var sig = StrictEd25519.Sign(privSeed32, Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + StrictJson.B64uEncode(sig);
    }

    /// <summary>Resolver-side verification: returns "ok" | "E06"|"E11"|"E09". Checks header,
    /// payload binding/decision/time/pinned producer signature with strict Ed25519.</summary>
    public static string VerifyProofForResolver(StrictResolverState st, StrictResolverState.StoredOperation stored, byte[] proofBytes, byte[] expectedProducerPub)
    {
        try
        {
            var s = Encoding.ASCII.GetString(proofBytes);
            if (s.Length > 4096) return "E06";
            var parts = s.Split('.');
            if (parts.Length != 3) return "E06";
            var headerBytes = StrictJson.B64uDecodeStrict(parts[0]);
            if (headerBytes.Length > 256) return "E06";
            StrictJson.RequireCanonical(headerBytes);
            using var hdoc = JsonDocument.Parse(headerBytes);
            StrictJson.RequireExactKeys(hdoc.RootElement, "alg", "kid", "typ");
            if (hdoc.RootElement.GetProperty("alg").GetString() != "Ed25519") return "E06";
            if (hdoc.RootElement.GetProperty("kid").GetString() != ProducerKid) return "E06";
            var typ = hdoc.RootElement.GetProperty("typ").GetString();
            var expectTyp = stored.MethodId == AltMethodId ? "ohpp.test-alt-review.v1" : "ohpp.test-signed-review.v1";
            if (typ != expectTyp) return "E06";
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            if (payloadBytes.Length > 2048) return "E06";
            StrictJson.RequireCanonical(payloadBytes);
            using var pdoc = JsonDocument.Parse(payloadBytes);
            StrictJson.RequireExactKeys(pdoc.RootElement, "v", "ref", "binding", "method", "decision", "decisionTime", "reviewed");
            if (pdoc.RootElement.GetProperty("v").GetInt64() != 1) return "E06";
            if (pdoc.RootElement.GetProperty("binding").GetString() != stored.Binding) return "E06";
            var methodEl = pdoc.RootElement.GetProperty("method");
            if (methodEl.GetProperty("id").GetString() != stored.MethodId || methodEl.GetProperty("version").GetInt64() != stored.MethodVersion) return "E11";
            var decision = pdoc.RootElement.GetProperty("decision").GetString();
            if (decision != "approve" && decision != "decline") return "E06";
            long dt = pdoc.RootElement.GetProperty("decisionTime").GetInt64();
            // Require opened <= decisionTime <= acceptance < until. Pending attempts
            // use Resolver receipt now; recorded duplicates use the stored close time,
            // so an exact duplicate stays verifiable after Resolver time advances.
            long acceptance = stored.ClosedOrNow(st);
            if (!(stored.Opened <= dt && dt <= acceptance && acceptance < stored.Until)) return "E06";
            var sig = StrictJson.B64uDecodeStrict(parts[2]);
            if (sig.Length != 64) return "E06";
            var signingInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            if (!StrictEd25519.VerifyStrict(expectedProducerPub, signingInput, sig)) return "E06";
            _ = pdoc.RootElement.GetProperty("reviewed").GetBoolean();
            return "ok";
        }
        catch { return "E06"; }
    }

    public static string? ProofKidOrNull(ReadOnlySpan<byte> proof)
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

    public sealed class CheckedCapture { public string? Decision; public string? ProofCommit; }

    /// <summary>Requester-side SDK verifier delegate body. expectedContext is the exact
    /// binding-preimage JCS bytes (ST-18). Checked decision/commitment are captured
    /// per-invocation into the supplied capture object (never static state).</summary>

    public static OHPP.Sdk.EvidenceMethodReport VerifyForSdk(
        OHPP.Protocol.Models.EvidenceMethodDescriptor descriptor,
        ReadOnlySpan<byte> expectedContext,
        ReadOnlySpan<byte> originalBytes,
        DateTimeOffset referenceTime,
        byte[] expectedProducerPub,
        string expectedBinding,
        long expectedOpened, long expectedUntil,
        CheckedCapture capture)
    {
        capture.Decision = null; capture.ProofCommit = null;
        try
        {
            if (descriptor.Profile.Id != ProfileId || descriptor.Method.Id != MethodId) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Unsupported);
            var s = Encoding.ASCII.GetString(originalBytes);
            if (s.Length > 4096) return Inv();
            var parts = s.Split('.');
            if (parts.Length != 3) return Inv();
            var headerBytes = StrictJson.B64uDecodeStrict(parts[0]);
            if (headerBytes.Length > 256) return Inv();
            StrictJson.RequireCanonical(headerBytes);
            using var hdoc = JsonDocument.Parse(headerBytes);
            StrictJson.RequireExactKeys(hdoc.RootElement, "alg", "kid", "typ");
            if (hdoc.RootElement.GetProperty("alg").GetString() != "Ed25519" || hdoc.RootElement.GetProperty("kid").GetString() != ProducerKid) return Inv();
            if (hdoc.RootElement.GetProperty("typ").GetString() != "ohpp.test-signed-review.v1") return Inv();
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            if (payloadBytes.Length > 2048) return Inv();
            StrictJson.RequireCanonical(payloadBytes);
            using var pdoc = JsonDocument.Parse(payloadBytes);
            StrictJson.RequireExactKeys(pdoc.RootElement, "v", "ref", "binding", "method", "decision", "decisionTime", "reviewed");
            if (pdoc.RootElement.GetProperty("v").GetInt64() != 1) return Inv();
            if (pdoc.RootElement.GetProperty("binding").GetString() != expectedBinding) return Inv();
            // Reconstruct binding from expectedContext preimage {v,ref,commit,offer,open,method,opened,until}
            // and require it to equal both the proof binding claim and the expected binding.
            {
                using var cdoc = JsonDocument.Parse(expectedContext.ToArray());
                var recomputed = StrictJson.Commitment("ohpp.strict.1.binding", StrictJson.JcsElement(cdoc.RootElement));
                if (recomputed != expectedBinding) return Inv();
                // Proof Ref must equal preimage Ref exactly (canonical bytes).
                var proofRefBytes = StrictJson.JcsElement(pdoc.RootElement.GetProperty("ref"));
                var ctxRefBytes = StrictJson.JcsElement(cdoc.RootElement.GetProperty("ref"));
                if (!proofRefBytes.AsSpan().SequenceEqual(ctxRefBytes)) return Inv();
                // Proof method must equal preimage method.
                var proofMethBytes = StrictJson.JcsElement(pdoc.RootElement.GetProperty("method"));
                var ctxMethBytes = StrictJson.JcsElement(cdoc.RootElement.GetProperty("method"));
                if (!proofMethBytes.AsSpan().SequenceEqual(ctxMethBytes)) return Inv();
            }
            var m = pdoc.RootElement.GetProperty("method");
            if (m.GetProperty("id").GetString() != MethodId || m.GetProperty("version").GetInt64() != 1) return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Unsupported);
            var decision = pdoc.RootElement.GetProperty("decision").GetString();
            if (decision != "approve" && decision != "decline") return Inv();
            long dt = pdoc.RootElement.GetProperty("decisionTime").GetInt64();
            long refSec = referenceTime.ToUnixTimeSeconds();
            if (!(expectedOpened <= dt && dt <= refSec && refSec < expectedUntil)) return Inv();
            var sig = StrictJson.B64uDecodeStrict(parts[2]);
            if (sig.Length != 64) return Inv();
            if (!StrictEd25519.VerifyStrict(expectedProducerPub, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig)) return Inv();
            bool reviewed = pdoc.RootElement.GetProperty("reviewed").GetBoolean();
            var claims = new List<OHPP.Protocol.Models.VerifiedEvidenceClaim>
            {
                new("decision-bound", "fixture-attester", "synthetic bound choice only"),
            };
            if (reviewed) claims.Add(new OHPP.Protocol.Models.VerifiedEvidenceClaim("action-reviewed", "fixture-attester", "simulated review only"));
            capture.Decision = decision;
            capture.ProofCommit = StrictJson.Commitment("ohpp.strict.1.proof", originalBytes.ToArray());
            return new OHPP.Sdk.EvidenceMethodReport(OHPP.Sdk.EvidenceMethodReportStatus.Checked, claims);
        }
        catch { return Inv(); }
        static OHPP.Sdk.EvidenceMethodReport Inv() => new(OHPP.Sdk.EvidenceMethodReportStatus.Invalid);
    }
}

public static class StoredOperationExt
{
    public static long ClosedOrNow(this StrictResolverState.StoredOperation s, StrictResolverState st) => s.State == "recorded" ? s.Closed : st.Clock.Now;
}
