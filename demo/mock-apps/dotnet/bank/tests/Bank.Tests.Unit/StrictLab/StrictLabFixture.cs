using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;

namespace Bank.Tests.Unit.StrictLab;

/// <summary>
/// Test-side synthetic authority. Purpose-scoped key material lives ONLY
/// here (never in production code): Resolver capability signer, provider
/// status signer, and the separate synthetic Bank Intent signer.
/// Independent expected digests are derived in Python (sealed in the
/// engineering record) and pinned as literals; no production encoder is
/// trusted for the fixed expectations.
/// </summary>
public sealed class StrictLabTestKeys : IDisposable
{
    public ECDsa CapabilitySigner { get; } = Create();
    public ECDsa ProviderSigner { get; } = Create();
    public ECDsa IntentSigner { get; } = Create();

    private static ECDsa Create() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string PointOf(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var point = new byte[65];
        point[0] = 0x04;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        return StrictLabEncoding.B64(point);
    }

    public string SignToken(ECDsa key, string kid, string typ, byte[] payloadJcs)
    {
        var header = "{\"alg\":\"ES256\",\"kid\":\"" + kid + "\",\"typ\":\"" + typ + "\"}";
        var input = StrictLabEncoding.B64(Encoding.UTF8.GetBytes(header)) + "."
            + StrictLabEncoding.B64(payloadJcs);
        var raw = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + StrictLabEncoding.B64(raw);
    }

    public void Dispose() { CapabilitySigner.Dispose(); ProviderSigner.Dispose(); IntentSigner.Dispose(); }
}

