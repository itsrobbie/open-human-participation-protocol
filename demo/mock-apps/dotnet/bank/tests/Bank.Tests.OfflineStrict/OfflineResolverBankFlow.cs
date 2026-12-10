using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OHPP.OfflineStrictIntegration;
using OHPP.Protocol.Models;
using OHPP.Sdk;

namespace Bank.Tests.OfflineStrict;

/// <summary>Local fixture binding provisioned before Offer (plan step 4):
/// ties generic marker business identity + exact action to the full generic
/// tuple and to the exact Bank Scope, initiation digest, operation/request/
/// revision and expected complete frame. Controls delivery only; carries
/// zero Bank authority.</summary>
public sealed record FixtureBinding(
    string BusinessId,
    byte[] ActionBytes,
    string Requester, string Resolver, string Origin, string Scope, string Target, long Generation,
    string PolicyId, long PolicyVersion,
    // Bank side (held independently; generic proof never supplies these)
    string BankScopeKey, string InitiationDigestHex, string BankOperationId, string BankRequestId, int BankRevision)
{
    // Full eight-field Bank Scope receiver expectations (QA blocker 3).
    public required FixtureScope BankScope8;
    public required string ExpectedFrameSha256;
    public required string ExpectedTermsKey;
}

public sealed class OfflineResolverBankFlow : IDisposable
{
    public required string Dir;
    public required FrozenFixture Fixture;
    public required FixtureContext BankContext;
    public required StrictResolverState ResolverState;
    public required IHost Host;
    public required HttpClient Client;
    public required string Origin;
    public required byte[] RequesterPriv, RequesterPub, ResponsePub, ProducerPriv, ProducerPub, RelayPriv, RelayPub, BankTransportPriv, BankTransportPub;
    public required string RequesterKid, ResponseKid, RelayKid, BankKid;
    public required StrictClock RequesterClock;
    public FixtureBinding? Binding;
    public string? MarkerName;
    public Dictionary<string, string> MarkerWrites = new(StringComparer.Ordinal);
    public int BankIntakeCalls, BankPostCalls;
    public bool StageV5Frame = true;
    public bool WithholdV5EffectAuthority;
    public byte[]? RelaySigningPrivOverride;
    // One-shot fixture control: lose the first Bank ack after a committed debit.
    // The debit stays committed; the relay keeps the exact original and retries
    // through the authenticated relay delivery. Clears itself on use.
    public bool LoseFirstRelayAckAfterDebit;
    // QA-round script knobs (producer-side only; never authority).
    public string? ScriptedMarkerValueOverride;
    public bool ScriptReviewedFlag = true;
    // Independently held current policy input (nullable = unavailable). Bound to the
    // exact business id/principals/action/operation/method; evaluated at effect time
    // against the CHECKED decision/claims/proof commitment. Never derived from the
    // data being authorized (no circular compare).
    public sealed record HeldMarkerPolicy(string BusinessId, string Requester, string Resolver, string Scope, string Target, string ActionCommit, string OperationId, string MethodId, long MethodVersion, string DecisionRule);
    public HeldMarkerPolicy? CurrentMarkerPolicy;
    public bool CurrentMarkerPolicyExplicitlySet;
    public bool DenyPolicyRequested;
    public static HeldMarkerPolicy DenyCurrentMarkerPolicyFor(OfflineResolverBankFlow flow, string actionCommit, string opId)
        => new("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", actionCommit, opId, StrictMarkerMethod.MethodId, 1L, "deny");
    HeldMarkerPolicy DefaultPermitPolicy(string actionCommit, string opId)
        => new("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", actionCommit, opId, StrictMarkerMethod.MethodId, 1L, "permit-approve-only");
    // Relay-side ack verification: reconstruct expected ack from outstanding call +
    // authenticated result, verify actual Bank signature and exact call binding.
    public bool VerifyRelayAck(byte[] packet, byte[] sig, byte[] expectedPacket)
        => packet.AsSpan().SequenceEqual(expectedPacket) && VerifyBankAck(packet, sig);
    public byte[] ExpectedAckBytes(string callSha, string exchange, string frameSha, string acceptanceId, string outcomeStatus, string outcomeTokenSha)
        => StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.bank-ack", ["audience"] = "relay-resolver",
            ["callSha256"] = callSha, ["exchange"] = exchange, ["frameSha256"] = frameSha,
            ["acceptanceId"] = acceptanceId, ["outcomeStatus"] = outcomeStatus, ["outcomeTokenSha256"] = outcomeTokenSha,
            ["operation"] = BankContext.OperationId, ["request"] = BankContext.RequestId });
    public (byte[] Packet, byte[] Sig) MakePureBankAckFixture(bool forgedOutcome = false)
    {
        var packet = ExpectedAckBytes("pure-call-sha", "pure-exchange", HexSha256(Fixture.BuildPositiveCompleteFrame()), "pure-acceptance", forgedOutcome ? "invalid" : "posted", "pure-outcome-sha");
        return (packet, StrictEd25519.Sign(BankTransportPriv, packet));
    }
    public byte[] ExpectedAckForPureFixture()
        => ExpectedAckBytes("pure-call-sha", "pure-exchange", HexSha256(Fixture.BuildPositiveCompleteFrame()), "pure-acceptance", "posted", "pure-outcome-sha");
    // Residual 4: persisted IntakeBytes (base64 in GateSnapshot) byte-equal to held frozen frame.
    public bool RetainedIntakeMatchesFrozen() => RetainedIntakeMatchesFrozenViaGate(null);
    public bool RetainedIntakeMatchesFrozen(StrictPaymentGate gate) => RetainedIntakeMatchesFrozenViaGate(gate);
    bool RetainedIntakeMatchesFrozenViaGate(StrictPaymentGate? gate)
    {
        StrictPaymentGate? owned = gate;
        bool owns = false;
        try
        {
            owned ??= new StrictPaymentGate(Dir, BankContext); owns = gate == null;
            var snap = owned.ReadSnapshotGateForTest();
            if (snap == null || string.IsNullOrWhiteSpace(snap.IntakeBytes)) return false;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(snap.IntakeBytes); } catch { return false; }
            return decoded.AsSpan().SequenceEqual(Fixture.BuildPositiveCompleteFrame());
        }
        finally { if (owns) owned?.Dispose(); }
    }
    // Exact retry through the authenticated RelayDeliverToBank seam (QA residual 3).
    public bool RetryRelayDelivery(StrictPaymentGate gate, out GateAcceptResult accept)
    {
        accept = new GateAcceptResult("invalid", "");
        if (LastExactFrameBytes == null) return false;
        // Fresh exchange inside BuildRelayPacket; delivery re-verifies + re-acks.
        return RelayDeliverToBank(LastExactFrameBytes, gate, out accept, out _);
    }
    public byte[]?[] LastBankAckPacketHolder = new byte[]?[1];
    public byte[]? LastBankAckPacket;
    public byte[]? LastBankAckSignature;
    public string? LastGateSourceOriginals;
    public (long Balance, long Debits, bool Consumed)? LastAcceptanceCheckpoint;
    public bool? LastAcceptanceIntakeMatchedFrozen;
    public byte[]? LastExactFrameBytes;
    public string? LastAcceptanceId;
    public byte[]? LastOfferReqBody;
    public byte[]? LastOfferBody;
    public byte[]? LastOpenReqBody;
    public byte[]? LastProofBytes;
    public string? LastRelayPacketSha256;

    public static OfflineResolverBankFlow Create(string dir)
    {
        var fixture = FrozenFixture.Load();
        var ctx = fixture.IndependentContext();
        var clock = new StrictClock(1_893_456_000L + 120);
        var (reqPub, reqPriv) = StrictEd25519.Generate();
        var (respPub, respPriv) = StrictEd25519.Generate();
        var (prodPub, prodPriv) = StrictEd25519.Generate();
        var (relayPub, relayPriv) = StrictEd25519.Generate();
        var (bankPub, bankPriv) = StrictEd25519.Generate();
        var origin = "https://resolver.test";
        var st = new StrictResolverState
        {
            Origin = origin, ResolverId = "test-resolver",
            Credentials = new Dictionary<string, StrictCredential>(StringComparer.Ordinal)
            {
                ["req-key-1"] = new("req-key-1", reqPub, "test-requester", new[] { "offer-open", "read", "cancel" }),
            },
            ProducerKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [StrictMarkerMethod.ProducerKid] = prodPub },
            ResponsePriv = respPriv, ResponseKid = "resp-key-1", Clock = clock,
        };
        var host = new HostBuilder().ConfigureWebHost(wb =>
        {
            wb.UseTestServer();
            wb.ConfigureServices(s => { s.AddRouting(); });
            wb.Configure(app => { app.UseRouting(); app.UseEndpoints(e => StrictResolverEndpoints.MapStrict(e, st)); });
        }).Build();
        host.Start();
        return new OfflineResolverBankFlow
        {
            Dir = dir, Fixture = fixture, BankContext = ctx, ResolverState = st, Host = host,
            Client = host.GetTestClient(), Origin = origin,
            RequesterPriv = reqPriv, RequesterPub = reqPub, ResponsePub = respPub,
            ProducerPriv = prodPriv, ProducerPub = prodPub, RelayPriv = relayPriv, RelayPub = relayPub,
            BankTransportPriv = bankPriv, BankTransportPub = bankPub,
            RequesterKid = "req-key-1", ResponseKid = "resp-key-1", RelayKid = "relay-key-1", BankKid = "bank-transport-1",
            RequesterClock = clock,
            MarkerName = "marker",
        };
    }

    public void Dispose()
    {
        try { Client.Dispose(); } catch { }
        try { Host.Dispose(); } catch { }
        try { OfflineLedgerStore.ClearSharedGateForTest(Dir); } catch { }
        try { StrictPaymentGate.ClearSharedStoreForTest(Dir); } catch { }
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }

    // ----- helpers -----
    public static string HexSha256(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    public static string B64u32() => StrictJson.B64uEncode(RandomNumberGenerator.GetBytes(32));

    public byte[] InitiationBytes()
    {
        var initiation = Fixture.Appendix.RootElement.GetProperty("input").GetProperty("initiation");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, initiation);
        }
        return ms.ToArray();
    }

    static void WriteOrdinal(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                foreach (var p in props) { w.WritePropertyName(p.Name); WriteOrdinal(w, p.Value); }
                w.WriteEndObject(); break;
            case JsonValueKind.Array:
                w.WriteStartArray(); foreach (var x in el.EnumerateArray()) WriteOrdinal(w, x); w.WriteEndArray(); break;
            case JsonValueKind.String: w.WriteStringValue(el.GetString()); break;
            case JsonValueKind.Number: if (el.TryGetInt64(out var n)) w.WriteNumberValue(n); else w.WriteRawValue(el.GetRawText()); break;
            case JsonValueKind.True: w.WriteBooleanValue(true); break;
            case JsonValueKind.False: w.WriteBooleanValue(false); break;
            default: w.WriteNullValue(); break;
        }
    }

    public Dictionary<string, object?> OperationDict(byte[] actionBytes, string opId, string attemptPolicyId = "fixture-policy-1")
    {
        long now = RequesterClock.Now;
        return new Dictionary<string, object?>
        {
            ["id"] = opId, ["requester"] = "test-requester", ["resolver"] = "test-resolver", ["origin"] = Origin,
            ["scope"] = "fixture-scope", ["target"] = "test-bank", ["generation"] = 1L,
            ["created"] = now - 10, ["deadline"] = now + 600,
            ["actionType"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.ActionTypeId, ["version"] = 1L },
            ["action"] = StrictJson.Commitment("ohpp.strict.1.action", actionBytes),
            ["policy"] = new Dictionary<string, object?> { ["id"] = "fixture-policy", ["version"] = 1L },
            ["profile"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.ProfileId, ["version"] = 1L },
            ["methods"] = new object?[] { new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L } },
            ["claims"] = new object?[] { "action-reviewed", "decision-bound" },
        };
    }

    public sealed record SignedResult(int Status, byte[] Body, Dictionary<string, object?>? Json, string? RespSigInput, string? RespSig, string? RespDigest, string ReqSigInput, string ReqSig, string ReqDigestB64, string Exchange, long ReqC, long ReqX, string TargetUri, string? RespContentType = null, string? RespCacheControl = null);

    public async Task<SignedResult> PostStrictAsync(string path, byte[] body, string contentType = "application/json")
    {
        long c = RequesterClock.Now, x = c + 60;
        var exchange = B64u32();
        var digestB64 = HttpSig.DigestB64(body);
        var targetUri = Origin + path;
        var reqBase = HttpSig.RequestBase("POST", targetUri, "application/json", digestB64, exchange, c, x, RequesterKid);
        var sig = StrictEd25519.Sign(RequesterPriv, Encoding.UTF8.GetBytes(reqBase));
        var sigInputVal = $"ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created={c};expires={x};keyid=\"{RequesterKid}\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
        var sigHdr = HttpSig.CanonicalSignatureField(sig);
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Content = new ByteArrayContent(body);
        req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        req.Headers.TryAddWithoutValidation("Content-Digest", $"sha-256=:{digestB64}:");
        req.Headers.TryAddWithoutValidation("Signature-Input", sigInputVal);
        req.Headers.TryAddWithoutValidation("Signature", sigHdr);
        req.Headers.TryAddWithoutValidation("Ohpp-Exchange", exchange);
        var resp = await Client.SendAsync(req);
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?>? json = null;
        if (bytes.Length > 0) { try { using var d = JsonDocument.Parse(bytes); json = StrictJson.Obj(d.RootElement); } catch { } }
        return new SignedResult((int)resp.StatusCode, bytes, json,
            resp.Headers.TryGetValues("Signature-Input", out var si) ? string.Join(",", si) : null,
            resp.Headers.TryGetValues("Signature", out var sv) ? string.Join(",", sv) : null,
            resp.Headers.TryGetValues("Content-Digest", out var dv) ? string.Join(",", dv) : null,
            sigInputVal, sigHdr, digestB64, exchange, c, x, targetUri,
            resp.Content.Headers.TryGetValues("Content-Type", out var rct) ? string.Join(",", rct) : null,
            resp.Headers.TryGetValues("Cache-Control", out var rcc) ? string.Join(",", rcc) : null);
    }

    public bool VerifyResponse(SignedResult r, int expectStatus)
    {
        // ST-05/ST-15 step 6: verify actual signed headers/template and time at local receipt,
        // parse canonical closed body before using any field.
        if (r.Status != expectStatus) return false;
        if (r.RespSigInput == null || r.RespSig == null || r.RespDigest == null) return false;
        if (r.RespContentType != "application/json") return false;
        if (r.RespCacheControl != "no-store") return false;
        long c = 0, x = 0; string kid = "";
        // Exact template: response SigInput must equal the rebuilt template for its (c,x,kid).
        foreach (var part in r.RespSigInput.Split(';'))
        {
            var tt = part.Trim();
            if (tt.StartsWith("created=")) long.TryParse(tt[8..], out c);
            else if (tt.StartsWith("expires=")) long.TryParse(tt[8..], out x);
            else if (tt.StartsWith("keyid=")) kid = tt[6..].Trim('"');
        }
        if (kid != ResponseKid) return false;
        if (r.RespSigInput != HttpSig.ResponseSigInput(c, x, ResponseKid)) return false;
        if (!(x - c > 0 && x - c <= 60)) return false;
        long receipt = RequesterClock.Now;
        if (!(r.ReqC <= c && c < r.ReqX && x <= r.ReqX)) return false;
        if (!(c <= receipt && receipt < x)) return false;
        var respDigest = r.RespDigest.Replace("sha-256=:", "").TrimEnd(':');
        if (!string.Equals(r.RespDigest, $"sha-256=:{HttpSig.DigestB64(r.Body)}:", StringComparison.Ordinal)) return false;
        if (respDigest != HttpSig.DigestB64(r.Body)) return false;
        if (!HttpSig.TryParseCanonicalSignatureField(r.RespSig, out var sig)) return false;
        var respBase = HttpSig.ResponseBase(r.Status, "POST", r.TargetUri, r.ReqDigestB64, respDigest, r.ReqSigInput, r.ReqSig, r.Exchange, c, x, ResponseKid);
        if (!StrictEd25519.VerifyStrict(ResponsePub, Encoding.UTF8.GetBytes(respBase), sig)) return false;
        // Canonical closed body before use (E12 boundary).
        try { StrictJson.RequireCanonical(r.Body); } catch { return false; }
        try
        {
            using var d = JsonDocument.Parse(r.Body);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt64() != 1) return false;
            if (r.Status == 200)
            {
                var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                var state = keys.Contains("state") ? root.GetProperty("state").GetString() : null;
                if (keys.Contains("code")) return false;
                if (state == "pending")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state" })) return false; }
                else if (state == "expired" || state == "cancelled")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed" })) return false; }
                else if (state == "recorded")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed", "decision", "proof", "proofCommit" })) return false; }
                else if (keys.Contains("issued"))
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "issued", "until", "methods" })) return false; }
            }
            else
            {
                var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                if (!keys.SetEquals(new[] { "v", "code" })) return false;
            }
        }
        catch { return false; }
        return true;
    }

    // ----- Split relay packet (QA blocker 3): relay produces, Bank receiver verifies
    // against independently reconstructed expectations with a pinned grant. No live transport.
    public sealed record RelayPacket(byte[] Preimage, byte[] Signature, string Exchange, string FrameSha256);

    public RelayPacket BuildRelayPacket(byte[] frameBytes)
    {
        var exchange = B64u32();
        var frameSha = HexSha256(frameBytes);
        var pre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.relay-deliver", ["audience"] = "test-bank",
            ["scope"] = ScopeDict(Binding!.BankScope8), ["request"] = Binding.BankRequestId,
            ["exchange"] = exchange, ["frameSha256"] = frameSha,
            ["operation"] = Binding.BankOperationId, ["revision"] = (long)Binding.BankRevision });
        var sig = StrictEd25519.Sign(RelaySigningPrivOverride ?? RelayPriv, pre);
        LastRelayPacketSha256 = HexSha256(pre);
        return new RelayPacket(pre, sig, exchange, frameSha);
    }

    // Bank-receiver verification: reconstructs the full expected preimage from
    // receiver-held Binding expectations (never packet-supplied scope) and verifies
    // the relay signature under the pinned admitted relay key + pinned grant purpose.
    // Bank-receiver expectations derived from the Bank's OWN frozen-context load
    // (BankContext from FrozenFixture.IndependentContext) + independently built frame.
    // Sender-mutable FixtureBinding is never consulted here.
    public bool VerifyRelayPacketAsBank(RelayPacket packet, byte[] frameBytes)
    {
        var bankScope = BankContext.Scope;
        var bankFrameSha = HexSha256(Fixture.BuildPositiveCompleteFrame());
        if (HexSha256(frameBytes) != packet.FrameSha256) return false;
        if (packet.FrameSha256 != bankFrameSha) return false;
        var expectPre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.relay-deliver", ["audience"] = "test-bank",
            ["scope"] = ScopeDict(bankScope), ["request"] = BankContext.RequestId,
            ["exchange"] = packet.Exchange, ["frameSha256"] = packet.FrameSha256,
            ["operation"] = BankContext.OperationId, ["revision"] = (long)BankContext.Revision });
        if (!expectPre.AsSpan().SequenceEqual(packet.Preimage)) return false;
        var hasGrant = BankContext.Grants.Any(g => g.Purpose == "ohpp.pc1.relay-intake" && g.Scope == bankScope);
        if (!hasGrant) return false;
        return StrictEd25519.VerifyStrict(RelayPub, packet.Preimage, packet.Signature);
    }

    public bool RelayDeliverToBank(byte[] frameBytes, StrictPaymentGate gate, out GateAcceptResult accept, out GatePostResult? post)
    {
        accept = new GateAcceptResult("invalid", ""); post = null;
        // Retain the exact outstanding original before delivery. If the Bank
        // commits and its ack is then lost or fails verification, the relay can
        // still redeliver this original through the authenticated relay seam;
        // the Bank returns the retained acceptance/outcome with no second debit.
        // Only an accepted delivery updates the retained acceptance id below.
        LastExactFrameBytes = frameBytes.ToArray();
        BankIntakeCalls++;
        var packet = BuildRelayPacket(frameBytes);
        if (!VerifyRelayPacketAsBank(packet, frameBytes)) return false;
        var relayIdentity = new AuthenticatedIdentity("relay-resolver", BankContext.Scope);
        accept = gate.AcceptEvidence(frameBytes, relayIdentity);
        if (accept.Status != "accepted") return false;
        // Acceptance-only checkpoint (QA4): still zero debit before any post.
        var accRead = gate.ReadLedger();
        LastAcceptanceCheckpoint = (accRead.BalanceMinor, accRead.DebitCount, gate.ChallengeConsumed);
        LastAcceptanceIntakeMatchedFrozen = RetainedIntakeMatchesFrozen(gate);
        BankPostCalls++;
        LastAcceptanceId = accept.AcceptanceId;
        string outcomeStatus; string outcomeToken;
        if (WithholdV5EffectAuthority)
        {
            var withheldCtx = BankContext with { Grants = BankContext.Grants.Where(g => g.Purpose != "ohpp.pc1.receipt").ToList() };
            using var withheldGate = new StrictPaymentGate(Dir, withheldCtx);
            post = withheldGate.PostAccepted(BankContext.OperationId, withheldCtx);
            outcomeStatus = post.Status; outcomeToken = post.OutcomeToken;
            LastGateSourceOriginals = withheldGate.ReadSourceOriginalsForTest();
            LastExactFrameBytes = frameBytes.ToArray();
            LastAcceptanceId = accept.AcceptanceId;
            if (post.Status == "posted") return false; // withheld authority must never post
        }
        else
        {
            post = gate.PostAccepted(BankContext.OperationId, BankContext);
            outcomeStatus = post.Status; outcomeToken = post.OutcomeToken;
            if (post.Status != "posted") return false;
            LastGateSourceOriginals = gate.ReadSourceOriginalsForTest();
        }
        // Bank-signed ack (different key: BankTransportPriv) covering original call + outcome.
        // Relay reconstructs the expected ack from its outstanding call + authenticated
        // result and verifies the actual Bank signature/exact binding before success.
        var ackPre = ExpectedAckBytes(HexSha256(packet.Preimage), packet.Exchange, packet.FrameSha256, accept.AcceptanceId, outcomeStatus, HexSha256(Encoding.UTF8.GetBytes(outcomeToken)));
        LastBankAckPacket = ackPre;
        LastBankAckSignature = StrictEd25519.Sign(BankTransportPriv, ackPre);
        var expectAck = ExpectedAckBytes(HexSha256(packet.Preimage), packet.Exchange, packet.FrameSha256, accept.AcceptanceId, outcomeStatus, HexSha256(Encoding.UTF8.GetBytes(outcomeToken)));
        var ackVerified = VerifyRelayAck(LastBankAckPacket, LastBankAckSignature, expectAck);
        if (LoseFirstRelayAckAfterDebit) { LoseFirstRelayAckAfterDebit = false; ackVerified = false; }
        if (!ackVerified) return false;
        return outcomeStatus == "posted";
    }

    public FixtureBinding ProvisionBinding(byte[] actionBytes, string opId)
    {
        var scopeKey = BankContext.Scope.BankId + "|" + BankContext.Scope.ResolverId + "|" + BankContext.Scope.TenantId;
        var expectedFrame = Fixture.BuildPositiveCompleteFrame();
        var terms = BankContext.Terms;
        var termsKey = terms.SourceId + "|" + terms.DestinationId + "|" + terms.Reference + "|" + terms.Action + "|" + terms.Execution + "|" + terms.Currency + "|" + terms.Amount + "|" + terms.Total + "|" + terms.DestinationRevision;
        Binding = new FixtureBinding(
            BusinessId: "fixture-payment-1",
            ActionBytes: actionBytes,
            Requester: "test-requester", Resolver: "test-resolver", Origin: Origin, Scope: "fixture-scope", Target: "test-bank", Generation: 1,
            PolicyId: "fixture-policy", PolicyVersion: 1,
            BankScopeKey: scopeKey, InitiationDigestHex: HexSha256(InitiationBytes()),
            BankOperationId: BankContext.OperationId, BankRequestId: BankContext.RequestId, BankRevision: BankContext.Revision)
        {
            BankScope8 = BankContext.Scope,
            ExpectedFrameSha256 = HexSha256(expectedFrame),
            ExpectedTermsKey = termsKey,
        };
        return Binding;
    }

    static Dictionary<string, object?> ScopeDict(FixtureScope s) => new()
    {
        ["environment"] = s.Environment, ["bankId"] = s.BankId, ["resolverId"] = s.ResolverId, ["tenantId"] = s.TenantId,
        ["subjectId"] = s.SubjectId, ["registrationId"] = s.RegistrationId, ["bankOrigin"] = s.BankOrigin, ["resolverOrigin"] = s.ResolverOrigin,
    };

    public string HeldTermsKey() => Binding!.ExpectedTermsKey;
    public string LiveTermsKey()
    {
        var terms = BankContext.Terms;
        return terms.SourceId + "|" + terms.DestinationId + "|" + terms.Reference + "|" + terms.Action + "|" + terms.Execution + "|" + terms.Currency + "|" + terms.Amount + "|" + terms.Total + "|" + terms.DestinationRevision;
    }

    // Seeded known-zero: bank-opened authoritative ledger (initiation recorded).
    // Returns the gate's ledger read; never conditional-unavailable as proof.
    public GateReadResult SeedKnownZeroLedger(StrictPaymentGate gate)
    {
        var rec = gate.RecordInitiation(InitiationBytes(), new AuthenticatedIdentity("originator", BankContext.Scope));
        if (rec.Status != "recorded") return new GateReadResult(-1, null, 0, null, null) { Status = "unavailable" };
        return gate.ReadLedger();
    }

    public bool VerifyBankAck(byte[] packet, byte[] sig) => StrictEd25519.VerifyStrict(BankTransportPub, packet, sig);

    static bool RefEquals(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        string[] fields = { "requester", "resolver", "origin", "scope", "target", "operation", "attempt" };
        foreach (var f in fields) if (!string.Equals((string?)a[f], (string?)b[f], StringComparison.Ordinal)) return false;
        return (long)a["generation"]! == (long)b["generation"]!;
    }

    /// <summary>Full approve flow. Returns (genericDecision, bankPosted, ledgerRead).</summary>
    public async Task<(string Decision, bool Posted, GateReadResult? Ledger)> RunApproveFlowAsync(string decision = "approve", bool submitProof = true, int advanceAfterOpen = 10, string? producerDecision = null)
    {
        var initBytes = InitiationBytes();
        var markerValue = ScriptedMarkerValueOverride ?? ("intent-" + HexSha256(initBytes));
        var actionBytes = StrictMarkerMethod.MarkerAction("set-marker", "marker", markerValue);
        var opId = B64u32(); var attempt = B64u32();
        ProvisionBinding(actionBytes, opId);
        if (!CurrentMarkerPolicyExplicitlySet)
        {
            var heldAct0 = StrictMarkerMethod.MarkerAction("set-marker", "marker", "intent-" + HexSha256(initBytes));
            var heldCommit0 = StrictJson.Commitment("ohpp.strict.1.action", heldAct0);
            CurrentMarkerPolicy = DenyPolicyRequested
                ? DenyCurrentMarkerPolicyFor(this, heldCommit0, opId)
                : DefaultPermitPolicy(heldCommit0, opId);
        }
        // Held-before-Offer expectations (QA2): operation dict + expected Ref pinned now.
        var heldOpDict = OperationDict(actionBytes, opId);
        var heldCommit = StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(heldOpDict));
        var heldRef = new Dictionary<string, object?> {
            ["requester"] = Binding!.Requester, ["resolver"] = Binding.Resolver, ["origin"] = Binding.Origin,
            ["scope"] = Binding.Scope, ["target"] = Binding.Target, ["generation"] = Binding.Generation,
            ["operation"] = opId, ["attempt"] = attempt };
        var opDict = heldOpDict;
        var offerReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt });
        var offer = await PostStrictAsync("/ohpp/strict/1/offer", offerReq);
        if (!VerifyResponse(offer, 200)) return ("E13", false, null);
        LastOfferReqBody = offerReq.ToArray(); LastOfferBody = offer.Body.ToArray();
        // Pre-Open selection from checked Offer
        var methods = (object?[])offer.Json!["methods"]!;
        if (methods.Length == 0) return ("E11", false, null);
        var selMethod = (Dictionary<string, object?>)methods[0]!;
        if ((string)selMethod["id"]! != StrictMarkerMethod.MethodId) return ("E11", false, null);
        var offerDigest = StrictJson.Commitment("ohpp.strict.1.offer", offer.Body);
        var commit = (string)offer.Json!["commit"]!;
        var refDict = (Dictionary<string, object?>)offer.Json!["ref"]!;
        // Held checks (QA2): returned reference/commit/times must equal held expectations.
        if (!RefEquals(refDict, heldRef)) return ("Invalid:held-ref-offer", false, null);
        if (commit != heldCommit) return ("Invalid:held-commit-offer", false, null);
        {
            long iss = (long)offer.Json!["issued"]!, unt = (long)offer.Json!["until"]!;
            long created = (long)heldOpDict["created"]!, deadline = (long)heldOpDict["deadline"]!;
            if (!(created <= iss && iss < unt && unt == Math.Min(iss + 60, deadline))) return ("Invalid:held-window-offer", false, null);
        }
        var openReq = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt, ["offer"] = offerDigest,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["action"] = StrictJson.B64uEncode(actionBytes) });
        RequesterClock.Now += advanceAfterOpen;
        var open = await PostStrictAsync("/ohpp/strict/1/open", openReq);
        if (!VerifyResponse(open, 200)) return ("E13", false, null);
        LastOpenReqBody = openReq.ToArray();
        long opened = (long)open.Json!["opened"]!, until = (long)open.Json!["until"]!;
        var binding = (string)open.Json!["binding"]!;
        // Held checks at Open (QA2): recompute binding from held preimage; never trust echo.
        {
            var openRef = (Dictionary<string, object?>)open.Json!["ref"]!;
            if (!RefEquals(openRef, heldRef)) return ("Invalid:held-ref-open", false, null);
            if ((string)open.Json!["commit"]! != heldCommit) return ("Invalid:held-commit-open", false, null);
            var openMethod = (Dictionary<string, object?>)open.Json!["method"]!;
            if ((string)openMethod["id"]! != StrictMarkerMethod.MethodId || (long)openMethod["version"]! != 1L) return ("Invalid:held-method-open", false, null);
            long deadline = (long)heldOpDict["deadline"]!;
            if (!(opened <= until && until == Math.Min(opened + 300, deadline))) return ("Invalid:held-window-open", false, null);
            { long oIssued = (long)offer.Json!["issued"]!, oUntil = (long)offer.Json!["until"]!;
              if (!(oIssued <= opened && opened < oUntil)) return ("Invalid:chronology-offer-open", false, null); }
            var openIdPre = StrictJson.Commitment("ohpp.strict.1.open", openReq);
            var bindPreHeld = StrictJson.Jcs(new Dictionary<string, object?> {
                ["v"] = 1L, ["ref"] = heldRef, ["commit"] = heldCommit, ["offer"] = offerDigest, ["open"] = openIdPre,
                ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
                ["opened"] = opened, ["until"] = until });
            if (StrictJson.Commitment("ohpp.strict.1.binding", bindPreHeld) != binding) return ("Invalid:held-binding-open", false, null);
            // Initial pending Open: opened <= response.C < until (ST-12).
            long openRespC = 0;
            foreach (var part in (open.RespSigInput ?? "").Split(';')) { var tt2 = part.Trim(); if (tt2.StartsWith("created=")) long.TryParse(tt2[8..], out openRespC); }
            if ((string)open.Json!["state"]! == "pending" && !(opened <= openRespC && openRespC < until)) return ("Invalid:chronology-open-pending", false, null);
        }
        // Producer delivery (in-process authenticated): producer recomputes and signs.
        if (submitProof)
        {
            RequesterClock.Now += 5;
            var proofStr = StrictMarkerMethod.CreateProof(refDict, binding, StrictMarkerMethod.Method, producerDecision ?? decision, RequesterClock.Now, reviewed: ScriptReviewedFlag, StrictMarkerMethod.ProducerKid, ProducerPriv);
            var proofBytes = Encoding.ASCII.GetBytes(proofStr);
            LastProofBytes = proofBytes.ToArray();
            var submitResult = StrictResolverEndpoints.SubmitProof(ResolverState, proofBytes);
            if (submitResult != "recorded") return (submitResult, false, null);
        }
        // Read recorded (or pending if no proof submitted)
        RequesterClock.Now += 5;
        var readReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit });
        var read = await PostStrictAsync("/ohpp/strict/1/read", readReq);
        if (!VerifyResponse(read, 200)) return ("E13", false, null);
        var state = (string)read.Json!["state"]!;
        if (state != "recorded")
        {
            // Validate all held context + pending chronology BEFORE returning Missing (residual a).
            var pRef = (Dictionary<string, object?>)read.Json!["ref"]!;
            if (!RefEquals(pRef, heldRef)) return ("Invalid:pending-ref-read", false, null);
            if ((string)read.Json!["commit"]! != heldCommit) return ("Invalid:pending-commit-read", false, null);
            if ((string)read.Json!["binding"]! != binding) return ("Invalid:pending-binding-read", false, null);
            var pMethod = (Dictionary<string, object?>)read.Json!["method"]!;
            if ((string)pMethod["id"]! != StrictMarkerMethod.MethodId || (long)pMethod["version"]! != 1L) return ("Invalid:pending-method-read", false, null);
            if ((long)read.Json!["opened"]! != opened || (long)read.Json!["until"]! != until) return ("Invalid:pending-window-read", false, null);
            long pendRespC = 0;
            foreach (var part in (read.RespSigInput ?? "").Split(';')) { var tt3 = part.Trim(); if (tt3.StartsWith("created=")) long.TryParse(tt3[8..], out pendRespC); }
            if (state == "pending" && !(opened <= pendRespC && pendRespC < until)) return ("Invalid:chronology-read-pending", false, null);
            return ("Missing:" + state, false, null);
        }
        var proofB64 = (string)read.Json!["proof"]!;
        var readProofBytes = StrictJson.B64uDecodeStrict(proofB64);
        var proofCommit = (string)read.Json!["proofCommit"]!;
        if (proofCommit != StrictJson.Commitment("ohpp.strict.1.proof", readProofBytes)) return ("Invalid:proofcommit", false, null);
        long closed = (long)read.Json!["closed"]!;
        // Recorded chronology (residual 2): opened <= closed < until and closed <= response.C (verified).
        long respCreated = 0;
        foreach (var part in (read.RespSigInput ?? "").Split(';')) { var tt = part.Trim(); if (tt.StartsWith("created=")) long.TryParse(tt[8..], out respCreated); }
        if (!(opened <= closed && closed < until && closed <= respCreated)) return ("Invalid:chronology-recorded", false, null);
        // SDK composition (ST-18): binding preimage as expected context, closed as referenceTime
        var openIdentity = StrictJson.Commitment("ohpp.strict.1.open", openReq);
        var bindingPre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit, ["offer"] = offerDigest, ["open"] = openIdentity,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["opened"] = opened, ["until"] = until });
        var requirement = new EvidenceRequirement(
            new EvidenceId("fixture-policy", 1), new EvidenceId(StrictMarkerMethod.ProfileId, 1),
            new[] { new EvidenceId(StrictMarkerMethod.MethodId, 1) },
            new[] { "action-reviewed", "decision-bound" });
        var descriptor = new EvidenceMethodDescriptor(new EvidenceId(StrictMarkerMethod.ProfileId, 1), new EvidenceId(StrictMarkerMethod.MethodId, 1));
        var capture = new StrictMarkerMethod.CheckedCapture();
        var registration = new EvidenceMethodRegistration(descriptor, new[] { "action-reviewed", "decision-bound" },
            (d, ctx, orig, rt) => StrictMarkerMethod.VerifyForSdk(d, ctx, orig, rt, ProducerPub, binding, opened, until, capture));
        var selection = ParticipationEvidence.SelectMethod(requirement, bindingPre, new[] { descriptor }, new[] { registration });
        if (selection == null) return ("Invalid:select", false, null);
        // Full expectation authentication (gate 2): signed Read/Open/Offer Ref, method,
        // commitments and original action must match caller-held expectations.
        var readRef = (Dictionary<string, object?>)read.Json!["ref"]!;
        if (!RefEquals(readRef, refDict)) return ("Invalid:ref-read", false, null);
        if ((string)read.Json!["commit"]! != commit) return ("Invalid:commit-read", false, null);
        if ((string)read.Json!["binding"]! != binding) return ("Invalid:binding-read", false, null);
        var readMethod = (Dictionary<string, object?>)read.Json!["method"]!;
        if ((string)readMethod["id"]! != StrictMarkerMethod.MethodId || (long)readMethod["version"]! != 1L) return ("Invalid:method-read", false, null);
        if ((long)read.Json!["opened"]! != opened || (long)read.Json!["until"]! != until) return ("Invalid:window-read", false, null);
        var signedDecision = (string)read.Json!["decision"]!;
        // Reconstruct binding from exact preimage and compare (independent oracle).
        var openIdentity2 = StrictJson.Commitment("ohpp.strict.1.open", openReq);
        var bindingPre2 = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit, ["offer"] = offerDigest, ["open"] = openIdentity2,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["opened"] = opened, ["until"] = until });
        if (StrictJson.Commitment("ohpp.strict.1.binding", bindingPre2) != binding) return ("Invalid:binding-recompute", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.offer", offer.Body) != offerDigest) return ("Invalid:offer-digest", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(opDict)) != commit) return ("Invalid:operation-commit", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.action", actionBytes) != (string)opDict["action"]!) return ("Invalid:action-commit", false, null);
        var verifyResult = ParticipationEvidence.Verify(selection, new EvidenceSubmission(descriptor, readProofBytes), DateTimeOffset.FromUnixTimeSeconds(closed));
        if (verifyResult.Status != EvidenceVerificationStatus.RequirementsMet) return ("Invalid:sdk:" + verifyResult.Status, false, null);
        // Checked decision from THIS Verify invocation determines the flow. The scripted
        // `decision` argument is never compared or relied upon.
        var checkedDecision = capture.Decision;
        if (checkedDecision == null || checkedDecision != signedDecision) return ("Invalid:checked-vs-read", false, null);
        if (capture.ProofCommit != null && capture.ProofCommit != proofCommit) return ("Invalid:capture-commit", false, null);
        // Held current policy evaluation (residual 2 / ST-12): independently held input,
        // bound to business id/principals/action-commit/operation/method, applied to
        // CHECKED decision/claims/proof commitment. Expected action bytes come from the
        // held initiation digest (independently rebuilt), never the same scripted bytes
        // flowing into the request without an independent anchor.
        if (CurrentMarkerPolicy == null) return ("E14:current-marker-policy-unavailable", false, null);
        var pol = CurrentMarkerPolicy;
        var heldActionBytes = StrictMarkerMethod.MarkerAction("set-marker", "marker", "intent-" + HexSha256(initBytes));
        var heldActionCommit = StrictJson.Commitment("ohpp.strict.1.action", heldActionBytes);
        if (pol.BusinessId != Binding!.BusinessId || pol.Requester != Binding.Requester || pol.Resolver != Binding.Resolver
            || pol.Scope != Binding.Scope || pol.Target != Binding.Target
            || pol.ActionCommit != heldActionCommit || pol.OperationId != opId
            || pol.MethodId != StrictMarkerMethod.MethodId || pol.MethodVersion != 1L)
            return ("E14:current-marker-policy-denied", false, null);
        // Rule mapping: permit-approve-only allows only checked approve with full floor.
        bool policyAllows = pol.DecisionRule == "permit-approve-only" && checkedDecision == "approve"
            && verifyResult.Status == OHPP.Sdk.EvidenceVerificationStatus.RequirementsMet
            && proofCommit == StrictJson.Commitment("ohpp.strict.1.proof", readProofBytes);
        if (checkedDecision == "approve" && !policyAllows) return ("E14:current-marker-policy-denied", false, null);
        if (checkedDecision == "decline") { /* denial recorded; zero effect below */ }
        {
            try { StrictMarkerMethod.ValidateMarkerAction(heldActionBytes); } catch { return ("Invalid:marker-action-grammar", false, null); }
            if (!heldActionBytes.AsSpan().SequenceEqual(actionBytes)) return ("Invalid:held-action-mismatch", false, null);
            using var adoc = JsonDocument.Parse(heldActionBytes);
            var aval = adoc.RootElement.GetProperty("value").GetString();
            if (aval != "intent-" + Binding.InitiationDigestHex) return ("Invalid:held-action-map", false, null);
            if (LiveTermsKey() != HeldTermsKey()) return ("Invalid:held-terms-map", false, null);
        }
        // Marker write (generic fixture only; deduped by business id + action digest)
        if (checkedDecision == "approve")
        {
            var markerKey = Binding!.BusinessId + ":" + HexSha256(actionBytes);
            MarkerWrites[markerKey] = markerValue;
        }
        // Bank delivery only on approve with staged frame
        if (checkedDecision != "approve") return (checkedDecision!, false, null);
        if (!StageV5Frame) return (checkedDecision!, false, null);
        // Exact held frame identity before release (QA2).
        if (HexSha256(Fixture.BuildPositiveCompleteFrame()) != Binding!.ExpectedFrameSha256) return (checkedDecision!, false, null);
        using var gate = new StrictPaymentGate(Dir, BankContext);
        var rec = gate.RecordInitiation(initBytes, new AuthenticatedIdentity("originator", BankContext.Scope));
        if (rec.Status != "recorded") return (checkedDecision!, false, null);
        var frame = Fixture.BuildPositiveCompleteFrame();
        var ok = RelayDeliverToBank(frame, gate, out _, out _);
        var ledger = gate.ReadLedger();
        return (checkedDecision!, ok, ledger);
    }
}
