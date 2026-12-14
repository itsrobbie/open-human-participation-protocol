using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Infrastructure;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;
using Xunit;

namespace Bank.Tests.Unit.StrictLab;

public sealed class StrictLabCeremonyTests : IDisposable
{
    private readonly MemoryBank fixture = new();
    public void Dispose() => fixture.Keys.Dispose();

    private StrictLabCeremony Ceremony(long seconds, long? order = null)
        => new(fixture.At(seconds, order), new TestIntentSigner(fixture.Keys.IntentSigner, StrictLabInventory.IntentKid));

    private Task SeedCleanAsync(Action<StrictLabHeldSnapshotJson>? mutate = null)
        => fixture.SeedAsync(StrictLabInventory.Snapshot(fixture.Keys, mutate: mutate));

    private async Task SeedAuthorityOnlyAsync(Action<StrictLabHeldSnapshotJson> mutate)
    {
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        mutate(snap);
        await fixture.SeedAsync(snap);
    }

    private StrictLabOriginator Originator() =>
        new(StrictLabInventory.OriginatorNamespace, StrictLabInventory.OriginatorPrincipal, StrictLabInventory.Scope);

    private string CapsToken() => fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid,
        StrictLabShapes.CapabilitiesTyp,
        StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));

    private async Task SetupToSelectionAsync()
    {
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
    }
    private async Task SetupToIntentAsync()
    {
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
        var c8 = Ceremony(8);
        Assert.Equal(StrictLabOutcome.Committed, (await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator())).Outcome);
    }

    [Fact]
    public async Task InitiationRetry_IdenticalBytes_RecoverAndChangedBytesConflict()
    {
        await SeedCleanAsync();
        var first = await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Committed, first.Outcome);
        var again = await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.RecoveredOriginal, again.Outcome);
        Assert.Equal(first.OperationId, again.OperationId);
        // Changed terms (different amount) conflict under same initiation id.
        var changedTerms = StrictLabInventory.Terms with { Amount = 999, Total = 999 };
        var changed = StrictLabShapes.BuildInitiation(StrictLabInventory.Scope, StrictLabInventory.MandateId, StrictLabInventory.InitiationId, changedTerms);
        var conflict = await Ceremony(4).RecordInitiationAsync(changed, Originator());
        Assert.Equal(StrictLabOutcome.Conflict, conflict.Outcome);
        Assert.NotNull(fixture.Initiation);
    }

    [Fact]
    public async Task Initiation_UnauthorizedScope_LearnsNoOperationId()
    {
        await SeedCleanAsync();
        var stranger = new StrictLabOriginator(StrictLabInventory.OriginatorNamespace, "mallory", StrictLabInventory.Scope);
        var result = await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), stranger);
        Assert.Equal(StrictLabOutcome.Unauthorized, result.Outcome);
        Assert.Equal("", result.OperationId);
        Assert.Null(fixture.Initiation);
    }

    [Fact]
    public async Task Selection_WrongNonceCutoffOrDuplicateOffer_HoldsWithNoSelection()
    {
        await SeedCleanAsync();
        await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var badNonce = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, "BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc"));
        var r1 = await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, badNonce, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r1.Outcome);
        // Cutoff equality: tick == expiresAt (T+65) is outside half-open window.
        var capsToken = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));
        var r2 = await Ceremony(65).SelectAsync(StrictLabInventory.OperationId, capsToken, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r2.Outcome);
        // Duplicate offer (same offer twice) is not a canonical unique list.
        var dupOffers = new List<string> { StrictLabInventory.OfferJson(StrictLabInventory.SelectionJson(), StrictLabInventory.EnrollmentJson()),
            StrictLabInventory.OfferJson(StrictLabInventory.SelectionJson(), StrictLabInventory.EnrollmentJson()) };
        var dupToken = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce, dupOffers));
        var r3 = await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, dupToken, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r3.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task Selection_WrongCapabilitiesKey_Holds()
    {
        await SeedCleanAsync();
        await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        using var rogue = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var capsJcs = StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce);
        var rogueToken = fixture.Keys.SignToken(rogue, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp, capsJcs);
        var result = await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, rogueToken, Originator());
        Assert.Equal(StrictLabOutcome.Hold, result.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task Intent_MissingFirstImport_Holds()
    {
        await SeedCleanAsync(s => { s.ProviderImports = new(); s.ProviderOriginal = null; });
        await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var capsToken = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));
        var sel = await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, capsToken, Originator());
        Assert.Equal(StrictLabOutcome.Hold, sel.Outcome);
        Assert.Null(fixture.Selection);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task Intent_UnavailableSigner_HoldsWithNoCommit()
    {
        await SeedCleanAsync();
        await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var capsToken = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));
        await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, capsToken, Originator());
        var ceremony = new StrictLabCeremony(fixture.At(8), null);
        var result = await ceremony.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, result.Outcome);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public void FixedVectors_IndependentDigestsMatch()
    {
        // Python-derived literals (frozen profile), not production-encoded.
        Assert.Equal(StrictLabInventory.ScriptDigestExpected,
            StrictLabEncoding.Commitment("ohpp.lab.1.script", Encoding.UTF8.GetBytes(StrictLabInventory.ScriptBytesAscii)));
        Assert.Equal(StrictLabInventory.KeyRefGenerator,
            StrictLabEncoding.Commitment("ohpp.pc1.payment-point", StrictLabEncoding.DecodeB64(StrictLabInventory.PaymentPointGenerator)!));
        var floorDigest = StrictLabCodec.Commitment("ohpp.pc1.floor", StrictLabShapes.FloorJcs(StrictLabInventory.Floor));
        Assert.True(StrictLabEncoding.DecodeB64(floorDigest) is { Length: 32 });
        // Initiation digest covers all five members including v.
        var digest = StrictLabShapes.InitiationDigest(StrictLabInventory.InitiationBytes());
        Assert.True(StrictLabEncoding.DecodeB64(digest) is { Length: 32 });
    }

    [Fact]
    public async Task F1_EmptyGrantList_InitiationUnauthorizedNoRows()
    {
        await SeedCleanAsync(s => s.Grants = new());
        var c = Ceremony(4);
        var r = await c.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Unauthorized, r.Outcome);
        Assert.Equal("", r.OperationId);
        Assert.Null(fixture.Initiation);
    }

    [Fact]
    public async Task F1_SelectionWrongNamespaceCaller_HoldsNoSelectionRow()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var stranger = new StrictLabOriginator("other-ns", StrictLabInventory.OriginatorPrincipal, StrictLabInventory.Scope);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), stranger);
        Assert.NotEqual(StrictLabOutcome.Committed, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task F1_IntentWrongPrincipalCaller_HoldsNoBytes()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var stranger = new StrictLabOriginator(StrictLabInventory.OriginatorNamespace, "mallory", StrictLabInventory.Scope);
        var c8 = Ceremony(8);
        var r = await c8.IssueIntentAsync(StrictLabInventory.OperationId, stranger);
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task F2_FloorDivergesAfterInitiation_SelectionHolds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        await SeedAuthorityOnlyAsync(s => s.Floor = s.Floor with { PolicyVersion = 2 });
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task F2_TermsDivergeAfterInitiation_IntentHolds()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        await SeedAuthorityOnlyAsync(s => s.InstructionTerms = s.InstructionTerms with { DestinationRevision = 9 });
        var c8 = Ceremony(8);
        var r = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task F2_IntentAtWrongTick_Holds()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var c9 = Ceremony(9);
        var r = await c9.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task Selection_OutsideIssuanceTick_Holds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var ceremony = Ceremony(8);
        var sel = await ceremony.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, sel.Outcome); // wrong tick for selection already
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task F3_ProviderRevokedSeq2BeforeIntent_HoldsIntentKeepsSelection()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        await SeedAuthorityOnlyAsync(s =>
        {
            var payload2 = StrictLabInventory.ProviderStatusJcs("revoked", 2);
            var token2 = fixture.Keys.SignToken(fixture.Keys.ProviderSigner, StrictLabInventory.ProviderKid, StrictLabShapes.ProviderStatusTyp, payload2);
            var digest2 = StrictLabEncoding.Commitment("ohpp.pc1.provider-status", System.Text.Encoding.UTF8.GetBytes(token2));
            s.ProviderOriginal = s.ProviderOriginal! with { SignedOriginal = token2, Sequence = 2, State = "revoked" };
            s.ProviderImports = [s.ProviderImports[0],
                new StrictLabStatusImport("lab-provider-import-2", StrictLabInventory.Scope, StrictLabInventory.ResolverId,
                    StrictLabInventory.RegistrationId, 2, digest2, new StrictLabClock("lab-clock-bank", StrictLabInventory.Ms(2), StrictLabInventory.Ms(2)), 2)];
        });
        var c8 = Ceremony(8);
        var r = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
        Assert.NotNull(fixture.Selection);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task F3_RevokedIntentGrant_KeepsRows_HoldsIntent()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        await SeedAuthorityOnlyAsync(s =>
        {
            s.IntentGrant = s.IntentGrant with { CurrentHiMs = StrictLabInventory.Ms(7) };
            s.Grants = s.Grants.Select(g => g.Purpose == "ohpp.pc1.intent" ? g with { CurrentHiMs = StrictLabInventory.Ms(7) } : g).ToList();
        });
        var c8 = Ceremony(8);
        var r = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
        Assert.NotNull(fixture.Initiation);
        Assert.NotNull(fixture.Selection);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task F5_PositiveIntentSignature_IndependentlyVerified()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var c8 = Ceremony(8);
        var issued = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        Assert.NotNull(issued.IntentToken);
        // Independently verify signature over exact signing input.
        var parts = issued.IntentToken!.Split('.');
        Assert.Equal(3, parts.Length);
        var payload = JsonDocument.Parse(StrictLabEncoding.DecodeB64(parts[1])!);
        Assert.Equal(StrictLabInventory.IntentIssuedAt, payload.RootElement.GetProperty("attempt").GetProperty("issuedAt").GetInt64());
        Assert.Equal(StrictLabInventory.IntentExpiresAt, payload.RootElement.GetProperty("attempt").GetProperty("expiresAt").GetInt64());
        var expectedDigest = StrictLabEncoding.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(issued.IntentToken));
        Assert.Equal(expectedDigest, issued.IntentDigest);
        var header = System.Text.Json.JsonDocument.Parse(StrictLabEncoding.DecodeB64(parts[0])!);
        Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal(StrictLabInventory.IntentKid, header.RootElement.GetProperty("kid").GetString());
        Assert.Equal("ohpp.pc1.intent", header.RootElement.GetProperty("typ").GetString());
        // Independent verification with the held public point (test key).
        var point = StrictLabEncoding.DecodeB64(fixture.Keys.PointOf(fixture.Keys.IntentSigner))!;
        using var ecdsa = System.Security.Cryptography.ECDsa.Create();
        ecdsa.ImportParameters(new System.Security.Cryptography.ECParameters
        {
            Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
            Q = new System.Security.Cryptography.ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() }
        });
        var sig = StrictLabEncoding.DecodeB64(parts[2])!;
        var verified = ecdsa.VerifyData(
            System.Text.Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            StrictLabCodec.ToDer(sig), System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(verified);
    }

    [Fact]
    public async Task R1_InitiationRetryAfterGrantRevocation_HoldsNoDisclosure()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Revoke the initiation grant in a fresh snapshot; the retry path
        // must reauthorize under the NEW snapshot and learn nothing.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.Grants = snap.Grants.Select(g => g.Purpose == "ohpp.pc1.initiation"
            ? g with { CurrentHiMs = StrictLabInventory.Ms(0) } : g).ToList();
        await fixture.SeedAsync(snap);
        var c4b = Ceremony(4);
        var r = await c4b.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Unauthorized, r.Outcome);
        Assert.Equal("", r.OperationId);
        Assert.NotNull(fixture.Initiation);
    }

    [Fact]
    public async Task R1_IssuerMismatchGrant_DeniedEvenWithRightKid()
    {
        await SeedCleanAsync(s =>
        {
            s.Grants = s.Grants.Select(g => g.Purpose == "ohpp.pc1.initiation"
                ? g with { Issuer = "evil-bank" } : g).ToList();
        });
        var c4 = Ceremony(4);
        var r = await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Unauthorized, r.Outcome);
        Assert.Null(fixture.Initiation);
    }

    [Fact]
    public async Task R1_StableIdentity_SameDedupeAcrossRequestChange()
    {
        await SeedCleanAsync();
        var bytes = StrictLabInventory.InitiationBytes();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(bytes, Originator())).Outcome);
        var dedupe = fixture.Initiation!.EffectDedupeId;
        // Dedupe identity is the frozen business key only.
        var expected = StrictLabCodec.B64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", "demo-isolated", "lab-bank", "lab-tenant",
                StrictLabInventory.OriginatorNamespace, StrictLabInventory.InitiationId))));
        Assert.Equal(expected, dedupe);
    }

    [Fact]
    public async Task R2_PolicyOriginalDiverges_SelectHolds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Change the true policy record bytes under the same policyId.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.PolicyRecordJcsB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"id\":\"lab-policy\",\"version\":99}"));
        await fixture.SeedAsync(snap);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task R2_TrustOriginalDiverges_IntentHolds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.TrustRecordJcsB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"id\":\"lab-trust\",\"revoked\":1}"));
        await fixture.SeedAsync(snap);
        var c8 = Ceremony(8);
        var r = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Intent);
    }

    [Fact]
    public async Task R2_ChronologyGuard_IntentBeforeSelectionOrder_Holds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
        // Selection committed at order 7 (tick 6 -> order param 7). Intent
        // at tick T+8 but fence order 6 precedes it: chronology holds.
        var c8early = Ceremony(8, order: 6);
        var r = await c8early.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Intent);
        // Same tick, correct order: fresh issuance succeeds.
        var c8 = Ceremony(8);
        Assert.Equal(StrictLabOutcome.Committed, (await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator())).Outcome);
    }

    [Fact]
    public async Task R3_ImportOrderAfterFenceOrder_HoldsAtSameTick()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Reorder the import AFTER initiation: order 50 > fence order at
        // selection (7) - not yet known at the event even though its
        // clock precedes the tick.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.ProviderImports = [new StrictLabStatusImport("lab-provider-import-1", StrictLabInventory.Scope,
            StrictLabInventory.ResolverId, StrictLabInventory.RegistrationId, 1,
            snap.ProviderImports[0].ObservationDigest,
            new StrictLabClock("lab-clock-bank", StrictLabInventory.Ms(2), StrictLabInventory.Ms(2)), 50)];
        await fixture.SeedAsync(snap);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task R3_MissingExpectedImportPrefix_Holds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.ProviderImports = new();
        await fixture.SeedAsync(snap);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public void R5_HeaderNonStringAlg_StructuralRejection()
    {
        // Signature segment decodes to exactly 64 bytes so the length gate
        // passes and the header-kind check is what rejects.
        var sig64 = StrictLabEncoding.B64(new byte[64]);
        var headerJson = "{\"alg\":1,\"kid\":\"cap-lab\",\"typ\":\"ohpp.pc1.capabilities\"}";
        var token = StrictLabEncoding.B64(System.Text.Encoding.UTF8.GetBytes(headerJson)) + ".e30." + sig64;
        var check = StrictLabCodec.VerifyEs256(token, "cap-lab", "ohpp.pc1.capabilities",
            StrictLabInventory.PaymentPointGenerator,
            StrictLabCodec.MaxLabTokenAsciiBytes, StrictLabCodec.MaxLabPayloadDecodedBytes);
        Assert.Equal(StrictLabCodec.TokenCheck.Invalid, check);
    }

    [Fact]
    public async Task IntentRecovery_WrongCallerDenied()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var ca = Ceremony(8);
        var issued = await ca.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        // A wrong-principal caller racing the same operation must hold,
        // never recover the token (no disclosure on denial).
        var stranger = new StrictLabOriginator(StrictLabInventory.OriginatorNamespace, "mallory", StrictLabInventory.Scope);
        var cb = Ceremony(8);
        var r = await cb.IssueIntentAsync(StrictLabInventory.OperationId, stranger);
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
        Assert.NotNull(fixture.Intent);
    }

    [Fact]
    public async Task R2X_MissingPolicyOriginal_HoldsBeforePin()
    {
        await SeedCleanAsync(s => s.PolicyRecordJcsB64 = "");
        var c4 = Ceremony(4);
        var r = await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Initiation);
    }

    [Fact]
    public async Task R2X_WrongBindingPolicyOriginal_HoldsBeforePin()
    {
        await SeedCleanAsync(s => s.PolicyRecordJcsB64 =
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"id\":\"other-policy\",\"limitsId\":\"lab-limits\",\"version\":1}")));
        var c4 = Ceremony(4);
        var r = await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Initiation);
    }

    [Fact]
    public async Task R2X_ImportOrderEqualFenceOrder_HoldsStrictPrecedence()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Selection fence order is 7; an import at order 7 is NOT strictly
        // before the event and must not be applicable.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.ProviderImports = [snap.ProviderImports[0] with { Order = 7 }];
        await fixture.SeedAsync(snap);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task R2X_IncompleteNonemptyPrefix_Holds()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Expected prefix requires import order 2 (seq2) BEFORE the event;
        // only the seq1 row is present -> omission must hold, not fall
        // back to the older applicable row for a seq2 original... here the
        // held original is seq1, so instead assert the converse guard:
        // a seq2 original with only seq1 imported must hold.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        var payload2 = StrictLabInventory.ProviderStatusJcs("active", 2);
        var token2 = fixture.Keys.SignToken(fixture.Keys.ProviderSigner, StrictLabInventory.ProviderKid, StrictLabShapes.ProviderStatusTyp, payload2);
        snap.ProviderOriginal = snap.ProviderOriginal! with { SignedOriginal = token2, Sequence = 2 };
        snap.ProviderImports = [snap.ProviderImports[0]]; // seq2 import omitted
        await fixture.SeedAsync(snap);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(fixture.Selection);
    }

    [Fact]
    public async Task R2X_ProvenanceCarriesSelectedImportUnderNewerSequence()
    {
        await SeedCleanAsync(s =>
        {
            var payload2 = StrictLabInventory.ProviderStatusJcs("active", 2);
            var token2 = fixture.Keys.SignToken(fixture.Keys.ProviderSigner, StrictLabInventory.ProviderKid, StrictLabShapes.ProviderStatusTyp, payload2);
            var digest2 = StrictLabEncoding.Commitment("ohpp.pc1.provider-status", System.Text.Encoding.UTF8.GetBytes(token2));
            s.ProviderOriginal = s.ProviderOriginal! with { SignedOriginal = token2, Sequence = 2 };
            s.ProviderImports = [s.ProviderImports[0],
                new StrictLabStatusImport("lab-provider-import-2", StrictLabInventory.Scope, StrictLabInventory.ResolverId,
                    StrictLabInventory.RegistrationId, 2, digest2, new StrictLabClock("lab-clock-bank", StrictLabInventory.Ms(2), StrictLabInventory.Ms(2)), 2)];
        });
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        var r = await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator());
        Assert.Equal(StrictLabOutcome.Committed, r.Outcome);
        Assert.Contains("lab-provider-import-2", fixture.Selection!.AuthorityRef);
    }

    [Fact]
    public void R2X_SharedValidator_DuplicateMemberAndArrayBounds()
    {
        var sig64 = StrictLabEncoding.B64(new byte[64]);
        // Duplicate decoded header member.
        var dupHeader = "{\"alg\":\"ES256\",\"alg\":\"ES256\",\"kid\":\"cap-lab\",\"typ\":\"ohpp.pc1.capabilities\"}";
        var dupToken = StrictLabEncoding.B64(System.Text.Encoding.UTF8.GetBytes(dupHeader)) + ".e30." + sig64;
        Assert.Equal(StrictLabClosedVerifier.Check.Invalid,
            StrictLabClosedVerifier.Verify(dupToken, "cap-lab", "ohpp.pc1.capabilities",
                StrictLabInventory.PaymentPointGenerator, 8192, 5120));
        // Oversized array (17 items > 16) in payload.
        var bigPayload = "{\"a\":[" + string.Join(",", Enumerable.Repeat("1", 17)) + "]}";
        var bigToken = StrictLabEncoding.B64(System.Text.Encoding.UTF8.GetBytes("{\"alg\":\"ES256\",\"kid\":\"cap-lab\",\"typ\":\"ohpp.pc1.capabilities\"}"))
            + "." + StrictLabEncoding.B64(System.Text.Encoding.UTF8.GetBytes(bigPayload)) + "." + sig64;
        Assert.Equal(StrictLabClosedVerifier.Check.Invalid,
            StrictLabClosedVerifier.Verify(bigToken, "cap-lab", "ohpp.pc1.capabilities",
                StrictLabInventory.PaymentPointGenerator, 8192, 5120));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("digest")]
    [InlineData("grant")]
    public async Task Recovery_requires_the_independent_issuance_marker(string mismatch)
    {
        await SeedCleanAsync();
        await SetupToIntentAsync();
        fixture.Expected = mismatch switch
        {
            "digest" => fixture.Expected! with { IssuedIntentDigest = StrictLabInventory.ScriptDigestExpected },
            "grant" => fixture.Expected! with { IntentGrantRef = "other:intent-lab" },
            _ => null
        };
        var result = await Ceremony(8).IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, result.Outcome);
        Assert.Null(result.IntentToken);
    }

    [Theory]
    [InlineData(5120, StrictLabCodec.TokenCheck.Pass)]
    [InlineData(5121, StrictLabCodec.TokenCheck.Invalid)]
    public void Signed_payload_limit_is_inclusive(int length, StrictLabCodec.TokenCheck expected)
    {
        const string template = "{\"pad\":\"\",\"v\":1}";
        var payload = template.Insert(8, new string('a', length - template.Length));
        var token = fixture.Keys.SignToken(fixture.Keys.IntentSigner, StrictLabInventory.IntentKid,
            StrictLabShapes.IntentTyp, Encoding.UTF8.GetBytes(payload));
        Assert.Equal(expected, StrictLabCodec.VerifyEs256(token, StrictLabInventory.IntentKid, StrictLabShapes.IntentTyp,
            fixture.Keys.PointOf(fixture.Keys.IntentSigner), 8192, 5120));
    }
}