/// <summary>Test intent signer adapter (purpose-scoped synthetic key).</summary>
public sealed class TestIntentSigner(ECDsa key, string kid) : IStrictLabIntentSigner
{
    public string Kid => kid;
    public int Calls { get; private set; }
    public byte[] Sign(string signingInputAscii)
    {
        Calls++;
        return key.SignData(Encoding.ASCII.GetBytes(signingInputAscii), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

/// <summary>The fixed lab run inventory (corrected contract sections 3-4).
/// All literals are the approved synthetic run values; digests pinned
/// here were independently derived (Python) from the frozen profile.</summary>
public static class StrictLabInventory
{
    public const long T = 2000000000L;
    public const string Environment = "demo-isolated";
    public const string BankId = "lab-bank";
    public const string ResolverId = "lab-resolver";
    public const string TenantId = "lab-tenant";
    public const string SubjectId = "lab-subject";
    public const string RegistrationId = "lab-registration";
    public const string BankOrigin = "https://lab-bank.invalid";
    public const string ResolverOrigin = "https://lab-resolver.invalid";
    public const string MandateId = "lab-mandate";
    public const string InitiationId = "lab-initiation";
    public const string OperationId = "lab-operation";
    public const string RequestId = "lab-request";
    public const string OriginatorNamespace = "lab-originator-ns";
    public const string OriginatorPrincipal = "lab-originator";
    public const string LimitsId = "lab-limits";
    public const string PolicyId = "lab-policy";
    public const string TrustSetId = "lab-trust";
    public const string QualificationId = "lab-script-1";
    public const string CapabilityKid = "cap-lab";
    public const string ProviderKid = "provider-lab";
    public const string IntentKid = "intent-lab";
    public const string CredentialId = "lab-credential";
    public const string ClockKeyId = "lab-clock-key";
    public const string EnrollmentRecordId = "lab-enrollment-record";
    // Independent derivations (Python, frozen profile):
    public const string ScriptBytesAscii = "ohpp lab script 1 sealed bytes for lab-bank-transfer";
    public const string PaymentPointGenerator = "BGsX0fLhLEJH-Lzm5WOkQPJ3A32BLeszoPShOUXYmMKWT-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU";
    public const string KeyRefGenerator = "6iuGXbxhvaQEedbQFry5tG8KhIRBw69yrReF1b4q_nc";
    public const string ScriptDigestExpected = "HkbTT0bUv4VfqqfbEzfdzRDhd6Av1k5KA-m_UepWAc0";
    public const string DiscoveryNonce = "BQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU";
    public const string Challenge = "BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcH";
    public const long CapIssuedAt = T + 5;
    public const long CapExpiresAt = T + 65;
    public const long IntentIssuedAt = T + 8;
    public const long IntentExpiresAt = T + 308;
    public static long Ms(long secondsFromT) => (T + secondsFromT) * 1000L;

    public static StrictLabScope Scope => new(Environment, BankId, ResolverId, TenantId, SubjectId, RegistrationId, BankOrigin, ResolverOrigin);
    public static StrictLabTerms Terms => new("Lab Bank", "Lab Supplier", "lab-source", "lab-destination", "lab-transfer", 1, "transfer", "now-once", "GBP", 1234, 0, 1234);
    public static StrictLabSelection Selection => new(StrictLabShapes.LabProfile, StrictLabShapes.LabEvidenceClass, StrictLabShapes.LabSuite, StrictLabShapes.LabDecisionBinding, StrictLabShapes.LabMethod, 1, 1, 1, 1, QualificationId);
    public static StrictLabEnrollmentRef Enrollment => new(CredentialId, 1, KeyRefGenerator);
    public static StrictLabFloor Floor => new(Scope, PolicyId, LimitsId, TrustSetId, QualificationId, 1,
        new[] { "exact-action-signature", "synthetic-attempt-binding" }, new[] { Selection });
    public static StrictLabLimits Limits => new(LimitsId, 1234, 1234, "GBP", 0);
    public static StrictLabQualification Qualification => new(1, QualificationId, Scope, ScriptDigestExpected, TrustSetId);
    public static string QualificationDigest => StrictLabShapes.QualificationDigest(Qualification);
    public static StrictLabEnrollmentRecord EnrollmentRecord => new(1, EnrollmentRecordId, Scope, Selection, Enrollment,
        PaymentPointGenerator, ClockKeyId, new TypedRef(QualificationId, QualificationDigest),
        new StrictLabClock("lab-clock-bank", Ms(3), Ms(3)), 3);
    public static string EnrollmentRecordDigest => StrictLabShapes.EnrollmentRecordDigest(EnrollmentRecord);
    public static StrictLabClock ProvClock(long s) => new("lab-clock-bank", Ms(s), Ms(s));

    public static StrictLabHeldSnapshotJson Snapshot(StrictLabTestKeys keys, string? providerTokenOverride = null, Action<StrictLabHeldSnapshotJson>? mutate = null)
    {
        var capPoint = keys.PointOf(keys.CapabilitySigner);
        var provPoint = keys.PointOf(keys.ProviderSigner);
        var providerPayload = ProviderStatusJcs();
        var providerToken = providerTokenOverride ?? keys.SignToken(keys.ProviderSigner, ProviderKid, StrictLabShapes.ProviderStatusTyp, providerPayload);
        var observationDigest = StrictLabEncoding.Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(providerToken));
        var import = new StrictLabStatusImport("lab-provider-import-1", Scope, ResolverId, RegistrationId, 1,
            observationDigest, new StrictLabClock("lab-clock-bank", Ms(2), Ms(2)), 1);
        var provider = new StrictLabProviderOriginal(ResolverId, "registration", RegistrationId, 1, "active", providerToken,
            new StrictLabClock("lab-clock-resolver", Ms(1), Ms(1)), Ms(0), Ms(100), Scope);
        var wideLo = Ms(0); var wideHi = Ms(1000);
        List<StrictLabGrant> grants =
        [
            new("ohpp.pc1.initiation", BankId, OriginatorPrincipal, Scope, InitiationId, wideLo, wideHi, wideLo, wideHi, 1),
            new("ohpp.pc1.capabilities", ResolverId, CapabilityKid, Scope, "capabilities", wideLo, wideHi, wideLo, wideHi, 2),
            new("ohpp.pc1.intent", BankId, IntentKid, Scope, "intent", wideLo, wideHi, wideLo, wideHi, 3),
            new("ohpp.pc1.bank-registration", BankId, "principal-lab", Scope, RegistrationId, wideLo, wideHi, wideLo, wideHi, 4),
            new("ohpp.pc1.resolver-principal", BankId, "principal-lab", Scope, RegistrationId, wideLo, wideHi, wideLo, wideHi, 6),
            new("ohpp.pc1.lab-enrollment", BankId, "lab-enroller", Scope, EnrollmentRecordId, wideLo, wideHi, wideLo, wideHi, 5),
        ];
        var snapshot = new StrictLabHeldSnapshotJson
        {
            Scope = Scope, Environment = Environment, MandateId = MandateId, MandateRevision = 1, MandateLimitMinor = 10000,
            InstructionTerms = Terms, CurrentDestinationRevision = 1, AvailableMinor = 10000,
            Limits = Limits, Floor = Floor, Qualification = Qualification, QualificationRefDigest = QualificationDigest,
            SealedScriptBytesB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(ScriptBytesAscii)),
            EnrollmentRecord = EnrollmentRecord, EnrollmentRecordRefDigest = EnrollmentRecordDigest,
            ExpectedSelection = Selection, CapabilityKid = CapabilityKid, CapabilityPointB64Url = capPoint, ResolverPrincipalKid = "principal-lab",
            IntentKid = IntentKid, IntentPointB64Url = keys.PointOf(keys.IntentSigner),
            IntentGrant = grants.First(g => g.Purpose == "ohpp.pc1.intent"),
            Grants = grants,
            BankStatuses =
            [
                new(BankId, "policy", PolicyId, 1, "active", Ms(0), Ms(100), Scope, ProvClock(0), 1),
                new(BankId, "qualification", QualificationId, 1, "active", Ms(0), Ms(100), Scope, ProvClock(0), 2),
                new(BankId, "trust", TrustSetId, 1, "active", Ms(0), Ms(100), Scope, ProvClock(0), 3),
                new(BankId, "registration", RegistrationId, 1, "active", Ms(0), Ms(100), Scope, ProvClock(0), 4),
                new(BankId, "enrollment", EnrollmentRecordId, 1, "active", Ms(3), Ms(100), Scope, ProvClock(3), 5),
            ],
            ProviderObservations = [new StrictLabStatusObservation(provider.AuthorityId, provider.Kind, provider.ResourceId, provider.Sequence, provider.State, provider.EffectiveAtMs, provider.ValidUntilMs, provider.Scope, provider.Observed, 1)],
            ProviderImports = [import],
            ProviderOriginal = provider,
            ProviderStatusKid = ProviderKid, ProviderPointB64Url = provPoint,
            TrustSetId = TrustSetId, TrustDescriptor = "lab-trust-descriptor-v1",
            ExpectedDiscoveryNonce = DiscoveryNonce, ExpectedOperationId = OperationId,
            ExpectedRequestId = RequestId, ExpectedChallenge = Challenge,
            EnrollmentStartClock = ProvClock(2), EnrollmentFinishClock = ProvClock(3),
            PolicyRecordJcsB64 = Convert.ToBase64String(StrictLabShapes.PolicyRecordJcs(PolicyId, 1, LimitsId)),
            TrustRecordJcsB64 = Convert.ToBase64String(StrictLabShapes.TrustRecordJcs(TrustSetId, "lab-trust-descriptor-v1")),
            ExpectedFirstImportId = "lab-provider-import-1", ExpectedFirstImportOrder = 1,
        };
        snapshot.ExpectedFirstImportDigest = import.ObservationDigest;
        snapshot.ProviderImports = [import];
        mutate?.Invoke(snapshot);
        return snapshot;
    }

    public static byte[] ProviderStatusJcs(string state = "active", long sequence = 1)
    {
        var json = "{\"authorityId\":\"" + ResolverId + "\",\"effectiveAt\":" + Ms(0)
            + ",\"kind\":\"registration\",\"observed\":{\"hi\":" + Ms(1) + ",\"lo\":" + Ms(1)
            + ",\"sourceId\":\"lab-clock-resolver\"},\"resourceId\":\"" + RegistrationId
            + "\",\"scope\":" + ScopeJcs()
            + ",\"sequence\":" + sequence + ",\"state\":\"" + state + "\",\"v\":1,\"validUntil\":" + Ms(100) + "}";
        return Encoding.UTF8.GetBytes(json);
    }

    public static string ScopeJcs()
    {
        var s = Scope;
        return "{\"bankId\":\"" + s.BankId + "\",\"bankOrigin\":\"" + s.BankOrigin + "\",\"environment\":\"" + s.Environment
            + "\",\"registrationId\":\"" + s.RegistrationId + "\",\"resolverId\":\"" + s.ResolverId
            + "\",\"resolverOrigin\":\"" + s.ResolverOrigin + "\",\"subjectId\":\"" + s.SubjectId + "\",\"tenantId\":\"" + s.TenantId + "\"}";
    }

    public static byte[] CapabilitiesJcs(long issuedAt, long expiresAt, string nonce, IReadOnlyList<string>? offerJsons = null)
    {
        var offers = offerJsons ?? DefaultOfferJsons();
        var json = "{\"discoveryNonce\":\"" + nonce + "\",\"expiresAt\":" + expiresAt + ",\"issuedAt\":" + issuedAt
            + ",\"offers\":[" + string.Join(",", offers) + "],\"scope\":" + ScopeJcs() + ",\"v\":1}";
        return Encoding.UTF8.GetBytes(json);
    }

    public static string SelectionJson()
    {
        var s = Selection;
        return "{\"decisionBinding\":\"" + s.DecisionBinding + "\",\"evidenceClass\":\"" + s.EvidenceClass
            + "\",\"method\":\"" + s.Method + "\",\"methodVersion\":1,\"options\":{\"qualificationId\":\"" + QualificationId
            + "\"},\"profile\":\"" + s.Profile + "\",\"profileVersion\":1,\"suite\":\"" + s.Suite
            + "\",\"templateVersion\":1,\"termsVersion\":1}";
    }

    public static string EnrollmentJson() =>
        "{\"credentialId\":\"" + CredentialId + "\",\"epoch\":1,\"keyRef\":\"" + KeyRefGenerator + "\"}";

    public static string OfferJson(string selectionJson, string enrollmentJson) =>
        "{\"enrollment\":" + enrollmentJson + ",\"selection\":" + selectionJson + "}";

    public static List<string> DefaultOfferJsons() => [OfferJson(SelectionJson(), EnrollmentJson())];

    public static byte[] InitiationBytes() => StrictLabShapes.BuildInitiation(Scope, MandateId, InitiationId, Terms);

    public static string JsonOf(object value) => JsonSerializer.Serialize(value);
}
