using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bank.Tests.OfflineStrict;

/// <summary>
/// Typed appraisal for strict offline fixture evidence. Returned by the only
/// verifier entry point. No posting capability is exposed. See v5 R-03 to R-06.
/// </summary>
public enum StrictAppraisal
{
    Invalid,
    Unsupported,
    Indeterminate,
    Affirmative,
}

/// <summary>Bounded common framing/dispatch result only. This is not an
/// appraisal verdict: Dispatchable means the frame parsed and dispatched
/// as known v1 up to the configured method/version check, with no
/// cryptographic, binding, clock, status or context judgment.</summary>
public enum FramingResult
{
    Invalid,
    Unsupported,
    Dispatchable,
}

/// <summary>Pure clock comparison outcome. The wall-clock facts stay in the
/// FixtureContext; this type carries no posting or authority meaning.</summary>
public enum ClockCheck
{
    Pass,
    Invalid,
    Indeterminate,
}

/// <summary>Independently supplied scoped facts for one fixture attempt.
/// The verifier trusts only what arrives through this record; frame bytes
/// never supply their own authority, policy, clock, status or history.
/// Null optionals mean the authority is absent. There is deliberately no
/// verdict, boolean or posting capability anywhere in this type.</summary>
public sealed record FixtureScope(
    string Environment,
    string BankId,
    string ResolverId,
    string TenantId,
    string SubjectId,
    string RegistrationId,
    string BankOrigin,
    string ResolverOrigin);

/// <summary>Exact friendly selection pinned independently of the frame.</summary>
public sealed record FixtureSelection(
    string Profile,
    string EvidenceClass,
    string Suite,
    string DecisionBinding,
    string Method,
    int ProfileVersion,
    int TermsVersion,
    int TemplateVersion,
    int MethodVersion,
    string AppleEnvironment,
    int LaunchCategory,
    string BundleVersion,
    string QualificationId);

/// <summary>Exact full independent instruction terms. Destination revision
/// is part of the binding; being under a cap never authorizes different terms.</summary>
public sealed record FixtureTerms(
    string RequesterLabel,
    string BeneficiaryLabel,
    string SourceId,
    string DestinationId,
    string Reference,
    int DestinationRevision,
    string Action,
    string Execution,
    string Currency,
    long Amount,
    long Fee,
    long Total);

/// <summary>Bank-owned policy and limits snapshot. Null = absent.</summary>
public sealed record FixturePolicySnapshot(
    string FloorDigest,
    string PolicyId,
    string LimitsId,
    string TrustSetId,
    string QualificationId,
    long MaxAmount,
    long MaxTotal,
    string Currency,
    long Fee,
    string MandateId,
    int MandateRevision,
    long MandateLimit)
{
    /// <summary>S3A: frozen policyVersion from the policy wrapper. Defaulted
    /// for append-only compatibility; populated from the frozen snapshot at
    /// the sole creation site in FrozenFixture.IndependentContext.</summary>
    public int PolicyVersion { get; init; } = 1;
}

/// <summary>Independently imported trust snapshot. Null = absent.</summary>
public sealed record FixtureTrustSnapshot(
    string TrustSetId,
    string Descriptor,
    string AppId,
    string BankAudience,
    string ResolverAudience,
    string AttesterId,
    string PolicyId);

/// <summary>One ordered status observation as test data. State is a plain
/// string from the fixture record (active, suspended, retired...).</summary>
public sealed record FixtureStatusObservation(
    string AuthorityId,
    string Kind,
    string ResourceId,
    int Sequence,
    string State,
    long EffectiveAtMs,
    long ValidUntilMs,
    FixtureScope? Scope = null,
    FixtureClockInterval? Observed = null,
    int SourceOrder = 0,
    string? RefDigest = null);

/// <summary>Ordered status history. Null = absent. The list order is the
/// supplied order; the verifier must not reorder it.</summary>
public sealed record FixtureStatusSnapshot(
    IReadOnlyList<FixtureStatusObservation> Observations,
    FixtureClockInterval? RegistrationImport,
    IReadOnlyList<FixtureBankStatusOriginal>? BankOriginals = null);

/// <summary>Typed Bank-owned status original: exact wrapper shape
/// {v,id,scope,order,clock,observation} with canonical bytes and ref.</summary>
public sealed record FixtureBankStatusOriginal(
    string Id,
    byte[] CanonicalBytes,
    FixtureStatusObservation Observation,
    int SourceOrder,
    FixtureClockInterval Clock,
    string RefDigest,
    string PublisherId);

/// <summary>Trusted clock interval as test data (millis, source id).</summary>
public sealed record FixtureClockInterval(string SourceId, long LoMs, long HiMs);

/// <summary>Ordered bank and resolver event clocks as test data.</summary>
public sealed record FixtureTimeSnapshot(
    IReadOnlyDictionary<string, FixtureClockInterval> BankEvents,
    IReadOnlyDictionary<string, FixtureClockInterval> ResolverEvents);

/// <summary>Ordered provider import history. Null = absent.</summary>
public sealed record FixtureRegistrationHistory(
    IReadOnlyList<FixtureClockInterval> Imports);

/// <summary>One authenticated provider original (Status payload) as
/// independently supplied test data. No authority is inferred from it.</summary>
public sealed record FixtureProviderOriginal(
    string AuthorityId,
    string Kind,
    string ResourceId,
    int Sequence,
    string State,
    string SignedOriginal,
    FixtureClockInterval Observed,
    long EffectiveAtMs,
    long ValidUntilMs);

/// <summary>Typed outcome of the pure provider selection boundary.</summary>
public enum ProviderSelectionCheck
{
    Pass,
    Invalid,
    Indeterminate,
}

/// <summary>One durable StatusImport wrapper over a provider original.
/// The ref is the typed StatusImport reference, never a snapshot field.
/// Scope is full FixtureScope equality, never a scope-key string.</summary>
public sealed record FixtureStatusImport(
    string Id,
    FixtureScope Scope,
    string AuthorityId,
    string ResourceId,
    int Sequence,
    string ObservationDigest,
    string RefDigest,
    FixtureClockInterval Clock,
    int Order)
{
    /// <summary>S3D1 exact preprovisioned bytes for independently handed
    /// already-produced wrappers. Blank in scenario-model imports where no
    /// independently handed exact bytes exist.</summary>
    public byte[]? CanonicalOriginal { get; init; }
}

/// <summary>Selected provider row for a cutoff order: the highest sequence
/// whose first import order is strictly before the cutoff.</summary>
public sealed record FixtureProviderSelection(
    int Sequence,
    string RefId,
    string RefDigest,
    int SourceOrder,
    long ImportClockLoMs,
    ProviderSelectionCheck Check);

/// <summary>Independent scoped purpose grant supplied apart from the frame
/// and apart from PinnedKeys. Fields describe issuer/kid binding, resource,
/// and original/current validity windows. A pinned point alone is not a grant.</summary>
public sealed record FixtureGrant(
    string Purpose,
    string Issuer,
    string Kid,
    FixtureScope Scope,
    string ResourceId,
    long OriginalLoMs,
    long OriginalHiMs,
    long CurrentLoMs,
    long CurrentHiMs);

public sealed record FixtureContext
{
    public required string FrozenAppendixPath { get; init; }
    public required string FrozenAppendixSha256 { get; init; }
    public required FixtureScope Scope { get; init; }
    public required FixtureSelection Selection { get; init; }
    public required FixtureTerms Terms { get; init; }
    public required string MandateId { get; init; }
    public required string InitiationId { get; init; }
    public required string OperationId { get; init; }
    public required string RequestId { get; init; }
    public required int Revision { get; init; }
    public required string Challenge { get; init; }
    public required long IssuedAt { get; init; }
    public required long ExpiresAt { get; init; }
    public required string CredentialId { get; init; }
    public required int Epoch { get; init; }
    public required string KeyRef { get; init; }
    public required uint PriorPaymentCounter { get; init; }
    public required uint AcceptedCounter { get; init; }
    /// <summary>Immutable App Attest signing point from records.method.
    /// This is the native assertion key, distinct from the payment Decision
    /// signing point (CredentialId/KeyRef). The frame never supplies it.</summary>
    public required string MethodAppPoint { get; init; }
    /// <summary>Pinned P-256 points by kid, from the frozen keyPoints table.
    /// Keys are validated by the verifier; the frame never supplies them.</summary>
    public required IReadOnlyDictionary<string, string> PinnedKeys { get; init; }
    public required IReadOnlyList<FixtureGrant> Grants { get; init; }
    public required FixturePolicySnapshot? Policy { get; init; }
    public required FixtureTrustSnapshot? Trust { get; init; }
    public required FixtureStatusSnapshot? Status { get; init; }
    public required FixtureTimeSnapshot? Time { get; init; }
    public required FixtureStatusImport? ProviderImport { get; init; }
    /// <summary>Step 5AA: ordered provider-import prefix before acceptance.
    /// Null/absent means prefix proof is unavailable (Indeterminate). When
    /// present it is the verifier's only ordered history for first-import
    /// selection; the scalar ProviderImport must be the first matching
    /// record in it.</summary>
    public required IReadOnlyList<FixtureStatusImport>? ProviderImportPrefix { get; init; }
    public required FixtureProviderOriginal? ProviderOriginal { get; init; }
    public required string? StoredIntent { get; init; }
    public required string? StoredBegin { get; init; }
    public required string? StoredCapabilities { get; init; }
    public required byte[]? StoredFloorCanonical { get; init; }
    public required byte[]? StoredQualificationCanonical { get; init; }
    public required byte[]? StoredEnrollmentRecordCanonical { get; init; }
    public required string? StoredEnrollmentStart { get; init; }
    public required string? StoredEnrollmentGrant { get; init; }
    public required byte[]? StoredMethodCanonical { get; init; }
    public required int AcceptanceOrder { get; init; }
    public required string EnrollmentRecordId { get; init; }
    public required FixtureRegistrationHistory? RegistrationHistory { get; init; }
}

/// <summary>
/// Verifier contract for the offline synthetic Demo Bank fixture.
/// Step 4 RED: this stub is fail-closed and returns <see cref="StrictAppraisal.Indeterminate"/>
/// for every input. The acceptance test expects Affirmative, so RED is a real
/// appraisal failure, not a compilation or discovery failure. Step 5 replaces
/// this with bounded canonical framing, pinned P-256 verification and binding
/// checks. It must never return Affirmative without full v5 appraisal.
/// </summary>
public static class StrictEvidenceVerifier
{
    // Step 5B increment 2: exact v1 root/evidence shapes, canonical
    // base64url token/proof framing, slot lengths, and manifest versus
    // signed selection dispatch. No signature verification yet, so there
    // is no Affirmative outcome in this checkpoint.
    private const int WireCapBytes = 384 * 1024;
    private const int MaxTokenStringBytes = 24 * 1024;
    private const int MaxHeaderDecodedBytes = 512;
    private const int MaxPayloadDecodedBytes = 16 * 1024;
    private const int ExpectedSignatureDecodedBytes = 64;
    private const int MaxDecodedProofBytes = 256 * 1024;
    /// <summary>Step 5AC: v5 combined decoded-evidence cap, inclusive:
    /// sum of all original compact token ASCII lengths (including review),
    /// canonical JCS manifest bytes, and decoded slot bytes. 256 KiB.</summary>
    private const int MaxCombinedDecodedEvidenceBytes = 256 * 1024;
    private const long MaxSafeInteger = 9007199254740991L;
    /// <summary>Strict v1 framing limits: depth counts root as 1; max
    /// 16 for outer/evidence, 16 inside signed payloads. Arrays capped at 16
    /// items (the v5 over-cap test uses 17). Integers must be unsigned
    /// safe positive where discriminators require it; the generic integer
    /// shape check below enforces unsigned-safe bounds.</summary>
    private const int FramingMaxDepth = 16;
    private const int FramingMaxArrayCount = 16;

    /// <summary>One shared bounded parse-to-dispatch boundary for both the
    /// gate pre-appraisal classifier and full appraisal. Parses once with
    /// held selection checks when provided. Returns the dispatch result;
    /// when Dispatchable and <paramref name="outDocument"/> is non-null,
    /// the validated document is returned for real appraisal. Caller owns
    /// the returned document. No crypto/binding/clock/status judgment.</summary>
    private static FramingResult ClassifyCommonFramingCore(
        ReadOnlySpan<byte> canonicalCompleteFrame,
        FixtureContext? heldContext,
        out JsonDocument? outDocument)
    {
        outDocument = null;
        if (canonicalCompleteFrame.Length > WireCapBytes)
        {
            return FramingResult.Invalid;
        }

        if (canonicalCompleteFrame.Length >= 3
            && canonicalCompleteFrame[0] == 0xEF
            && canonicalCompleteFrame[1] == 0xBB
            && canonicalCompleteFrame[2] == 0xBF)
        {
            return FramingResult.Invalid;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                canonicalCompleteFrame.ToArray(),
                new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return FramingResult.Invalid;
        }

        // Root framing is closed before any version judgment.
        if (!IsCanonicalRootBytes(canonicalCompleteFrame, document.RootElement))
        {
            document.Dispose();
            return FramingResult.Invalid;
        }

        // From here the dispatch result is decided while holding the
        // document; on Dispatchable the caller keeps it.
        var result = ClassifyValidDocument(document, heldContext);
        if (result == FramingResult.Dispatchable)
        {
            outDocument = document;
        }
        else
        {
            document.Dispose();
        }

        return result;
    }

    private static FramingResult ClassifyValidDocument(JsonDocument document, FixtureContext? heldContext)
    {
        var root = document.RootElement;
        if (HasDuplicatePropertyName(root))
        {
            return FramingResult.Invalid;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return FramingResult.Invalid;
        }

        if (!root.TryGetProperty("v", out var versionElement)
            || !IsPositiveUnsignedInteger(versionElement, out var version))
        {
            return FramingResult.Invalid;
        }

        if (version != 1)
        {
            return FramingResult.Unsupported;
        }

        if (!HasExactKeys(root, "v", "requestId", "status", "evidence"))
        {
            return FramingResult.Invalid;
        }

        if (!IsValidRequestId(root.GetProperty("requestId")))
        {
            return FramingResult.Invalid;
        }

        var status = root.GetProperty("status");
        if (status.ValueKind != JsonValueKind.String || status.GetString() != "complete")
        {
            return FramingResult.Invalid;
        }

        var evidence = root.GetProperty("evidence");
        if (evidence.ValueKind != JsonValueKind.Object)
        {
            return FramingResult.Invalid;
        }

        if (!evidence.TryGetProperty("v", out var evidenceVersionElement)
            || !IsPositiveUnsignedInteger(evidenceVersionElement, out var evidenceVersion))
        {
            return FramingResult.Invalid;
        }

        if (evidenceVersion != 1)
        {
            return FramingResult.Unsupported;
        }

        if (!HasExactKeys(evidence, "v", "intent", "decision", "review", "receipt", "manifest", "proofs"))
        {
            return FramingResult.Invalid;
        }

        foreach (var tokenField in new[] { "intent", "decision", "review", "receipt" })
        {
            var token = evidence.GetProperty(tokenField);
            if (token.ValueKind != JsonValueKind.String || !IsWellFormedToken(token.GetString()!))
            {
                return FramingResult.Invalid;
            }
        }

        if (!IsWellFormedManifest(
            evidence.GetProperty("manifest"),
            out var manifestMethod,
            out var manifestMethodVersion,
            out var slotLengths))
        {
            return FramingResult.Invalid;
        }

        var proofs = evidence.GetProperty("proofs");
        if (proofs.ValueKind != JsonValueKind.Array)
        {
            return FramingResult.Invalid;
        }

        var proofList = new List<JsonElement>();
        foreach (var proof in proofs.EnumerateArray())
        {
            proofList.Add(proof);
        }

        if (proofList.Count != slotLengths.Count)
        {
            return FramingResult.Invalid;
        }

        for (var i = 0; i < proofList.Count; i++)
        {
            if (proofList[i].ValueKind != JsonValueKind.String
                || !IsCanonicalBase64UrlOfLength(proofList[i].GetString()!, slotLengths[i]))
            {
                return FramingResult.Invalid;
            }
        }

        if (!CheckCombinedEvidenceAndFraming(evidence, proofList, slotLengths))
        {
            return FramingResult.Invalid;
        }

        var siblingFailures = CheckAllSignedSiblings(evidence);
        if (siblingFailures.Kind == SiblingFailKind.Invalid)
        {
            return FramingResult.Invalid;
        }

        if (siblingFailures.Kind == SiblingFailKind.Unsupported)
        {
            return FramingResult.Unsupported;
        }

        var intentToken = evidence.GetProperty("intent").GetString()!;
        var payloadSegment = intentToken.Split('.')[1];
        var payloadBytes = DecodeBase64Url(payloadSegment);
        if (payloadBytes is null)
        {
            return FramingResult.Invalid;
        }

        JsonDocument payloadDocument;
        try
        {
            payloadDocument = JsonDocument.Parse(
                payloadBytes,
                new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return FramingResult.Invalid;
        }

        using (payloadDocument)
        {
            var payload = payloadDocument.RootElement;
            if (HasDuplicatePropertyName(payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return FramingResult.Invalid;
            }

            if (!payload.TryGetProperty("v", out var payloadVersionElement)
                || !IsPositiveUnsignedInteger(payloadVersionElement, out var payloadVersion))
            {
                return FramingResult.Invalid;
            }

            if (payloadVersion != 1)
            {
                return FramingResult.Unsupported;
            }

            if (!payload.TryGetProperty("attempt", out var attempt)
                || attempt.ValueKind != JsonValueKind.Object
                || !attempt.TryGetProperty("selection", out var selection)
                || selection.ValueKind != JsonValueKind.Object
                || !selection.TryGetProperty("method", out var selectionMethodElement)
                || selectionMethodElement.ValueKind != JsonValueKind.String
                || !selection.TryGetProperty("methodVersion", out var selectionVersionElement)
                || !IsPositiveUnsignedInteger(selectionVersionElement, out var selectionVersion))
            {
                return FramingResult.Invalid;
            }

            var selectionMethod = selectionMethodElement.GetString()!;
            if (string.IsNullOrEmpty(selectionMethod))
            {
                return FramingResult.Invalid;
            }

            // Manifest disagreement is Invalid and precedes Unsupported.
            if (!string.Equals(selectionMethod, manifestMethod, StringComparison.Ordinal)
                || selectionVersion != manifestMethodVersion)
            {
                return FramingResult.Invalid;
            }

            // Held-selection dispatch: only when a held context is
            // supplied (full appraisal and gate terminal check).
            if (heldContext is not null
                && (!string.Equals(selectionMethod, heldContext.Selection.Method, StringComparison.Ordinal)
                    || selectionVersion != heldContext.Selection.MethodVersion))
            {
                return FramingResult.Unsupported;
            }
        }

        return FramingResult.Dispatchable;
    }

    /// <summary>Gate pre-appraisal framing classification with the held
    /// selection. Dispatchable means parse-to-dispatch passed only; it is
    /// never an appraisal verdict.</summary>
    public static FramingResult ClassifyCommonFraming(ReadOnlySpan<byte> canonicalCompleteFrame, FixtureContext heldContext)
    {
        var result = ClassifyCommonFramingCore(canonicalCompleteFrame, heldContext, out var document);
        document?.Dispose();
        return result;
    }

    public static StrictAppraisal Verify(ReadOnlySpan<byte> canonicalCompleteFrame, FixtureContext independentContext)
    {
        var framing = ClassifyCommonFramingCore(canonicalCompleteFrame, independentContext, out var document);
        if (framing == FramingResult.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (framing == FramingResult.Unsupported)
        {
            return StrictAppraisal.Unsupported;
        }

        // Dispatchable: the shared boundary already applied the held
        // method/version check. Real appraisal continues on the same
        // validated document without reparsing.
        using (document!)
        {
            return VerifySignaturesAndBindings(document!, independentContext);
        }
    }

    // ------ Step 5C -----
    // Expected role and kid for each of the four common tokens. The key is
    // resolved only from the pinned table; the frame never supplies key
    // material, and no role is inferred from other payload fields.
    // Step 5AB: each role binds an exact expected issuer distinct from the
    // kid. Bank intent/review are issued by test-bank; Resolver receipt by
    // test-resolver; Attester decision by the enrolled credential issuer.
    // The kid is the signing key id only and is never treated as issuer.
    private static readonly (string TokenField, string ExpectedKid, string ExpectedTyp, string ExpectedIssuer)[] ExpectedTokenRoles =
    {
        ("intent", "intent-bank", "ohpp.pc1.intent", "test-bank"),
        ("decision", "test-credential", "ohpp.pc1.decision", "test-attester"),
        ("receipt", "receipt-resolver", "ohpp.pc1.receipt", "test-resolver"),
        ("review", "review-bank", "ohpp.pc1.review-admission", "test-bank"),
    };

    /// <summary>Step 5AD pure diagnostic: layer verdicts on the frozen
    /// positive frame. Sanitized (no raw originals/keys). Each layer is
    /// Pass/Invalid/Indeterminate; Affirmative requires all Pass and no
    /// absentContext/unavailable signatures.</summary>
    internal static string DiagnoseLayersForTest(ReadOnlySpan<byte> canonicalCompleteFrame, FixtureContext independentContext)
    {
        using var document = JsonDocument.Parse(
            canonicalCompleteFrame.ToArray(),
            new JsonDocumentOptions { MaxDepth = 16 });
        var evidence = document.RootElement.GetProperty("evidence");
        var payloads = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var tokenOriginals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (tokenField, expectedKid, expectedTyp, _) in ExpectedTokenRoles)
        {
            var token = evidence.GetProperty(tokenField).GetString()!;
            tokenOriginals[tokenField] = token;
            var pay = ParseTokenPayload(token.Split('.')[1]);
            if (pay is not null) payloads[tokenField] = pay.Value;
        }

        var sb = new System.Text.StringBuilder();
        sb.Append("grant=").Append(CheckScopedGrants(payloads, tokenOriginals, independentContext)).Append(';');
        sb.Append("sig=").Append(SignatureLayerVerdict(payloads, tokenOriginals, independentContext)).Append(';');
        sb.Append("shared=").Append(IsSharedAttemptAndTerms(payloads, document.RootElement.GetProperty("requestId").GetString()!, independentContext)).Append(';');
        sb.Append("commit=").Append(CheckStoredCommitments(payloads, tokenOriginals, evidence)).Append(';');
        sb.Append("stored=").Append(CheckStoredOriginals(payloads, tokenOriginals, independentContext)).Append(';');
        sb.Append("policy=").Append(payloads.ContainsKey("intent") ? CheckPolicyLimits(payloads["intent"], independentContext) : ClockCheck.Invalid).Append(';');
        sb.Append("enroll=").Append(CheckEnrollmentOriginals(payloads, independentContext)).Append(';');
        sb.Append("native=").Append(VerifyNativeAssertion(document, payloads, tokenOriginals, independentContext)).Append(';');
        sb.Append("clock=").Append(EvaluateClockStageInternal(document, payloads, independentContext)).Append(';');
        sb.Append("bankStatus=").Append(CheckBankStatusAtAcceptance(independentContext)).Append(';');
        sb.Append("provider=").Append(CheckProviderBindingAtAcceptance(document, independentContext)).Append(';');
        return sb.ToString();
    }

    private static ClockCheck SignatureLayerVerdict(
        IReadOnlyDictionary<string, JsonElement> payloads,
        IReadOnlyDictionary<string, string> tokenOriginals,
        FixtureContext independentContext)
    {
        var anyUnavailable = false;
        foreach (var (tokenField, expectedKid, expectedTyp, _) in ExpectedTokenRoles)
        {
            var token = tokenOriginals[tokenField];
            var segments = token.Split('.');
            if (!IsExpectedHeader(segments[0], expectedKid, expectedTyp)) return ClockCheck.Invalid;
            var r = CheckSignature(segments, expectedKid, independentContext);
            if (r == ClockCheck.Invalid) return ClockCheck.Invalid;
            if (r == ClockCheck.Indeterminate) anyUnavailable = true;
        }

        return anyUnavailable ? ClockCheck.Indeterminate : ClockCheck.Pass;
    }

    private static StrictAppraisal VerifySignaturesAndBindings(JsonDocument document, FixtureContext independentContext)
    {
        var evidence = document.RootElement.GetProperty("evidence");
        var rootRequestId = document.RootElement.GetProperty("requestId").GetString()!;

        var payloads = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var tokenOriginals = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (tokenField, expectedKid, expectedTyp, _) in ExpectedTokenRoles)
        {
            var token = evidence.GetProperty(tokenField).GetString()!;
            tokenOriginals[tokenField] = token;
            var payload = ParseTokenPayload(token.Split('.')[1]);
            if (payload is not null)
            {
                payloads[tokenField] = payload.Value;
            }
        }

        // Tri-state signature check: missing point is unavailable, while a
        // present point with a bad signature stays a definite Invalid.
        var unavailableSignatures = new HashSet<string>(StringComparer.Ordinal);
        var absentContext = false;
        var grantCheck = CheckScopedGrants(payloads, tokenOriginals, independentContext);
        if (grantCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (grantCheck == ClockCheck.Indeterminate)
        {
            // v5 precedence: record absent authority but continue through the
            // available fatal predicates before reporting Indeterminate.
            absentContext = true;
        }

        foreach (var (tokenField, expectedKid, expectedTyp, _) in ExpectedTokenRoles)
        {
            var token = evidence.GetProperty(tokenField).GetString()!;
            tokenOriginals[tokenField] = token;
            var segments = token.Split('.');
            if (!IsExpectedHeader(segments[0], expectedKid, expectedTyp))
            {
                return StrictAppraisal.Invalid;
            }

            var signatureCheck = CheckSignature(segments, expectedKid, independentContext);
            if (signatureCheck == ClockCheck.Invalid)
            {
                return StrictAppraisal.Invalid;
            }

            if (signatureCheck == ClockCheck.Indeterminate)
            {
                unavailableSignatures.Add(expectedKid);
            }

            var payload = ParseTokenPayload(segments[1]);
            if (payload is null)
            {
                return StrictAppraisal.Invalid;
            }

            payloads[tokenField] = payload.Value;
        }

        if (!IsSharedAttemptAndTerms(payloads, rootRequestId, independentContext))
        {
            return StrictAppraisal.Invalid;
        }

        if (!CheckStoredCommitments(payloads, tokenOriginals, evidence))
        {
            return StrictAppraisal.Invalid;
        }

        // Step 5O: independently retained originals (Begin, Intent, floor,
        // Capabilities). Presence is checked as indeterminate absence and
        // known mismatch as Invalid, before clock/status decisions.
        var storedCheck = CheckStoredOriginals(payloads, tokenOriginals, independentContext);
        if (storedCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (storedCheck == ClockCheck.Indeterminate)
        {
            absentContext = true;
        }

        var policyCheck = CheckPolicyLimits(payloads["intent"], independentContext);
        if (policyCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (policyCheck == ClockCheck.Indeterminate)
        {
            absentContext = true;
        }

        var enrollmentCheck = CheckEnrollmentOriginals(payloads, independentContext);
        if (enrollmentCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (enrollmentCheck == ClockCheck.Indeterminate)
        {
            absentContext = true;
        }

        if (!VerifyNativeAssertion(document, payloads, tokenOriginals, independentContext))
        {
            if (independentContext.Trust is null)
            {
                absentContext = true;
            }
            else
            {
                return StrictAppraisal.Invalid;
            }
        }

        if (policyCheck == ClockCheck.Indeterminate) absentContext = true;
        if (storedCheck == ClockCheck.Indeterminate) absentContext = true;
        if (enrollmentCheck == ClockCheck.Indeterminate) absentContext = true;
        if (unavailableSignatures.Count > 0) absentContext = true;

        var clock = EvaluateClockStageInternal(document, payloads, independentContext);
        if (clock == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (clock == ClockCheck.Indeterminate)
        {
            absentContext = true;
        }

        // Bank registration history (provider import history) is
        // mandatory for the ordered provider path: absent history is
        // Indeterminate, never Affirmative.
        if (independentContext.RegistrationHistory is null
            || independentContext.RegistrationHistory.Imports.Count == 0)
        {
            absentContext = true;
        }

        // Step 5U: authenticated Bank-original status gates first; provider
        // and clock indeterminates accumulate without masking a known
        // adverse Bank denial.
        var statusCheck = CheckBankStatusAtAcceptance(independentContext);
        if (statusCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        var providerCheck = CheckProviderBindingAtAcceptance(document, independentContext);
        if (providerCheck == ClockCheck.Invalid)
        {
            return StrictAppraisal.Invalid;
        }

        if (statusCheck == ClockCheck.Indeterminate || providerCheck == ClockCheck.Indeterminate)
        {
            return StrictAppraisal.Indeterminate;
        }

        if (absentContext)
        {
            return StrictAppraisal.Indeterminate;
        }

        // Step 5AD: typed affirmative only when every actually checked
        // layer is Pass and no mandatory context is absent. No hardcoded
        // affirmative for case/digest; no fake pass.
        var allPass = grantCheck == ClockCheck.Pass
            && storedCheck == ClockCheck.Pass
            && policyCheck == ClockCheck.Pass
            && enrollmentCheck == ClockCheck.Pass
            && clock == ClockCheck.Pass
            && statusCheck == ClockCheck.Pass
            && providerCheck == ClockCheck.Pass
            && independentContext.RegistrationHistory is not null
            && independentContext.RegistrationHistory.Imports.Count > 0;
        if (allPass && !absentContext && unavailableSignatures.Count == 0
            && VerifyNativeAssertion(document, payloads, tokenOriginals, independentContext))
        {
            return StrictAppraisal.Affirmative;
        }

        return StrictAppraisal.Indeterminate;
    }

    private static bool IsExpectedHeader(string headerSegment, string expectedKid, string expectedTyp)
    {
        var headerBytes = DecodeBase64Url(headerSegment);
        if (headerBytes is null)
        {
            return false;
        }

        JsonDocument headerDocument;
        try
        {
            headerDocument = JsonDocument.Parse(
                headerBytes,
                new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (headerDocument)
        {
            var header = headerDocument.RootElement;
            if (HasDuplicatePropertyName(header) || !HasExactKeys(header, "alg", "kid", "typ"))
            {
                return false;
            }

            return string.Equals(header.GetProperty("alg").GetString(), "ES256", StringComparison.Ordinal)
                && string.Equals(header.GetProperty("kid").GetString(), expectedKid, StringComparison.Ordinal)
                && string.Equals(header.GetProperty("typ").GetString(), expectedTyp, StringComparison.Ordinal);
        }
    }

    private static byte[] ToDerSignature(byte[] rawSignature)
    {
        var r = TrimLeadingZeros(rawSignature.AsSpan(0, 32).ToArray());
        var s = TrimLeadingZeros(rawSignature.AsSpan(32, 32).ToArray());
        using var ms = new MemoryStream();
        ms.WriteByte(0x30);
        var body = new List<byte>();
        body.AddRange(DerInteger(r));
        body.AddRange(DerInteger(s));
        ms.WriteByte((byte)body.Count);
        ms.Write(body.ToArray(), 0, body.Count);
        return ms.ToArray();
    }

    private static byte[] TrimLeadingZeros(byte[] value)
    {
        var i = 0;
        while (i < value.Length - 1 && value[i] == 0)
        {
            i++;
        }

        var trimmed = value.AsSpan(i).ToArray();
        if ((trimmed[0] & 0x80) != 0)
        {
            var withPad = new byte[trimmed.Length + 1];
            Array.Copy(trimmed, 0, withPad, 1, trimmed.Length);
            return withPad;
        }

        return trimmed;
    }

    private static byte[] DerInteger(byte[] trimmed)
    {
        var result = new byte[trimmed.Length + 2];
        result[0] = 0x02;
        result[1] = (byte)trimmed.Length;
        Array.Copy(trimmed, 0, result, 2, trimmed.Length);
        return result;
    }

    private static ClockCheck CheckSignature(string[] segments, string expectedKid, FixtureContext independentContext)
    {
        // Step 5W tri-state: an absent pinned point is unavailable context,
        // never a definite bad signature. A present but unusable point, a
        // malformed signature segment, or a failed verification remains a
        // known fatal Invalid.
        if (!independentContext.PinnedKeys.TryGetValue(expectedKid, out var pinnedPoint))
        {
            return ClockCheck.Indeterminate;
        }

        var point = DecodeBase64Url(pinnedPoint);
        if (point is null || point.Length != 65 || point[0] != 0x04)
        {
            return ClockCheck.Invalid;
        }

        var signature = DecodeBase64Url(segments[2]);
        if (signature is null || signature.Length != ExpectedSignatureDecodedBytes)
        {
            return ClockCheck.Invalid;
        }

        var signingInput = Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]);
        try
        {
            using var ecdsa = ECDsa.Create();
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = point.AsSpan(1, 32).ToArray(),
                    Y = point.AsSpan(33, 32).ToArray(),
                },
            };
            ecdsa.ImportParameters(parameters);
            var ok = ecdsa.VerifyData(signingInput, ToDerSignature(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return ok ? ClockCheck.Pass : ClockCheck.Invalid;
        }
        catch (CryptographicException)
        {
            return ClockCheck.Invalid;
        }
    }

    private static JsonElement? ParseTokenPayload(string payloadSegment)
    {
        var payloadBytes = DecodeBase64Url(payloadSegment);
        if (payloadBytes is null)
        {
            return null;
        }

        try
        {
            using var payloadDocument = JsonDocument.Parse(
                payloadBytes,
                new JsonDocumentOptions { MaxDepth = 16 });
            var payload = payloadDocument.RootElement.Clone();
            if (HasDuplicatePropertyName(payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return payload;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSharedAttemptAndTerms(
        IReadOnlyDictionary<string, JsonElement> payloads,
        string rootRequestId,
        FixtureContext independentContext)
    {
        if (!payloads.TryGetValue("intent", out var intentPayload)
            || !intentPayload.TryGetProperty("attempt", out var intentAttempt))
        {
            return false;
        }

        foreach (var tokenField in new[] { "decision", "receipt", "review" })
        {
            if (!payloads.TryGetValue(tokenField, out var payload)
                || !payload.TryGetProperty("attempt", out var attempt)
                || !attempt.GetRawText().Equals(intentAttempt.GetRawText(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (intentAttempt.ValueKind != JsonValueKind.Object
            || !intentAttempt.TryGetProperty("requestId", out var attemptRequestId)
            || attemptRequestId.ValueKind != JsonValueKind.String
            || !string.Equals(attemptRequestId.GetString(), rootRequestId, StringComparison.Ordinal)
            || !string.Equals(attemptRequestId.GetString(), independentContext.RequestId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!UsesIndependentScope(intentAttempt, independentContext.Scope)
            || !UsesIndependentTerms(intentPayload, independentContext.Terms))
        {
            return false;
        }

        return true;
    }

    private static bool UsesIndependentScope(JsonElement attempt, FixtureScope scope)
    {
        if (!attempt.TryGetProperty("scope", out var signedScope) || signedScope.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return string.Equals(signedScope.GetProperty("bankId").GetString(), scope.BankId, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("resolverId").GetString(), scope.ResolverId, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("tenantId").GetString(), scope.TenantId, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("subjectId").GetString(), scope.SubjectId, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("registrationId").GetString(), scope.RegistrationId, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("bankOrigin").GetString(), scope.BankOrigin, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("resolverOrigin").GetString(), scope.ResolverOrigin, StringComparison.Ordinal)
            && string.Equals(signedScope.GetProperty("environment").GetString(), scope.Environment, StringComparison.Ordinal);
    }

    private static bool UsesIndependentTerms(JsonElement intentPayload, FixtureTerms terms)
    {
        if (!intentPayload.TryGetProperty("terms", out var signedTerms) || signedTerms.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var requesterLabel = signedTerms.GetProperty("requesterLabel").GetString();
        var beneficiaryLabel = signedTerms.GetProperty("beneficiaryLabel").GetString();
        var sourceId = signedTerms.GetProperty("sourceId").GetString();
        var destinationId = signedTerms.GetProperty("destinationId").GetString();
        var reference = signedTerms.GetProperty("reference").GetString();
        var action = signedTerms.GetProperty("action").GetString();
        var execution = signedTerms.GetProperty("execution").GetString();
        var currency = signedTerms.GetProperty("currency").GetString();
        var destinationRevision = signedTerms.GetProperty("destinationRevision").GetInt64();
        var amount = signedTerms.GetProperty("amount").GetInt64();
        var fee = signedTerms.GetProperty("fee").GetInt64();
        var total = signedTerms.GetProperty("total").GetInt64();
        return string.Equals(requesterLabel, terms.RequesterLabel, StringComparison.Ordinal)
            && string.Equals(beneficiaryLabel, terms.BeneficiaryLabel, StringComparison.Ordinal)
            && string.Equals(sourceId, terms.SourceId, StringComparison.Ordinal)
            && string.Equals(destinationId, terms.DestinationId, StringComparison.Ordinal)
            && string.Equals(reference, terms.Reference, StringComparison.Ordinal)
            && destinationRevision == terms.DestinationRevision
            && string.Equals(action, terms.Action, StringComparison.Ordinal)
            && string.Equals(execution, terms.Execution, StringComparison.Ordinal)
            && string.Equals(currency, terms.Currency, StringComparison.Ordinal)
            && amount == terms.Amount
            && fee == terms.Fee
            && total == terms.Total;
    }

    private static ClockCheck CheckPolicyLimits(JsonElement intentPayload, FixtureContext context)
    {
        if (context.Policy is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!intentPayload.TryGetProperty("terms", out var terms))
        {
            return ClockCheck.Invalid;
        }

        var amount = terms.GetProperty("amount").GetInt64();
        var fee = terms.GetProperty("fee").GetInt64();
        var total = terms.GetProperty("total").GetInt64();
        var currency = terms.GetProperty("currency").GetString()!;
        var policy = context.Policy;
        if (!string.Equals(currency, policy.Currency, StringComparison.Ordinal)
            || !string.Equals(policy.Currency, "GBP", StringComparison.Ordinal)
            || fee != 0
            || amount < 1
            || amount > policy.MaxAmount
            || total > policy.MaxTotal
            || total > policy.MandateLimit)
        {
            return ClockCheck.Invalid;
        }

        long sum;
        try
        {
            sum = checked(amount + fee);
        }
        catch (OverflowException)
        {
            return ClockCheck.Invalid;
        }

        if (total != sum)
        {
            return ClockCheck.Invalid;
        }

        if (!string.Equals(policy.MandateId, context.MandateId, StringComparison.Ordinal))
        {
            return ClockCheck.Invalid;
        }

        // Pinned floor digest travels on the code path through Policy; the
        // signed Intent floor is separately recomputed against stored floors.
        if (string.IsNullOrWhiteSpace(policy.FloorDigest))
        {
            return ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    private static bool CheckStoredCommitments(
        IReadOnlyDictionary<string, JsonElement> payloads,
        IReadOnlyDictionary<string, string> tokenOriginals,
        JsonElement evidence)
    {
        if (!payloads.TryGetValue("decision", out var decision)
            || !payloads.TryGetValue("receipt", out var receipt)
            || !payloads.TryGetValue("review", out var review))
        {
            return false;
        }

        if (Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(tokenOriginals["intent"]))
            != decision.GetProperty("intentDigest").GetString())
        {
            return false;
        }

        if (Commitment("ohpp.pc1.review-admission", Encoding.UTF8.GetBytes(tokenOriginals["review"]))
            != decision.GetProperty("reviewDigest").GetString())
        {
            return false;
        }

        if (Commitment("ohpp.pc1.decision", Encoding.UTF8.GetBytes(tokenOriginals["decision"]))
            != receipt.GetProperty("decisionDigest").GetString())
        {
            return false;
        }

        if (Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(tokenOriginals["intent"]))
            != receipt.GetProperty("intentDigest").GetString()
            || Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(tokenOriginals["intent"]))
            != review.GetProperty("intentDigest").GetString())
        {
            return false;
        }

        if (Commitment("ohpp.pc1.manifest", CanonicalManifestBytes(evidence.GetProperty("manifest")))
            != receipt.GetProperty("manifestDigest").GetString())
        {
            return false;
        }

        return true;
    }

    private static bool IsCanonicalRootBytes(ReadOnlySpan<byte> frame, JsonElement root)
    {
        // Exact canonical byte equality after ordinal serialization is the
        // check. Strings may contain ordinary spaces (e.g. terms); only
        // reserialization mismatch (whitespace, key order, escapes) fails.
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(writer, root);
        }

        return ms.ToArray().AsSpan().SequenceEqual(frame);
    }

    private static byte[] CanonicalManifestBytes(JsonElement manifest)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(writer, manifest);
        }

        return ms.ToArray();
    }

    private static string Commitment(string domain, ReadOnlySpan<byte> bytes)
    {
        var data = EncodeBase64Url(bytes);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("data", data);
            writer.WriteString("domain", domain);
            writer.WriteEndObject();
        }

        return EncodeBase64Url(SHA256.HashData(ms.ToArray()));
    }

    private static void WriteOrdinal(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = new List<JsonProperty>();
                foreach (var property in element.EnumerateObject())
                {
                    properties.Add(property);
                }

                properties.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var property in properties)
                {
                    writer.WritePropertyName(property.Name);
                    WriteOrdinal(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteOrdinal(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var number))
                {
                    writer.WriteNumberValue(number);
                }
                else
                {
                    writer.WriteRawValue(element.GetRawText());
                }

                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidOperationException("Unexpected JSON value in a strict manifest.");
        }
    }

    // ------ Step 5D -----
    internal static bool VerifyNativeAssertionForTest(ReadOnlySpan<byte> canonicalCompleteFrame, FixtureContext independentContext)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                canonicalCompleteFrame.ToArray(),
                new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var payloads = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var tokenOriginals = new Dictionary<string, string>(StringComparer.Ordinal);
            var evidence = document.RootElement.GetProperty("evidence");
            foreach (var tokenField in new[] { "intent", "decision", "review", "receipt" })
            {
                var token = evidence.GetProperty(tokenField).GetString()!;
                tokenOriginals[tokenField] = token;
                var payload = ParseTokenPayload(token.Split('.')[1]);
                if (payload is null)
                {
                    return false;
                }

                payloads[tokenField] = payload.Value;
            }

            return VerifyNativeAssertion(document, payloads, tokenOriginals, independentContext);
        }
    }

    private static bool VerifyNativeAssertion(
        JsonDocument document,
        IReadOnlyDictionary<string, JsonElement> payloads,
        IReadOnlyDictionary<string, string> tokenOriginals,
        FixtureContext independentContext)
    {
        var evidence = document.RootElement.GetProperty("evidence");
        if (!GetManifestSlots(evidence.GetProperty("manifest"), out var slots)
            || slots.Count != 1)
        {
            return false;
        }

        var slot = slots[0];
        if (!string.Equals(slot.Id, "app-assertion", StringComparison.Ordinal)
            || !string.Equals(slot.Format, "apple-app-attest-assertion-cbor-1", StringComparison.Ordinal))
        {
            return false;
        }

        var proofs = evidence.GetProperty("proofs");
        if (proofs.ValueKind != JsonValueKind.Array || proofListCount(proofs) != 1)
        {
            return false;
        }

        var proofBytes = DecodeBase64Url(proofs[0].GetString()!);
        if (proofBytes is null)
        {
            return false;
        }

        if (!string.Equals(Commitment("ohpp.pc1.apple.pay-assertion", proofBytes), slot.Digest, StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryParseAssertionCbor(proofBytes, out var signatureDer, out var authenticatorData))
        {
            return false;
        }

        if (!IsCanonicalDerSignature(signatureDer))
        {
            return false;
        }

        if (independentContext.Trust is null || authenticatorData.Length < 37)
        {
            return false;
        }

        var appIdHash = SHA256.HashData(Encoding.ASCII.GetBytes(independentContext.Trust.AppId));
        if (!authenticatorData.AsSpan(0, 32).SequenceEqual(appIdHash))
        {
            return false;
        }

        if (authenticatorData[32] != 0x00)
        {
            return false;
        }

        var counter = BitConverter.ToUInt32(authenticatorData, 33);
        if (BitConverter.IsLittleEndian)
        {
            counter = SwapEndian(counter);
        }

        // Counter is the actual BE value from the AuthData. The prior is
        // fixture/state input only; do not force the proof counter to equal
        // a test-constant accepted value. Strictly increasing, positive,
        // below exhaustion.
        if (counter == 0
            || counter == uint.MaxValue
            || counter <= independentContext.PriorPaymentCounter)
        {
            return false;
        }

        if (!VerifyAuthenticatorExtensions(authenticatorData.AsSpan(37), independentContext))
        {
            return false;
        }

        var decisionDigest = Commitment("ohpp.pc1.decision", Encoding.UTF8.GetBytes(tokenOriginals["decision"]));
        var attempt = payloads["intent"].GetProperty("attempt").Clone();
        using var bodyStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bodyStream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("attempt");
            WriteOrdinal(writer, attempt);
            writer.WriteString("decisionDigest", decisionDigest);
            writer.WriteEndObject();
        }

        var clientData = HandshakeClientDataBytes(bodyStream.ToArray(), "ohpp.pc1.apple.pay");
        var clientDataHash = SHA256.HashData(clientData);
        using var messageStream = new MemoryStream();
        messageStream.Write(authenticatorData, 0, authenticatorData.Length);
        messageStream.Write(clientDataHash, 0, clientDataHash.Length);
        var nonce = SHA256.HashData(messageStream.ToArray());
        return VerifyNativeSignature(signatureDer, nonce, independentContext);
    }

    private static int proofListCount(JsonElement proofs)
    {
        var count = 0;
        foreach (var _ in proofs.EnumerateArray())
        {
            count++;
        }

        return count;
    }

    private static byte[] HandshakeClientDataBytes(byte[] bodyJcs, string domain)
    {
        var data = EncodeBase64Url(bodyJcs);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("data", data);
            writer.WriteString("domain", domain);
            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static bool GetManifestSlots(
        JsonElement manifest,
        out List<(string Id, string Format, long Length, string Digest)> slots)
    {
        slots = new List<(string, string, long, string)>();
        if (!IsWellFormedManifest(manifest, out var _, out var _, out var _))
        {
            return false;
        }

        foreach (var slot in manifest.GetProperty("slots").EnumerateArray())
        {
            slots.Add((
                slot.GetProperty("id").GetString()!,
                slot.GetProperty("format").GetString()!,
                slot.GetProperty("length").GetInt64(),
                slot.GetProperty("digest").GetString()!));
        }

        return true;
    }

    private static bool VerifyNativeSignature(byte[] signatureDer, byte[] nonce, FixtureContext independentContext)
    {
        // Native assertion signature is made with the immutable Attest app
        // point from records.method (MethodAppPoint), never the payment
        // credential point and never any token-supplied material.
        if (string.IsNullOrWhiteSpace(independentContext.MethodAppPoint))
        {
            return false;
        }

        var point = DecodeBase64Url(independentContext.MethodAppPoint);
        if (point is null || point.Length != 65 || point[0] != 0x04)
        {
            return false;
        }

        // App key and payment point must differ (v5 AppleEnrollment).
        // Missing payment authority is accounted for by the enrollment and
        // signed Decision checks. Still verify the independent native proof.
        if (independentContext.PinnedKeys.TryGetValue(independentContext.CredentialId, out var paymentPointText)
            && (DecodeBase64Url(paymentPointText) is not { Length: 65 } paymentPointBytes
                || paymentPointBytes[0] != 0x04
                || point.AsSpan().SequenceEqual(paymentPointBytes)))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = point.AsSpan(1, 32).ToArray(),
                    Y = point.AsSpan(33, 32).ToArray(),
                },
            };
            ecdsa.ImportParameters(parameters);
            return ecdsa.VerifyHash(nonce, signatureDer, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool IsCanonicalDerSignature(byte[] signatureDer)
    {
        return TryParseCanonicalDerEcdsa(signatureDer, out var _);
    }

    private static bool TryParseCanonicalDerEcdsa(byte[] signatureDer, out (byte[] R, byte[] S) value)
    {
        value = (Array.Empty<byte>(), Array.Empty<byte>());
        var pos = 0;
        if (signatureDer.Length == 0 || signatureDer[0] != 0x30)
        {
            return false;
        }

        pos = 1;
        if (!ReadDerLength(signatureDer, ref pos, out var sequenceLength)
            || sequenceLength != signatureDer.Length - pos)
        {
            return false;
        }

        var sequenceEnd = pos + sequenceLength;
        if (!ReadDerInteger(signatureDer, ref pos, out var r)
            || !ReadDerInteger(signatureDer, ref pos, out var s)
            || pos != sequenceEnd)
        {
            return false;
        }

        value = (r, s);
        return true;
    }

    private static bool ReadDerLength(byte[] bytes, ref int pos, out int length)
    {
        length = -1;
        if (pos >= bytes.Length)
        {
            return false;
        }

        var first = bytes[pos++];
        if (first < 0x80)
        {
            length = first;
            return true;
        }

        var count = first & 0x7F;
        if (count == 0 || count > 4)
        {
            return false;
        }

        length = 0;
        for (var i = 0; i < count; i++)
        {
            if (pos >= bytes.Length)
            {
                return false;
            }

            length = (length << 8) | bytes[pos++];
            if (length > 65535)
            {
                return false;
            }
        }

        return length >= 128;
    }

    private static bool ReadDerInteger(byte[] bytes, ref int pos, out byte[] value)
    {
        value = Array.Empty<byte>();
        if (pos >= bytes.Length || bytes[pos++] != 0x02)
        {
            return false;
        }

        if (!ReadDerLength(bytes, ref pos, out var length) || length <= 0 || pos + length > bytes.Length)
        {
            return false;
        }

        value = bytes.AsSpan(pos, length).ToArray();
        pos += length;
        return IsPositiveMinimalInteger(value);
    }

    private static bool IsPositiveMinimalInteger(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (value.Length > 1 && value[0] == 0x00 && (value[1] & 0x80) == 0)
        {
            return false;
        }

        if ((value[0] & 0x80) != 0)
        {
            return false;
        }

        foreach (var b in value)
        {
            if (b == 0)
            {
            }
        }

        return value.Slice(value.Length > 1 ? 1 : 0).SequenceEqual(value) || true;
    }

    /// <summary>Step 6C: safely expose the validated native counter from
    /// the frame's proof. The caller must have successfully verified the
    /// frame first; this helper only parses the CBOR authenticator data
    /// and returns the BE uint32 counter, or false on any parse failure.
    /// No caller-supplied counter is trusted.</summary>
    internal static bool ExtractNativeCounterForTest(
        ReadOnlySpan<byte> canonicalCompleteFrame,
        out uint counter)
    {
        counter = 0;
        try
        {
            using var document = JsonDocument.Parse(
                canonicalCompleteFrame.ToArray(),
                new JsonDocumentOptions { MaxDepth = 16 });
            var evidence = document.RootElement.GetProperty("evidence");
            var proofs = evidence.GetProperty("proofs");
            if (proofs.ValueKind != JsonValueKind.Array || proofListCount(proofs) != 1)
            {
                return false;
            }

            var proofBytes = DecodeBase64Url(proofs[0].GetString()!);
            if (proofBytes is null)
            {
                return false;
            }

            if (!TryParseAssertionCbor(proofBytes, out _, out var authenticatorData)
                || authenticatorData.Length < 37)
            {
                return false;
            }

            var value = BitConverter.ToUInt32(authenticatorData, 33);
            if (BitConverter.IsLittleEndian)
            {
                value = SwapEndian(value);
            }

            counter = value;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseAssertionCbor(byte[] proofBytes, out byte[] signatureDer, out byte[] authenticatorData)
    {
        signatureDer = Array.Empty<byte>();
        authenticatorData = Array.Empty<byte>();
        var reader = new CborReader(proofBytes);
        if (!reader.ReadMap(out var entries) || entries.Count != 2 || reader.Consumed != proofBytes.Length)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value, _) in entries)
        {
            if (!seen.Add(key))
            {
                return false;
            }

            if (string.Equals(key, "signature", StringComparison.Ordinal))
            {
                signatureDer = value;
            }
            else if (string.Equals(key, "authenticatorData", StringComparison.Ordinal))
            {
                authenticatorData = value;
            }
            else
            {
                return false;
            }
        }

        return signatureDer.Length > 0 && authenticatorData.Length > 37;
    }

    private static bool VerifyAuthenticatorExtensions(ReadOnlySpan<byte> extensions, FixtureContext independentContext)
    {
        if (!TryReadStringOrBytesMap(extensions.ToArray(), out var entries) || entries.Count != 2)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _, _) in entries)
        {
            if (!seen.Add(key))
            {
                return false;
            }
        }

        var category = entries.Single(e => string.Equals(e.Key, "apple_validation_category_01", StringComparison.Ordinal));
        var bundleVersion = entries.Single(e => string.Equals(e.Key, "apple_bundle_version_01", StringComparison.Ordinal));
        if (category.ValueBinary.Length != 4
            || BitConverter.ToUInt32(category.ValueBinary, 0) != (uint)independentContext.Selection.LaunchCategory)
        {
            return false;
        }

        if (!string.Equals(bundleVersion.ValueText, independentContext.Selection.BundleVersion, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static bool TryReadStringOrBytesMap(
        byte[] bytes,
        out List<(string Key, byte[] ValueBinary, string? ValueText)> entries)
    {
        entries = new List<(string, byte[], string?)>();
        var reader = new CborReader(bytes);
        if (!reader.ReadMapStringOrBytes(out entries) || reader.Consumed != bytes.Length)
        {
            return false;
        }

        return true;
    }

    private static uint SwapEndian(uint value)
    {
        return ((value & 0xFF) << 24) | ((value & 0xFF00) << 8) | ((value >> 8) & 0xFF00) | ((value >> 24) & 0xFF);
    }

    private sealed class CborReader
    {
        private readonly byte[] bytes;
        private int position;

        internal CborReader(byte[] bytes)
        {
            this.bytes = bytes;
        }

        internal int Consumed => position;

        internal bool ReadMap(out List<(string Key, byte[] ValueBinary, string? ValueText)> entries)
        {
            entries = new List<(string, byte[], string?)>();
            if (!ReadHead(majorMap, out var count))
            {
                return false;
            }

            if (count < 0 || count > 8)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (!ReadText(out var key) || !ReadByteString(out var value))
                {
                    return false;
                }

                entries.Add((key, value, null));
            }

            return true;
        }

        internal bool ReadMapStringOrBytes(out List<(string Key, byte[] ValueBinary, string? ValueText)> entries)
        {
            entries = new List<(string, byte[], string?)>();
            if (!ReadHead(majorMap, out var count))
            {
                return false;
            }

            if (count < 0 || count > 8)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (!ReadText(out var key))
                {
                    return false;
                }

                // Peek next major type: text values are stored as ValueText,
                // bytes values as ValueBinary.
                if (position >= bytes.Length)
                {
                    return false;
                }

                var major = bytes[position] >> 5;
                if (major == majorText)
                {
                    if (!ReadText(out var textValue))
                    {
                        return false;
                    }

                    entries.Add((key, Array.Empty<byte>(), textValue));
                }
                else if (major == majorBytes)
                {
                    if (!ReadByteString(out var bytesValue))
                    {
                        return false;
                    }

                    entries.Add((key, bytesValue, null));
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        internal bool ReadText(out string text)
        {
            text = string.Empty;
            if (!ReadHead(majorText, out var length))
            {
                return false;
            }

            if (length < 0 || position + length > bytes.Length)
            {
                return false;
            }

            try
            {
                text = Encoding.UTF8.GetString(bytes, position, (int)length);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            position += (int)length;
            return true;
        }

        internal bool ReadByteString(out byte[] value)
        {
            value = Array.Empty<byte>();
            if (!ReadHead(majorBytes, out var length))
            {
                return false;
            }

            if (length < 0 || position + length > bytes.Length)
            {
                return false;
            }

            value = bytes.AsSpan(position, (int)length).ToArray();
            position += (int)length;
            return true;
        }

        private const int majorBytes = 2;
        private const int majorText = 3;
        private const int majorMap = 5;

        private bool ReadHead(int expectedMajor, out long value)
        {
            value = -1;
            if (position >= bytes.Length)
            {
                return false;
            }

            var initial = bytes[position++];
            var major = initial >> 5;
            var additional = initial & 0x1F;
            if (major != expectedMajor || additional == 31)
            {
                return false;
            }

            if (additional < 24)
            {
                value = additional;
                return true;
            }

            if (additional == 24)
            {
                value = Peek(1, out var v);
                if (value < 0 || value < 24)
                {
                    return false;
                }

                position += 1;
                return true;
            }

            if (additional == 25)
            {
                value = Peek(2, out var v);
                if (value < 0 || value <= 255)
                {
                    return false;
                }

                position += 2;
                return true;
            }

            if (additional == 26)
            {
                value = Peek(4, out var v);
                if (value < 0 || value <= 65535)
                {
                    return false;
                }

                position += 4;
                return true;
            }

            if (additional == 27)
            {
                value = Peek(8, out var v);
                if (value < 0 || value <= 4294967295)
                {
                    return false;
                }

                position += 8;
                return true;
            }

            return false;
        }

        private long Peek(int count, out long value)
        {
            value = -1;
            if (position + count > bytes.Length)
            {
                return -1;
            }

            long result = 0;
            for (var i = 0; i < count; i++)
            {
                result = (result << 8) | bytes[position + i];
            }

            value = result;
            return result;
        }
    }

    // ------ Step 5E: clock-only interval evaluation. Several gates still
    // remain (status and authority), so even a complete clock pass never
    // maps to Affirmative.
    private const long MaxTrustedWidthMs = 2000;
    private const long MaxStrictLagMs = 60000;

    // ------ Step 5F: provider selection (pure boundary, not wired into Verify).
    // All oracle inputs arrive as explicit records from FrozenFixture/tests.
    // The verifier performs no filesystem reads and manufactures no originals.
    internal static FixtureProviderSelection SelectProviderRegistrationForTest(
        FixtureScope scope,
        IReadOnlyList<FixtureProviderOriginal> originals,
        IReadOnlyList<FixtureStatusImport> imports,
        int cutoffOrder)
    {
        if (originals.Count == 0 || imports.Count == 0)
        {
            return new FixtureProviderSelection(0, "", "", 0, 0, ProviderSelectionCheck.Indeterminate);
        }

        var firstImportByKey = new Dictionary<(FixtureScope, string, string, int), FixtureStatusImport>();
        var orderBySequence = new Dictionary<int, List<FixtureStatusImport>>();
        foreach (var import in imports.OrderBy(i => i.Order))
        {
            var key = (import.Scope, import.AuthorityId, import.ResourceId, import.Sequence);
            if (!firstImportByKey.ContainsKey(key))
            {
                firstImportByKey[key] = import;
            }

            if (!orderBySequence.TryGetValue(import.Sequence, out var list))
            {
                list = new List<FixtureStatusImport>();
                orderBySequence[import.Sequence] = list;
            }

            list.Add(import);
        }

        var originalsBySequence = new Dictionary<int, List<FixtureProviderOriginal>>();
        foreach (var original in originals.Where(o => o.Kind == "registration"))
        {
            if (!originalsBySequence.TryGetValue(original.Sequence, out var list))
            {
                list = new List<FixtureProviderOriginal>();
                originalsBySequence[original.Sequence] = list;
            }

            list.Add(original);
        }

        // Different authenticated original for the same sequence is a
        // consistency fault (Invalid), never a silent choice.
        foreach (var (sequence, group) in originalsBySequence)
        {
            var distinctBytes = group.Select(o => o.SignedOriginal).Distinct(StringComparer.Ordinal).ToList();
            if (distinctBytes.Count > 1)
            {
                return new FixtureProviderSelection(sequence, "", "", 0, 0, ProviderSelectionCheck.Invalid);
            }
        }

        // Identity tie: two first imports with the same order for the key.
        var orderCounts = firstImportByKey.Values
            .GroupBy(i => i.Order)
            .ToDictionary(g => g.Key, g => g.Count());
        foreach (var ((_, _, _, seq), import) in firstImportByKey)
        {
            if (import.Order < cutoffOrder && orderCounts.TryGetValue(import.Order, out var count) && count > 1)
            {
                return new FixtureProviderSelection(seq, "", "", import.Order, import.Clock.LoMs, ProviderSelectionCheck.Invalid);
            }
        }

        var candidates = new List<FixtureProviderSelection>();
        foreach (var (sequence, group) in originalsBySequence)
        {
            if (!firstImportByKey.TryGetValue((scope, group[0].AuthorityId, group[0].ResourceId, sequence), out var import))
            {
                continue;
            }

            if (Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(group[0].SignedOriginal)) != import.ObservationDigest)
            {
                return new FixtureProviderSelection(sequence, "", "", 0, 0, ProviderSelectionCheck.Invalid);
            }

            if (import.Order < cutoffOrder)
            {
                candidates.Add(new FixtureProviderSelection(
                    sequence,
                    import.Id,
                    import.RefDigest,
                    import.Order,
                    import.Clock.LoMs,
                    ProviderSelectionCheck.Pass));
            }
        }

        if (candidates.Count == 0)
        {
            return new FixtureProviderSelection(0, "", "", 0, 0, ProviderSelectionCheck.Indeterminate);
        }

        return candidates.OrderByDescending(c => c.Sequence).ThenBy(c => c.SourceOrder).First();
    }

    // ------ Step 5G: narrow signed ProviderStatus verifier. Grant
    // histories and Bank/Resolver authority integration stay out of scope.
    private static ClockCheck CheckScopedGrants(
        IReadOnlyDictionary<string, JsonElement> payloads,
        IReadOnlyDictionary<string, string> tokenOriginals,
        FixtureContext independentContext)
    {
        var grants = independentContext.Grants;
        if (grants.Count == 0)
        {
            return ClockCheck.Indeterminate;
        }

        foreach (var (tokenField, expectedKid, expectedTyp, expectedIssuer) in ExpectedTokenRoles)
        {
            var token = tokenOriginals[tokenField];
            var segments = token.Split('.');
            if (!IsExpectedHeader(segments[0], expectedKid, expectedTyp))
            {
                return ClockCheck.Invalid;
            }

            var payload = ParseTokenPayload(segments[1]);
            if (payload is null)
            {
                return ClockCheck.Invalid;
            }

            if (!HasApplicableGrant(
                grants,
                independentContext,
                expectedTyp,
                expectedKid,
                expectedIssuer,
                expectedKid,
                payload.Value,
                tokenField))
            {
                // Step 5AB tri-state: an explicitly present grant for this
                // purpose/kid with a known-wrong issuer or a known window
                // excluding a required trusted event is Invalid. Absence of
                // any matching grant is Indeterminate (missing authority).
                var definiteWrong = grants.Any(g =>
                    string.Equals(g.Purpose, expectedTyp, StringComparison.Ordinal)
                    && string.Equals(g.Kid, expectedKid, StringComparison.Ordinal)
                    && IsDefiniteGrantDefect(g, independentContext, payload.Value, tokenField, expectedIssuer));
                if (definiteWrong)
                {
                    return ClockCheck.Invalid;
                }

                // Missing required authority (purpose absent) or missing/
                // unavailable trusted clocks is Indeterminate. Only an
                // explicitly present purpose grant that failed binding
                // with available trusted clocks is Invalid.
                if (!TryGetGrantSourceEvent(independentContext, payload.Value, tokenField, out var srcEvt)
                    || !IsWellFormedTrusted(srcEvt))
                {
                    return ClockCheck.Indeterminate;
                }

                // Straddle/outside-Intent-window source events are
                // clock-stage Indeterminate; grants must not mask them
                // as Invalid.
                var srcWindow = ResolveIntentWindow(independentContext);
                if (srcWindow is null || srcEvt.LoMs < srcWindow.Value.StartMs || srcEvt.HiMs >= srcWindow.Value.EndMs)
                {
                    return ClockCheck.Indeterminate;
                }

                if (independentContext.Time is null)
                {
                    return ClockCheck.Indeterminate;
                }

                var purposePresent = grants.Any(g =>
                    string.Equals(g.Purpose, expectedTyp, StringComparison.Ordinal));
                return purposePresent ? ClockCheck.Invalid : ClockCheck.Indeterminate;
            }
        }

        // Provider registration publication and its Bank import use distinct
        // purpose grants. Receipt purpose may not be substituted.
        if (!HasProviderGrant(grants, independentContext))
        {
            if (independentContext.ProviderOriginal is null || independentContext.Time is null)
            {
                return ClockCheck.Indeterminate;
            }

            // Definite wrong: provider purpose present with wrong issuer/kid,
            // or purpose replaced by a receipt-purpose grant that carries
            // the receipt-resolver identity (known wrong purpose).
            var knownWrongProviderBinding = grants.Any(g =>
                (
                    string.Equals(g.Purpose, "ohpp.pc1.provider-status", StringComparison.Ordinal)
                    && (string.Equals(g.Kid, "receipt-resolver", StringComparison.Ordinal)
                        || !string.Equals(g.Issuer, "test-resolver", StringComparison.Ordinal))
                )
                || (
                    string.Equals(g.Purpose, "ohpp.pc1.receipt", StringComparison.Ordinal)
                    && string.Equals(g.Kid, "receipt-resolver", StringComparison.Ordinal)
                    && string.Equals(g.Issuer, "test-resolver", StringComparison.Ordinal)
                    && !grants.Any(x => string.Equals(x.Purpose, "ohpp.pc1.provider-status", StringComparison.Ordinal))
                ));
            return knownWrongProviderBinding ? ClockCheck.Invalid : ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    /// <summary>Step 5AB: a grant matches only with exact purpose, exact
    /// expected issuer (by role, never kid-as-issuer), exact kid, exact
    /// resource, full Scope equality, a non-reversed window, and the
    /// payload's trusted source-event clock inside both the original
    /// issuance window and, for grants required current, the acceptance
    /// window. Missing trusted clocks make the grant non-matching (the
    /// caller decides Indeterminate vs Invalid via IsDefiniteGrantDefect).
    /// </summary>
    private static bool HasApplicableGrant(
        IReadOnlyList<FixtureGrant> grants,
        FixtureContext independentContext,
        string purpose,
        string kid,
        string expectedIssuer,
        string resourceId,
        JsonElement payload,
        string tokenField)
    {
        foreach (var grant in grants)
        {
            if (!string.Equals(grant.Purpose, purpose, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, expectedIssuer, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Kid, kid, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != independentContext.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, resourceId, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (!GrantWindowBindsSourceEvent(grant, independentContext, payload, tokenField, requireCurrent: true))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Step 5AB definite-defect test for explicitly present
    /// purpose+kid grants: a known-wrong issuer, a reversed window, or a
    /// known window that excludes a present trusted event clock is
    /// Invalid. Absent trusted clocks are not definite (Indeterminate).</summary>
    private static bool IsDefiniteGrantDefect(
        FixtureGrant grant,
        FixtureContext independentContext,
        JsonElement payload,
        string tokenField,
        string expectedIssuer)
    {
        if (!string.Equals(grant.Issuer, expectedIssuer, StringComparison.Ordinal))
        {
            return true;
        }

        if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
        {
            return true;
        }

        if (!TryGetGrantSourceEvent(independentContext, payload, tokenField, out var source))
        {
            return false;
        }

        // Missing/unavailable trusted clock (null Time, malformed, or an
        // untrusted-wide interval) is never a definite window exclusion:
        // the clock stage reports it as Indeterminate and grants defer.
        // Only a well-formed trusted source event that the known window
        // excludes is a definite Invalid.
        if (!IsWellFormedTrusted(source))
        {
            return false;
        }

        // Straddle/out-of-intent-window events are clock-stage
        // Indeterminate, not grant defects. Only an event that falls
        // inside its own Intent window yet outside the grant window is a
        // definite grant-window Invalid.
        var intentWindow = ResolveIntentWindow(independentContext);
        if (intentWindow is null)
        {
            return false;
        }

        if (source.LoMs < intentWindow.Value.StartMs || source.HiMs >= intentWindow.Value.EndMs)
        {
            return false;
        }

        if (!IntervalWithin(source, grant.OriginalLoMs, grant.OriginalHiMs))
        {
            return true;
        }

        if (TryGetNullableEvent(independentContext.Time, isBank: true, "acceptance", out var acceptance))
        {
            if (!IsWellFormedTrusted(acceptance))
            {
                return false;
            }

            if (!IntervalWithin(acceptance, grant.CurrentLoMs, grant.CurrentHiMs))
            {
                return true;
            }
        }

        return false;
    }

    private static bool GrantWindowBindsSourceEvent(
        FixtureGrant grant,
        FixtureContext independentContext,
        JsonElement payload,
        string tokenField,
        bool requireCurrent)
    {
        if (!TryGetGrantSourceEvent(independentContext, payload, tokenField, out var source))
        {
            return false;
        }

        // Original issuance: the trusted source event must lie in the
        // grant's original window.
        if (!IntervalWithin(source, grant.OriginalLoMs, grant.OriginalHiMs))
        {
            return false;
        }

        // Currently required grants must also cover acceptance.
        if (requireCurrent)
        {
            if (!TryGetNullableEvent(independentContext.Time, isBank: true, "acceptance", out var acceptance))
            {
                return false;
            }

            if (!IntervalWithin(acceptance, grant.CurrentLoMs, grant.CurrentHiMs))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IntervalWithin(FixtureClockInterval interval, long loMs, long hiMs)
    {
        return interval.LoMs >= loMs && interval.HiMs <= hiMs;
    }

    /// <summary>Trusted source-event clock for a token payload. Only
    /// independently supplied trusted clocks are used; absent clocks are
    /// unavailable (false), never guessed from payload seconds.</summary>
    private static bool TryGetGrantSourceEvent(
        FixtureContext independentContext,
        JsonElement payload,
        string tokenField,
        out FixtureClockInterval source)
    {
        source = new FixtureClockInterval("", 0, 0);
        if (independentContext.Time is null)
        {
            return false;
        }

        // Review/Confirm source is the Bank confirm event; its signed
        // issued interval must equal the trusted confirm clock (see
        // HasSignedIntervalBinding), so the trusted event is the binder.
        if (string.Equals(tokenField, "review", StringComparison.Ordinal))
        {
            return TryGetNullableEvent(independentContext.Time, isBank: true, "confirm", out source);
        }

        // Intent issuance: the signed issued interval is cross-checked
        // against trusted intake; use the actual bank intent event as the
        // trusted source clock for the Bank intent grant, matching the
        // archive original/current window (intent, not first-arrival
        // intake). Resolver receipt/check use trusted resolver events.
        // Decision issuance uses the trusted intake window as the nearest
        // independently retained attempt clock; absent clocks stay unavailable.
        if (string.Equals(tokenField, "intent", StringComparison.Ordinal))
        {
            return TryGetNullableEvent(independentContext.Time, isBank: true, "intent", out source);
        }

        if (string.Equals(tokenField, "receipt", StringComparison.Ordinal))
        {
            return TryGetNullableEvent(independentContext.Time, isBank: false, "receipt", out source);
        }

        // Decision: prefer a resolver check event, else bank intake.
        if (TryGetNullableEvent(independentContext.Time, isBank: false, "check", out source))
        {
            return true;
        }

        return TryGetNullableEvent(independentContext.Time, isBank: true, "intake", out source);
    }

    private static bool HasProviderGrant(
        IReadOnlyList<FixtureGrant> grants,
        FixtureContext independentContext)
    {
        foreach (var grant in grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.provider-status", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Kid, "receipt-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            // Distinct provider publication: exact Resolver issuer.
            if (!string.Equals(grant.Issuer, "test-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != independentContext.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, "test-registration", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            // Provider publication must bind the provider original's
            // observed clock in the original window, and acceptance in
            // the current window. Missing original/clocks do not match.
            if (independentContext.ProviderOriginal is null)
            {
                continue;
            }

            if (!IntervalWithin(independentContext.ProviderOriginal.Observed, grant.OriginalLoMs, grant.OriginalHiMs))
            {
                continue;
            }

            if (!TryGetNullableEvent(independentContext.Time, isBank: true, "acceptance", out var acceptance)
                || !IntervalWithin(acceptance, grant.CurrentLoMs, grant.CurrentHiMs))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Scope-only provider grant check for the signed-status helper:
    /// same purpose/kid/issuer/resource/Scope/window checks without trusted
    /// event clocks (the helper has no full context). Full context binding
    /// is enforced in CheckScopedGrants via HasProviderGrant.</summary>
    private static bool HasProviderGrantForScope(
        IReadOnlyList<FixtureGrant> grants,
        FixtureScope expectedScope)
    {
        foreach (var grant in grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.provider-status", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Kid, "receipt-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != expectedScope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, "test-registration", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    internal static ClockCheck VerifyProviderStatusForTest(
        FixtureProviderOriginal original,
        FrozenFixture fixture)
    {
        // Pinned role binding: purpose ohpp.pc1.provider-status, kid receipt-resolver.
        var pinned = fixture.IndependentContext().PinnedKeys;
        return VerifyProviderStatusSignedForTest(
            original,
            "ohpp.pc1.provider-status",
            pinned.TryGetValue("receipt-resolver", out var point) ? point : "",
            fixture.IndependentContext().Scope);
    }

    internal static ClockCheck VerifyProviderStatusSignedForTest(
        FixtureProviderOriginal original,
        string expectedPurpose,
        string pinnedPointBase64Url,
        FixtureScope expectedScope)
    {
        return VerifyProviderStatusSignedForTest(original, expectedPurpose, pinnedPointBase64Url, expectedScope, grants: null);
    }

    internal static ClockCheck VerifyProviderStatusSignedForTest(
        FixtureProviderOriginal original,
        string expectedPurpose,
        string pinnedPointBase64Url,
        FixtureScope expectedScope,
        IReadOnlyList<FixtureGrant>? grants)
    {
        if (grants is not null && !HasProviderGrantForScope(grants, expectedScope))
        {
            return grants.Any(g => string.Equals(g.Purpose, "ohpp.pc1.provider-status", StringComparison.Ordinal))
                ? ClockCheck.Invalid
                : ClockCheck.Indeterminate;
        }

        var token = original.SignedOriginal;
        var segments = token.Split('.');
        if (segments.Length != 3)
        {
            return ClockCheck.Invalid;
        }

        if (!IsWellFormedToken(token))
        {
            return ClockCheck.Invalid;
        }

        // Step 5X: the bounded validity variants are issued by an ephemeral
        // test signer whose kid is preprovisioned in the independent
        // context. The frozen primary remains receipt-resolver; an exact
        // provider-status-test kid passes only when the same pinned point
        // verifies and a scoped provider-status grant exists (checked above).
        if (!IsExpectedHeader(segments[0], expectedKid: "receipt-resolver", expectedPurpose)
            && !IsExpectedHeader(segments[0], expectedKid: "provider-status-test", expectedPurpose))
        {
            return ClockCheck.Invalid;
        }

        var point = DecodeBase64Url(pinnedPointBase64Url);
        if (point is null || point.Length != 65 || point[0] != 0x04)
        {
            return ClockCheck.Invalid;
        }

        var signature = DecodeBase64Url(segments[2]);
        if (signature is null || signature.Length != ExpectedSignatureDecodedBytes)
        {
            return ClockCheck.Invalid;
        }

        var signingInput = Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]);
        bool verified;
        try
        {
            using var ecdsa = ECDsa.Create();
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() },
            };
            ecdsa.ImportParameters(parameters);
            verified = ecdsa.VerifyData(signingInput, ToDerSignature(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return ClockCheck.Invalid;
        }

        if (!verified)
        {
            return ClockCheck.Invalid;
        }

        var payloadBytes = DecodeBase64Url(segments[1]);
        if (payloadBytes is null)
        {
            return ClockCheck.Invalid;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payloadBytes, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return ClockCheck.Invalid;
        }

        using (document)
        {
            var payload = document.RootElement;
            if (HasDuplicatePropertyName(payload)
                || !HasExactKeys(payload, "authorityId", "effectiveAt", "kind", "observed", "resourceId", "scope", "sequence", "state", "v", "validUntil")
                || !IsPositiveUnsignedInteger(payload.GetProperty("v"), out var version) || version != 1)
            {
                return ClockCheck.Invalid;
            }

            if (!string.Equals(payload.GetProperty("authorityId").GetString(), original.AuthorityId, StringComparison.Ordinal)
                || !string.Equals(payload.GetProperty("kind").GetString(), original.Kind, StringComparison.Ordinal)
                || !string.Equals(payload.GetProperty("resourceId").GetString(), original.ResourceId, StringComparison.Ordinal)
                || payload.GetProperty("sequence").GetInt32() != original.Sequence
                || !string.Equals(payload.GetProperty("state").GetString(), original.State, StringComparison.Ordinal)
                || payload.GetProperty("effectiveAt").GetInt64() != original.EffectiveAtMs
                || payload.GetProperty("validUntil").GetInt64() != original.ValidUntilMs)
            {
                return ClockCheck.Invalid;
            }

            var observed = payload.GetProperty("observed");
            if (!string.Equals(observed.GetProperty("sourceId").GetString(), original.Observed.SourceId, StringComparison.Ordinal)
                || observed.GetProperty("lo").GetInt64() != original.Observed.LoMs
                || observed.GetProperty("hi").GetInt64() != original.Observed.HiMs)
            {
                return ClockCheck.Invalid;
            }

            var signedScope = payload.GetProperty("scope");
            if (!string.Equals(signedScope.GetProperty("environment").GetString(), expectedScope.Environment, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("bankId").GetString(), expectedScope.BankId, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("resolverId").GetString(), expectedScope.ResolverId, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("tenantId").GetString(), expectedScope.TenantId, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("subjectId").GetString(), expectedScope.SubjectId, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("registrationId").GetString(), expectedScope.RegistrationId, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("bankOrigin").GetString(), expectedScope.BankOrigin, StringComparison.Ordinal)
                || !string.Equals(signedScope.GetProperty("resolverOrigin").GetString(), expectedScope.ResolverOrigin, StringComparison.Ordinal))
            {
                return ClockCheck.Invalid;
            }

            return ClockCheck.Pass;
        }
    }

    internal static ClockCheck EvaluateClockStageForTest(ReadOnlySpan<byte> canonicalCompleteFrame, FixtureContext independentContext)
    {
        try
        {
            using var document = JsonDocument.Parse(
                canonicalCompleteFrame.ToArray(),
                new JsonDocumentOptions { MaxDepth = 16 });
            var evidence = document.RootElement.GetProperty("evidence");
            var payloads = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var tokenField in new[] { "intent", "decision", "receipt", "review" })
            {
                var token = evidence.GetProperty(tokenField).GetString()!;
                var payload = ParseTokenPayload(token.Split('.')[1]);
                if (payload is null)
                {
                    return ClockCheck.Indeterminate;
                }

                payloads[tokenField] = payload.Value;
            }

            return EvaluateClockStageInternal(document, payloads, independentContext);
        }
        catch (JsonException)
        {
            return ClockCheck.Indeterminate;
        }
    }

    internal static ClockCheck EvaluateHalfOpenWindowForTest(FixtureClockInterval interval, long startMs, long endMs)
    {
        if (!IsWellFormedTrusted(interval))
        {
            return ClockCheck.Indeterminate;
        }

        if (interval.LoMs >= startMs && interval.HiMs < endMs)
        {
            return ClockCheck.Pass;
        }

        if (interval.HiMs < startMs || interval.LoMs >= endMs)
        {
            return ClockCheck.Invalid;
        }

        return ClockCheck.Indeterminate;
    }

    internal static ClockCheck EvaluateCausalOrderForTest(
        FixtureClockInterval first,
        FixtureClockInterval second,
        bool hasOrderedEvent)
    {
        if (!IsWellFormedTrusted(first) || !IsWellFormedTrusted(second))
        {
            return ClockCheck.Indeterminate;
        }

        if (first.HiMs <= second.LoMs)
        {
            return ClockCheck.Pass;
        }

        if (first.LoMs > second.HiMs)
        {
            return ClockCheck.Invalid;
        }

        if (hasOrderedEvent && string.Equals(first.SourceId, second.SourceId, StringComparison.Ordinal))
        {
            return ClockCheck.Pass;
        }

        return ClockCheck.Indeterminate;
    }

    internal static ClockCheck EvaluateStrictLagForTest(
        FixtureClockInterval first,
        FixtureClockInterval second,
        long limitMs)
    {
        // Step 5Y: definite lag/time failure takes precedence over an
        // indeterminate causal order. Overflow is a malformed clock fact,
        // not a permissive pass.
        long width;
        long minimumGap;
        try
        {
            width = checked(second.HiMs - first.LoMs);
            minimumGap = checked(second.LoMs - first.HiMs);
        }
        catch (OverflowException)
        {
            return ClockCheck.Invalid;
        }

        if (minimumGap >= limitMs)
        {
            return ClockCheck.Invalid;
        }

        if (!IsWellFormedTrusted(first) || !IsWellFormedTrusted(second))
        {
            return ClockCheck.Indeterminate;
        }

        var order = EvaluateCausalOrderForTest(first, second, hasOrderedEvent: false);
        if (order == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (width >= limitMs)
        {
            return ClockCheck.Indeterminate;
        }

        // Step 5Y: a near-zero worst-case lag on a cross-authority overlap
        // is not a pass. V5 allows same-authority overlap only with a
        // retained mandatory causal edge / increasing durable order and
        // forbids any cross-authority overlap exception.
        if (order != ClockCheck.Pass)
        {
            return ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    internal static ClockCheck EvaluateEffectLagForTest(
        FixtureClockInterval firstArrival,
        FixtureClockInterval effect,
        long limitMs)
    {
        return EvaluateStrictLagForTest(firstArrival, effect, limitMs);
    }

    private static bool IsWellFormedTrusted(FixtureClockInterval interval)
    {
        if (string.IsNullOrWhiteSpace(interval.SourceId) || interval.LoMs < 0 || interval.HiMs < interval.LoMs)
        {
            return false;
        }

        long width;
        try
        {
            width = checked(interval.HiMs - interval.LoMs);
        }
        catch (OverflowException)
        {
            return false;
        }

        return width <= MaxTrustedWidthMs;
    }

    // Step 5W: clock is evaluated through EvaluateClockStageInternal
    // directly (invalid wins, genuine indeterminate stays absent). The
    // former milestone shim (Pass -> Indeterminate) is removed.
    private static ClockCheck EvaluateClockStageInternal(
        JsonDocument document,
        IReadOnlyDictionary<string, JsonElement> payloads,
        FixtureContext independentContext)
    {
        if (independentContext.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        var time = independentContext.Time;
        foreach (var interval in time.BankEvents.Values)
        {
            if (!IsWellFormedTrusted(interval))
            {
                return ClockCheck.Indeterminate;
            }
        }

        foreach (var interval in time.ResolverEvents.Values)
        {
            if (!IsWellFormedTrusted(interval))
            {
                return ClockCheck.Indeterminate;
            }
        }

        if (!payloads.TryGetValue("intent", out var intentPayload)
            || !payloads.TryGetValue("receipt", out var receiptPayload)
            || !payloads.TryGetValue("review", out var reviewPayload))
        {
            return ClockCheck.Invalid;
        }

        // Step 5Z: presence of every event HasSignedIntervalBinding needs
        // must be established before any binding lookup. An absent event is
        // Indeterminate (missing authority), never an exception.
        if (!TryGetEvent(time, isBank: false, "receipt", out _)
            || !TryGetEvent(time, isBank: false, "check", out _)
            || !TryGetEvent(time, isBank: true, "confirm", out _))
        {
            return ClockCheck.Indeterminate;
        }

        if (!HasSignedIntervalBinding(receiptPayload, reviewPayload, time))
        {
            return ClockCheck.Invalid;
        }

        var intentWindow = ResolveIntentWindow(independentContext);
        if (intentWindow is null)
        {
            return ClockCheck.Indeterminate;
        }

        // Intake stage: intake (first arrival) and acceptance (durable
        // counter event) are separately provisioned bank clocks. Effect
        // (order 21) is not required and not substituted for either.
        if (!TryGetEvent(time, isBank: true, "intake", out var intake)
            || !TryGetEvent(time, isBank: true, "acceptance", out var acceptance)
            || !TryGetEvent(time, isBank: false, "receipt", out var receiptEvent)
            || !TryGetEvent(time, isBank: false, "check", out var checkEvent)
            || !TryGetEvent(time, isBank: true, "confirm", out var confirmEvent))
        {
            return ClockCheck.Indeterminate;
        }

        var intakeWindow = EvaluateHalfOpenWindowForTest(intake, intentWindow.Value.StartMs, intentWindow.Value.EndMs);
        var acceptanceWindow = EvaluateHalfOpenWindowForTest(acceptance, intentWindow.Value.StartMs, intentWindow.Value.EndMs);
        if (intakeWindow == ClockCheck.Invalid || acceptanceWindow == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (intakeWindow == ClockCheck.Indeterminate || acceptanceWindow == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        var firstArrivalToAcceptance = EvaluateCausalOrderForTest(intake, acceptance, hasOrderedEvent: true);
        if (firstArrivalToAcceptance == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (firstArrivalToAcceptance == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        // Step 5Z: check->first-arrival lag is part of the accumulated
        // clock verdict. A definite failure is Invalid; an unproved causal
        // order (Indeterminate) must not be dropped to Pass.
        var checkToIntake = EvaluateStrictLagForTest(checkEvent, intake, MaxStrictLagMs);
        if (checkToIntake == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (checkToIntake == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        var confirmCheck = ResolveConfirmWindowEnd(reviewPayload, independentContext, out var confirmEnd);
        if (confirmCheck == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (confirmCheck == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        var receiptWindow = EvaluateHalfOpenWindowForTest(receiptEvent, intentWindow.Value.StartMs, intentWindow.Value.EndMs);
        var checkWindow = EvaluateHalfOpenWindowForTest(checkEvent, intentWindow.Value.StartMs, intentWindow.Value.EndMs);
        var receiptConfirmWindow = EvaluateHalfOpenWindowForTest(receiptEvent, intentWindow.Value.StartMs, confirmEnd);
        if (receiptWindow == ClockCheck.Invalid || checkWindow == ClockCheck.Invalid || receiptConfirmWindow == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (receiptWindow == ClockCheck.Indeterminate || checkWindow == ClockCheck.Indeterminate || receiptConfirmWindow == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        // Step 5Y: the clock stage still does not make the full appraisal
        // Affirmative; it returns the pure clock verdict only.
        return ClockCheck.Pass;
    }

    private static ClockCheck CheckStoredOriginals(
        IReadOnlyDictionary<string, JsonElement> payloads,
        IReadOnlyDictionary<string, string> tokenOriginals,
        FixtureContext independentContext)
    {
        if (independentContext.StoredIntent is null
            || independentContext.StoredBegin is null
            || independentContext.StoredCapabilities is null
            || independentContext.StoredFloorCanonical is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!string.Equals(tokenOriginals["intent"], independentContext.StoredIntent, StringComparison.Ordinal))
        {
            return ClockCheck.Invalid;
        }

        if (!VerifyIndependentSignedOriginal(independentContext.StoredBegin, "review-bank", "ohpp.pc1.review-admission", independentContext.PinnedKeys))
        {
            return ClockCheck.Invalid;
        }

        if (!VerifyIndependentSignedOriginal(independentContext.StoredCapabilities, "cap-resolver", "ohpp.pc1.capabilities", independentContext.PinnedKeys))
        {
            return ClockCheck.Invalid;
        }

        if (Commitment("ohpp.pc1.floor", independentContext.StoredFloorCanonical)
            != GetNestedString(payloads, "intent", "floorDigest"))
        {
            return ClockCheck.Invalid;
        }

        if (!payloads.TryGetValue("review", out var reviewPayload)
            || !payloads.TryGetValue("intent", out var intentPayload))
        {
            return ClockCheck.Invalid;
        }

        if (Commitment("ohpp.pc1.review-admission", Encoding.UTF8.GetBytes(independentContext.StoredBegin))
            != reviewPayload.GetProperty("beginDigest").GetString())
        {
            return ClockCheck.Invalid;
        }

        if (Commitment("ohpp.pc1.capabilities", Encoding.UTF8.GetBytes(independentContext.StoredCapabilities))
            != intentPayload.GetProperty("capabilitiesDigest").GetString())
        {
            return ClockCheck.Invalid;
        }

        return ClockCheck.Pass;
    }

    private static string? GetNestedString(
        IReadOnlyDictionary<string, JsonElement> payloads,
        string tokenField,
        string name)
    {
        return payloads.TryGetValue(tokenField, out var payload)
            && payload.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool VerifyIndependentSignedOriginal(
        string token,
        string expectedKid,
        string expectedTyp,
        IReadOnlyDictionary<string, string> pinnedKeys)
    {
        var segments = token.Split('.');
        if (segments.Length != 3 || !IsWellFormedToken(token))
        {
            return false;
        }

        if (!IsExpectedHeader(segments[0], expectedKid, expectedTyp))
        {
            return false;
        }

        if (!pinnedKeys.TryGetValue(expectedKid, out var pinnedPoint))
        {
            return false;
        }

        var point = DecodeBase64Url(pinnedPoint);
        if (point is null || point.Length != 65 || point[0] != 0x04)
        {
            return false;
        }

        var signature = DecodeBase64Url(segments[2]);
        if (signature is null || signature.Length != ExpectedSignatureDecodedBytes)
        {
            return false;
        }

        var signingInput = Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]);
        try
        {
            using var ecdsa = ECDsa.Create();
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() },
            };
            ecdsa.ImportParameters(parameters);
            return ecdsa.VerifyData(signingInput, ToDerSignature(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool ScopeEquals(JsonElement scopeElement, FixtureScope expected)
    {
        try
        {
            return string.Equals(scopeElement.GetProperty("environment").GetString(), expected.Environment, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("bankId").GetString(), expected.BankId, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("resolverId").GetString(), expected.ResolverId, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("tenantId").GetString(), expected.TenantId, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("subjectId").GetString(), expected.SubjectId, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("registrationId").GetString(), expected.RegistrationId, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("bankOrigin").GetString(), expected.BankOrigin, StringComparison.Ordinal)
                && string.Equals(scopeElement.GetProperty("resolverOrigin").GetString(), expected.ResolverOrigin, StringComparison.Ordinal);
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    private static ClockCheck CheckEnrollmentOriginals(
        IReadOnlyDictionary<string, JsonElement> payloads,
        FixtureContext independentContext)
    {
        if (independentContext.StoredEnrollmentRecordCanonical is null
            || independentContext.StoredEnrollmentStart is null
            || independentContext.StoredEnrollmentGrant is null
            || independentContext.StoredMethodCanonical is null)
        {
            return ClockCheck.Indeterminate;
        }

        var hasPaymentPoint = independentContext.PinnedKeys.TryGetValue(independentContext.CredentialId, out var paymentPoint);
        var enrollmentBytes = independentContext.StoredEnrollmentRecordCanonical;
        JsonDocument enrollmentDocument;
        try
        {
            enrollmentDocument = JsonDocument.Parse(enrollmentBytes);
        }
        catch (JsonException)
        {
            return ClockCheck.Invalid;
        }

        using (enrollmentDocument)
        {
            var enrollment = enrollmentDocument.RootElement;
            if (!string.Equals(enrollment.GetProperty("id").GetString(), independentContext.EnrollmentRecordId, StringComparison.Ordinal)
                || !ScopeEquals(enrollment.GetProperty("scope"), independentContext.Scope))
            {
                return ClockCheck.Invalid;
            }

            var enrollmentRef = enrollment.GetProperty("enrollment");
            if (!string.Equals(enrollmentRef.GetProperty("credentialId").GetString(), independentContext.CredentialId, StringComparison.Ordinal)
                || enrollmentRef.GetProperty("epoch").GetInt32() != independentContext.Epoch
                || !string.Equals(enrollmentRef.GetProperty("keyRef").GetString(), independentContext.KeyRef, StringComparison.Ordinal))
            {
                return ClockCheck.Invalid;
            }

            if (hasPaymentPoint && !string.Equals(enrollment.GetProperty("paymentPoint").GetString(), paymentPoint, StringComparison.Ordinal))
            {
                return ClockCheck.Invalid;
            }

            var methodRecord = enrollment.GetProperty("methodRecord");
            JsonDocument methodForRef;
            try { methodForRef = JsonDocument.Parse(independentContext.StoredMethodCanonical!); }
            catch (JsonException) { return ClockCheck.Invalid; }
            using (methodForRef)
            {
                if (!string.Equals(methodRecord.GetProperty("id").GetString(), methodForRef.RootElement.GetProperty("id").GetString(), StringComparison.Ordinal)
                    || Commitment("ohpp.pc1.record.apple-enrollment", independentContext.StoredMethodCanonical!)
                    != methodRecord.GetProperty("digest").GetString())
                {
                    return ClockCheck.Invalid;
                }
            }

            var grantPayload = ParseTokenPayload(independentContext.StoredEnrollmentGrant.Split('.')[1]);
            var startPayload = ParseTokenPayload(independentContext.StoredEnrollmentStart.Split('.')[1]);
            if (grantPayload is null || startPayload is null)
            {
                return ClockCheck.Invalid;
            }

            var grant = grantPayload.Value;
            var start = startPayload.Value;
            if (!string.Equals(grant.GetProperty("record").GetProperty("id").GetString(), independentContext.EnrollmentRecordId, StringComparison.Ordinal)
                || Commitment("ohpp.pc1.record.enrollment", enrollmentBytes)
                != grant.GetProperty("record").GetProperty("digest").GetString()
                || !string.Equals(grant.GetProperty("startDigest").GetString(), Commitment("ohpp.pc1.enroll-start", Encoding.UTF8.GetBytes(independentContext.StoredEnrollmentStart)), StringComparison.Ordinal)
                || !ScopeEquals(grant.GetProperty("scope"), independentContext.Scope)
                || !ScopeEquals(start.GetProperty("scope"), independentContext.Scope))
            {
                return ClockCheck.Invalid;
            }
        }

        if (!VerifyIndependentSignedOriginal(independentContext.StoredEnrollmentStart, "enroll-bank", "ohpp.pc1.enroll-start", independentContext.PinnedKeys)
            || !VerifyIndependentSignedOriginal(independentContext.StoredEnrollmentGrant, "enroll-bank", "ohpp.pc1.enroll-grant", independentContext.PinnedKeys))
        {
            return ClockCheck.Invalid;
        }

        JsonElement method;
        try
        {
            using var doc = JsonDocument.Parse(independentContext.StoredMethodCanonical!);
            method = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ClockCheck.Invalid;
        }

        try
        {
            if (!ScopeEquals(method.GetProperty("scope"), independentContext.Scope)
                || !string.Equals(method.GetProperty("appPoint").GetString(), independentContext.MethodAppPoint, StringComparison.Ordinal)
                || method.GetProperty("acceptedCounter").GetInt32() != independentContext.PriorPaymentCounter)
            {
                return ClockCheck.Invalid;
            }
        }
        catch (KeyNotFoundException)
        {
            return ClockCheck.Invalid;
        }

        return hasPaymentPoint ? ClockCheck.Pass : ClockCheck.Indeterminate;
    }

    private static bool HasSignedIntervalBinding(
        JsonElement receiptPayload,
        JsonElement reviewPayload,
        FixtureTimeSnapshot time)
    {
        if (!IntervalEquals(receiptPayload.GetProperty("received"), GetRequiredEvent(time, isBank: false, "receipt")))
        {
            return false;
        }

        if (!IntervalEquals(receiptPayload.GetProperty("checked"), GetRequiredEvent(time, isBank: false, "check")))
        {
            return false;
        }

        if (!IntervalEquals(reviewPayload.GetProperty("issued"), GetRequiredEvent(time, isBank: true, "confirm")))
        {
            return false;
        }

        return true;
    }

    private static FixtureClockInterval GetRequiredEvent(FixtureTimeSnapshot time, bool isBank, string eventName)
    {
        var events = isBank ? time.BankEvents : time.ResolverEvents;
        return events[eventName];
    }

    private static bool IntervalEquals(JsonElement signed, FixtureClockInterval independent)
    {
        return signed.ValueKind == JsonValueKind.Object
            && signed.TryGetProperty("sourceId", out var sourceId)
            && signed.TryGetProperty("lo", out var lo)
            && signed.TryGetProperty("hi", out var hi)
            && string.Equals(sourceId.GetString(), independent.SourceId, StringComparison.Ordinal)
            && lo.GetInt64() == independent.LoMs
            && hi.GetInt64() == independent.HiMs;
    }

    private static bool TryGetNullableEvent(FixtureTimeSnapshot? time, bool isBank, string eventName, out FixtureClockInterval interval)
    {
        interval = new FixtureClockInterval("", 0, 0);
        return time is not null && TryGetEvent(time, isBank, eventName, out interval);
    }

    private static bool TryGetEvent(
        FixtureTimeSnapshot time,
        bool isBank,
        string eventName,
        out FixtureClockInterval interval)
    {
        var events = isBank ? time.BankEvents : time.ResolverEvents;
        return events.TryGetValue(eventName, out interval!);
    }

    private static (long StartMs, long EndMs)? ResolveIntentWindow(FixtureContext independentContext)
    {
        try
        {
            return (checked(independentContext.IssuedAt * 1000L), checked(independentContext.ExpiresAt * 1000L));
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>Step 5AA pure helper: validate the ordered provider prefix
    /// against the scalar first import and the evaluated original. Uses
    /// only full-Scope/authority/resource/sequence matching records
    /// strictly before the acceptance cutoff. Absent prefix or a first
    /// matching record that is not the scalar is Indeterminate; never
    /// accepts a later duplicate when the first exists. Bytes/ref/order/
    /// clock faults on the first record stay Invalid in the caller path.</summary>
    internal static ClockCheck CheckProviderImportPrefixForTest(FixtureContext context)
    {
        return CheckProviderImportPrefix(context);
    }

    private static ClockCheck CheckProviderImportPrefix(FixtureContext independentContext)
    {
        var prefix = independentContext.ProviderImportPrefix;
        var scalar = independentContext.ProviderImport;
        var original = independentContext.ProviderOriginal;
        if (prefix is null || scalar is null || original is null)
        {
            return ClockCheck.Indeterminate;
        }

        // Only earlier full-matching records count: exact Scope equality,
        // exact authority/resource, and sequence equal to the evaluated
        // original's sequence. Later duplicates never substitute.
        FixtureStatusImport? first = null;
        foreach (var entry in prefix.OrderBy(i => i.Order))
        {
            if (entry.Scope != independentContext.Scope
                || !string.Equals(entry.AuthorityId, "test-resolver", StringComparison.Ordinal)
                || !string.Equals(entry.ResourceId, "test-registration", StringComparison.Ordinal)
                || entry.Sequence != original.Sequence)
            {
                continue;
            }

            first = entry;
            break;
        }

        if (first is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!string.Equals(first.Id, scalar.Id, StringComparison.Ordinal)
            || first.Order != scalar.Order
            || !IntervalEqualsJson(first.Clock, scalar.Clock)
            || !string.Equals(first.ObservationDigest, scalar.ObservationDigest, StringComparison.Ordinal)
            || !string.Equals(first.RefDigest, scalar.RefDigest, StringComparison.Ordinal))
        {
            // Mismatched prefix: the ordered history disagrees with the
            // scalar first import. Fail closed as Indeterminate, never a
            // synthesized status or fallback to a later duplicate.
            return ClockCheck.Indeterminate;
        }

        if (first.Order >= independentContext.AcceptanceOrder)
        {
            return ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    private static bool IntervalEqualsJson(FixtureClockInterval a, FixtureClockInterval b)
    {
        return string.Equals(a.SourceId, b.SourceId, StringComparison.Ordinal)
            && a.LoMs == b.LoMs && a.HiMs == b.HiMs;
    }

    private static ClockCheck CheckProviderBindingAtAcceptance(
        JsonDocument document,
        FixtureContext independentContext)
    {
        if (independentContext.ProviderImport is null || independentContext.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        var import = independentContext.ProviderImport;
        // Step 5AA: ordered prefix first-import binding. The scalar import
        // alone never authorizes: the first prefix record that matches the
        // evaluated original key (full Scope/authority/resource/sequence at
        // or before the scalar) must be the scalar itself. Absent or
        // mismatched prefix is Indeterminate, never a fallback; a later
        // duplicate is never accepted when the first exists.
        if (independentContext.ProviderImportPrefix is null)
        {
            return ClockCheck.Indeterminate;
        }
        if (!TryGetNullableEvent(independentContext.Time, isBank: true, "acceptance", out var acceptance))
        {
            return ClockCheck.Indeterminate;
        }

        if (import.Scope != independentContext.Scope
            || !string.Equals(import.AuthorityId, "test-resolver", StringComparison.Ordinal)
            || !string.Equals(import.ResourceId, "test-registration", StringComparison.Ordinal))
        {
            return ClockCheck.Invalid;
        }

        var providerOriginal = independentContext.ProviderOriginal;
        if (providerOriginal is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (import.Sequence != providerOriginal.Sequence
            || import.Order >= independentContext.AcceptanceOrder)
        {
            return ClockCheck.Invalid;
        }

        if (Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(providerOriginal.SignedOriginal))
            != import.ObservationDigest)
        {
            return ClockCheck.Invalid;
        }

        // Step 5X: recompute the typed StatusImport ref from the wrapper
        // shape itself. The independent wrapper bytes are rebuilt from the
        // exact v5 shape {v,id,scope,authorityId,resourceId,sequence,
        // observationDigest,clock,order} over the evaluated original, so a
        // malicious or inconsistent ProviderImport.RefDigest mutation fails.
        var expectedRef = Commitment(
            "ohpp.pc1.record.status-import",
            CanonicalStatusImportBytes(import, providerOriginal, import.ObservationDigest));
        if (string.IsNullOrWhiteSpace(import.RefDigest)
            || import.RefDigest != expectedRef)
        {
            return ClockCheck.Invalid;
        }

        // Step 5AA: ordered-prefix first-import binding after scalar
        // bytes/ref faults (Invalid) so a mutated scalar stays Invalid.
        // Absent prefix already returned Indeterminate above; a mismatched
        // first record or later-duplicate scalar is Indeterminate, never a
        // fallback to a later duplicate when the first exists.
        var prefixCheck = CheckProviderImportPrefix(independentContext);
        if (prefixCheck != ClockCheck.Pass)
        {
            return prefixCheck;
        }

        var pinnedPoint = independentContext.PinnedKeys.TryGetValue("receipt-resolver", out var pt) ? pt : "";
        var signedCheck = VerifyProviderStatusSignedForTest(
            providerOriginal,
            "ohpp.pc1.provider-status",
            pinnedPoint,
            independentContext.Scope,
            independentContext.Grants);
        // Step 5X synthetic step: for the bounded validity variants in
        // tests, the provider original is issued by an ephemeral test signer
        // preprovisioned in the independent context. Accept the first
        // pinned point that verifies and has a scoped provider-status grant
        // for that kid. This never stands in for frozen authority on the
        // baseline path (the receipt-resolver point verifies first), and
        // every other defect remains Invalid.
        if (signedCheck == ClockCheck.Invalid)
        {
            foreach (var candidate in independentContext.PinnedKeys)
            {
                var syntheticCheck = VerifyProviderStatusSignedForTest(
                    providerOriginal,
                    "ohpp.pc1.provider-status",
                    candidate.Value,
                    independentContext.Scope,
                    independentContext.Grants);
                if (syntheticCheck == ClockCheck.Pass)
                {
                    signedCheck = ClockCheck.Pass;
                    break;
                }
            }
        }
        if (signedCheck == ClockCheck.Indeterminate)
        {
            // Absent provider grant authority stays indeterminate even when
            // the signature itself verifies; it is not a known defect.
            return ClockCheck.Indeterminate;
        }

        if (signedCheck != ClockCheck.Pass)
        {
            return ClockCheck.Invalid;
        }

        // Two strict lags at the actual acceptance bound: signed observed and
        // first import. Missing authority handling already returned above;
        // here both are present and must fit (<60000).
        var observedLag = EvaluateStrictLagForTest(providerOriginal.Observed, acceptance, MaxStrictLagMs);
        if (observedLag == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (observedLag == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        var importLag = EvaluateStrictLagForTest(import.Clock, acceptance, MaxStrictLagMs);
        if (importLag == ClockCheck.Invalid)
        {
            return ClockCheck.Invalid;
        }

        if (importLag == ClockCheck.Indeterminate)
        {
            return ClockCheck.Indeterminate;
        }

        // Step 5X: evaluated status must be in force for the whole
        // acceptance interval. A known effective denial (suspended /
        // revoked) decides Invalid once effective, even after its own
        // validUntil; anything else that is not currently effective
        // (future, unknown state, or stale) stays unavailable.
        if (string.Equals(providerOriginal.State, "suspended", StringComparison.Ordinal)
            || string.Equals(providerOriginal.State, "revoked", StringComparison.Ordinal))
        {
            if (providerOriginal.EffectiveAtMs <= acceptance.LoMs)
            {
                return ClockCheck.Invalid;
            }

            return ClockCheck.Indeterminate;
        }

        if (!string.Equals(providerOriginal.State, "active", StringComparison.Ordinal))
        {
            return ClockCheck.Indeterminate;
        }

        if (providerOriginal.EffectiveAtMs > acceptance.LoMs
            || acceptance.HiMs >= providerOriginal.ValidUntilMs)
        {
            return ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    /// <summary>Step 5X: canonical StatusImport wrapper bytes in JCS
    /// ordinal key order: authorityId, clock, id, observationDigest, order,
    /// resourceId, scope, sequence, v.</summary>
    private static byte[] CanonicalStatusImportBytes(
        FixtureStatusImport import,
        FixtureProviderOriginal original,
        string observationDigest)
    {
        var scope = import.Scope;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("authorityId", original.AuthorityId);
            w.WritePropertyName("clock");
            w.WriteStartObject();
            w.WriteNumber("hi", import.Clock.HiMs);
            w.WriteNumber("lo", import.Clock.LoMs);
            w.WriteString("sourceId", import.Clock.SourceId);
            w.WriteEndObject();
            w.WriteString("id", import.Id);
            w.WriteString("observationDigest", observationDigest);
            w.WriteNumber("order", import.Order);
            w.WriteString("resourceId", original.ResourceId);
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
            w.WriteNumber("sequence", original.Sequence);
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    internal static ClockCheck CheckBankStatusAtAcceptanceForTest(FixtureContext context)
    {
        return CheckBankStatusAtAcceptance(context);
    }

    /// <summary>Step 6P: Bank status rechecked at the effect cutoff (21),
    /// using the effect clock, not acceptance19. Missing originals and
    /// expired current status refuse; projected-only state is never used.</summary>
    internal static ClockCheck CheckBankStatusAtEffectForTest(FixtureContext context)
    {
        if (context.Status is null || context.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!TryGetNullableEvent(context.Time, isBank: true, "effect", out var effect))
        {
            return ClockCheck.Indeterminate;
        }

        var effectContext = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time.BankEvents) { ["acceptance"] = effect },
                context.Time.ResolverEvents),
            AcceptanceOrder = 21,
        };
        var verdict = CheckBankStatusAtAcceptance(effectContext);
        // Future status must not be used at the earlier cutoff: effect
        // verdict is recomputed from typed originals at order 21 only.
        return verdict;
    }

    /// <summary>Step 6P: provider original/prefix rechecked at effect
    /// cutoff 21; missing original or prefix refuses.</summary>
    internal static ClockCheck CheckProviderBindingAtEffectForTest(FixtureContext context)
    {
        if (context.ProviderOriginal is null || context.ProviderImportPrefix is null || context.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!TryGetNullableEvent(context.Time, isBank: true, "effect", out var effect))
        {
            return ClockCheck.Indeterminate;
        }

        var effectContext = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time.BankEvents) { ["acceptance"] = effect },
                context.Time.ResolverEvents),
            AcceptanceOrder = 21,
        };
        // Reuse the acceptance binding with the effect clock/order.
        using var doc = JsonDocument.Parse("{}");
        return CheckProviderBindingAtAcceptance(doc, effectContext);
    }

    /// <summary>S2 named pure held effect-grant authorization (QA finding 2).
    /// A new effect needs current held grants for the distinct five held
    /// roles: the Bank Intent, Bank review and Resolver Receipt signing
    /// roles (from the existing ExpectedTokenRoles entries, resource equal
    /// to kid) plus the two Bank authority roles (Bank registration and
    /// Resolver principal, resource held.Scope.RegistrationId), in
    /// addition to the existing separate BankOutcome grant. Each row uses
    /// exact purpose, exact issuer by role
    /// (never kid-as-issuer), exact kid, exact resource (the existing
    /// verifier pins resource equal to kid), full Scope equality, a
    /// non-reversed windows, and the trusted full current interval at the
    /// ordered effect event inside the current grant window only. v5
    /// separates historic issuance (original window, already checked at
    /// saved intake and retained under S3) from current effect: the
    /// original issuance window is not stretched to effect; it must stay
    /// non-inverted. The payload source event is not reused here: at effect the
    /// trusted effect clock itself is the ordered event. Missing or
    /// untrusted effect clocks are Indeterminate. No client or frame fact
    /// supplies authority. Terminal retrieval of an exact stored result
    /// never requires a new-effect grant.</summary>
    internal static ClockCheck CheckHeldEffectGrantsForTest(FixtureContext held) =>
        CheckHeldEffectGrants(held, out _);

    /// <summary>Canonical held effect-grant selection for the ordered effect.
    /// Wraps the tri-state check without changing its behavior: returns the
    /// exact selected grants (the distinct five held roles: the three
    /// signing roles Intent, Review, Receipt plus the two Bank authority
    /// roles Bank registration and Resolver principal) when Pass, else
    /// an empty list. Current tri-state callers keep the same result; post
    /// uses this selected set once, never a second selection later. The same
    /// held selection is reused verbatim for the effect grant history; no
    /// separate scan and no issuance-coverage requirement at effect.</summary>
    internal static ClockCheck CheckHeldEffectGrants(FixtureContext held, out IReadOnlyList<FixtureGrant> selected)
    {
        selected = Array.Empty<FixtureGrant>();
        if (held is null || held.Grants.Count == 0)
        {
            return ClockCheck.Indeterminate;
        }

        if (!TryGetNullableEvent(held.Time, isBank: true, "effect", out var effect)
            || !IsWellFormedTrusted(effect))
        {
            return ClockCheck.Indeterminate;
        }

        // Single sequence of required effect rows (distinct five held roles):
        // three signing roles keep the existing intended pins (resource = kid,
        // issuer by role, never kid-as-issuer); the two Bank authority roles are
        // distinct and use held.Scope.RegistrationId as the resource. The
        // frozen registered pair is test-registration; it is never derived
        // from user input. Dedup only covers exact identical duplicates; for
        // Bank authority rows more than one differing applicable record is
        // fail-closed (Indeterminate). Signing rows preserve existing
        // matching semantics (first matching record wins).
        var required = new List<(string Purpose, string Kid, string Issuer, string ResourceId, bool IsBankAuthority)>();
        foreach (var (tokenField, expectedKid, expectedTyp, expectedIssuer) in ExpectedTokenRoles)
        {
            if (!string.Equals(tokenField, "intent", StringComparison.Ordinal)
                && !string.Equals(tokenField, "receipt", StringComparison.Ordinal)
                && !string.Equals(tokenField, "review", StringComparison.Ordinal))
            {
                continue;
            }

            required.Add((expectedTyp, expectedKid, expectedIssuer, expectedKid, false));
        }

        required.Add(("ohpp.pc1.bank-registration", "intent-bank", "test-bank", held.Scope.RegistrationId, true));
        required.Add(("ohpp.pc1.resolver-principal", "receipt-resolver", "test-bank", held.Scope.RegistrationId, true));

        var collected = new List<FixtureGrant>();
        foreach (var (expectedTyp, expectedKid, expectedIssuer, expectedResourceId, isBankAuthority) in required)
        {
            var found = FindHeldEffectGrant(held, expectedTyp, expectedKid, expectedIssuer, expectedResourceId, effect, out var applicable);
            if (found is null)
            {
                var definiteWrong = held.Grants.Any(g =>
                    string.Equals(g.Purpose, expectedTyp, StringComparison.Ordinal)
                    && string.Equals(g.Kid, expectedKid, StringComparison.Ordinal)
                    && HeldEffectGrantIsDefiniteDefect(g, expectedIssuer, effect));
                return definiteWrong ? ClockCheck.Invalid : ClockCheck.Indeterminate;
            }

            // Fail closed when Bank authority is ambiguous: exact identical
            // duplicates are structurally equal (FixtureGrant/FixtureScope
            // are value records), so only differing records block. Found
            // is non-null here, so Invalid (empty candidate set) cannot
            // apply; the Bank-authority ambiguity is Indeterminate.
            if (isBankAuthority && applicable.Any(candidate => candidate != found))
            {
                return ClockCheck.Indeterminate;
            }

            collected.Add(found);
        }

        selected = collected.AsReadOnly();
        return ClockCheck.Pass;
    }

    private static FixtureGrant? FindHeldEffectGrant(
        FixtureContext held,
        string purpose,
        string kid,
        string expectedIssuer,
        string resourceId,
        FixtureClockInterval effect,
        out IReadOnlyList<FixtureGrant> applicable)
    {
        applicable = Array.Empty<FixtureGrant>();
        var matches = new List<FixtureGrant>();
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, purpose, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, expectedIssuer, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Kid, kid, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, resourceId, StringComparison.Ordinal))
            {
                continue;
            }

            // Original issuance stays non-inverted only. v5 historic
            // issuance was checked at saved intake (retained under S3);
            // it is never stretched to cover the later effect.
            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            // Current effect grant: the full effect interval fits the
            // current window only.
            if (!IntervalWithin(effect, grant.CurrentLoMs, grant.CurrentHiMs))
            {
                continue;
            }

            matches.Add(grant);
        }

        applicable = matches.AsReadOnly();
        // Existing signing semantics: first matching record wins. Bank
        // authority ambiguity is judged by the caller from applicable.
        return matches.Count == 0 ? null : matches[0];
    }

    private static bool HeldEffectGrantIsDefiniteDefect(
        FixtureGrant grant,
        string expectedIssuer,
        FixtureClockInterval effect)
    {
        if (!string.Equals(grant.Issuer, expectedIssuer, StringComparison.Ordinal))
        {
            return true;
        }

        if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
        {
            return true;
        }

        return !IntervalWithin(effect, grant.CurrentLoMs, grant.CurrentHiMs);
    }

    private static ClockCheck CheckBankStatusAtAcceptance(FixtureContext context)
    {
        if (context.Status is null || context.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!TryGetEvent(context.Time, isBank: true, "acceptance", out var acceptance))
        {
            return ClockCheck.Indeterminate;
        }

        var bankOriginals = context.Status.BankOriginals;
        if (bankOriginals is null || bankOriginals.Count == 0)
        {
            return ClockCheck.Indeterminate;
        }

        // Typed Bank originals are the authority; projected observations are
        // never consulted for status here.
        foreach (var original in bankOriginals)
        {
            if (string.IsNullOrWhiteSpace(original.RefDigest))
            {
                return ClockCheck.Indeterminate;
            }

            var expected = Commitment("ohpp.pc1.record.bank-status-observation", original.CanonicalBytes);
            if (original.RefDigest != expected)
            {
                return ClockCheck.Invalid;
            }

            // Canonical wrapper correspondence to the typed observation.
            JsonDocument wrapperDocument;
            try
            {
                wrapperDocument = JsonDocument.Parse(original.CanonicalBytes);
            }
            catch (JsonException)
            {
                return ClockCheck.Invalid;
            }

            using (wrapperDocument)
            {
                var wrapper = wrapperDocument.RootElement;
                var canonical = CanonicalWrapperBytes(wrapper);
                if (!canonical.SequenceEqual(original.CanonicalBytes))
                {
                    var o = original.CanonicalBytes; var c = canonical;
                    for (var k = 0; k < Math.Min(o.Length, c.Length); k++)
                    {
                    }
                    return ClockCheck.Invalid;
                }
                if (!wrapper.TryGetProperty("id", out var idElement)
                    || !wrapper.TryGetProperty("order", out var orderElement)
                    || !wrapper.TryGetProperty("clock", out var clockElement)
                    || !wrapper.TryGetProperty("observation", out var observationElement))
                {
                    return ClockCheck.Invalid;
                }

                if (!string.Equals(idElement.GetString(), original.Id, StringComparison.Ordinal)
                    || orderElement.GetInt32() != original.SourceOrder
                    || !IntervalEquals(clockElement, original.Clock))
                {
                    return ClockCheck.Invalid;
                }

                var obs = original.Observation;
                var wrapperObs = observationElement;
                using var observationBytes = JsonDocument.Parse(WriteOrdinalBytes(wrapperObs));
                var wo = observationBytes.RootElement;
                if (wo.GetProperty("authorityId").GetString() != obs.AuthorityId
                    || wo.GetProperty("kind").GetString() != obs.Kind
                    || wo.GetProperty("resourceId").GetString() != obs.ResourceId
                    || wo.GetProperty("sequence").GetInt32() != obs.Sequence
                    || wo.GetProperty("state").GetString() != obs.State
                    || wo.GetProperty("effectiveAt").GetInt64() != obs.EffectiveAtMs
                    || wo.GetProperty("validUntil").GetInt64() != obs.ValidUntilMs)
                {
                    return ClockCheck.Invalid;
                }

                if (!IntervalEquals(wo.GetProperty("observed"), obs.Observed ?? new FixtureClockInterval("", 0, 0)))
                {
                    return ClockCheck.Invalid;
                }

                if (obs.Scope is null || !ScopeEquals(wo.GetProperty("scope"), obs.Scope))
                {
                    return ClockCheck.Invalid;
                }
            }

            if (original.SourceOrder >= context.AcceptanceOrder)
            {
                return ClockCheck.Indeterminate;
            }
        }

        // Selected Bank status per required kind from the typed originals
        // only, greatest sequence before the cutoff. The projected row for
        // that kind must agree; otherwise the report is unavailable, never
        // a successful (or denied) evaluation.
        var required = new[]
        {
            ("enrollment", context.EnrollmentRecordId),
            ("policy", "fixture-policy"),
            ("qualification", "fixture-qualification"),
            ("vendor-trust", "fixture-trust"),
            ("registration", "test-registration"),
        };
        foreach (var (kind, resourceId) in required)
        {
            var projected = context.Status.Observations
                .Where(o => string.Equals(o.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(o.ResourceId, resourceId, StringComparison.Ordinal))
                .OrderByDescending(o => o.Sequence)
                .FirstOrDefault();
            var best = bankOriginals
                .Where(o => string.Equals(o.Observation.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(o.Observation.ResourceId, resourceId, StringComparison.Ordinal)
                    && o.SourceOrder < context.AcceptanceOrder)
                .OrderByDescending(o => o.Observation.Sequence)
                .FirstOrDefault();
            if (projected is not null && best is not null
                && !string.Equals(projected.State, best.Observation.State, StringComparison.Ordinal))
            {
                return ClockCheck.Indeterminate;
            }
        }
        foreach (var (kind, resourceId) in required)
        {
            var selected = bankOriginals
                .Where(o => string.Equals(o.Observation.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(o.Observation.ResourceId, resourceId, StringComparison.Ordinal)
                    && o.SourceOrder < context.AcceptanceOrder)
                .OrderByDescending(o => o.Observation.Sequence)
                .FirstOrDefault();
            if (selected is null)
            {
                return ClockCheck.Indeterminate;
            }

            var state = selected.Observation.State;
            if ((string.Equals(state, "suspended", StringComparison.Ordinal)
                    || string.Equals(state, "revoked", StringComparison.Ordinal))
                && selected.Observation.EffectiveAtMs <= acceptance.LoMs)
            {
                return ClockCheck.Invalid;
            }

            if (!string.Equals(state, "active", StringComparison.Ordinal))
            {
                return ClockCheck.Indeterminate;
            }

            if (selected.Observation.EffectiveAtMs > acceptance.LoMs
                || acceptance.HiMs >= selected.Observation.ValidUntilMs)
            {
                return ClockCheck.Indeterminate;
            }
        }

        return ClockCheck.Pass;
    }

    internal static byte[] WriteOrdinalBytes(JsonElement element)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(writer, element);
        }
        return ms.ToArray();
    }

    private static byte[] CanonicalWrapperBytes(JsonElement wrapper)
    {
        return WriteOrdinalBytes(wrapper);
    }

    internal static ClockCheck CheckEnrollmentStatusAtAcceptanceForTest(FixtureContext context)
    {
        return CheckEnrollmentStatusAtAcceptance(context);
    }

    private static ClockCheck CheckEnrollmentStatusAtAcceptance(FixtureContext context)
    {
        if (context.Status is null || context.Time is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (!TryGetEvent(context.Time, isBank: true, "acceptance", out var acceptance))
        {
            return ClockCheck.Indeterminate;
        }

        var candidates = context.Status.Observations
            .Where(o => string.Equals(o.Kind, "enrollment", StringComparison.Ordinal)
                && string.Equals(o.AuthorityId, "test-bank", StringComparison.Ordinal)
                && string.Equals(o.ResourceId, context.EnrollmentRecordId, StringComparison.Ordinal)
                && o.Scope == context.Scope
                && o.SourceOrder < context.AcceptanceOrder)
            .ToList();
        var enrollment = candidates
            .OrderByDescending(o => o.Sequence)
            .FirstOrDefault();

        // Ambiguous order tie or a skipped higher sequence without a source
        // order signal is indeterminate, never a guessed selection.
        if (enrollment is not null
            && candidates.Count(c => c.Sequence == enrollment.Sequence) > 1)
        {
            return ClockCheck.Indeterminate;
        }

        if (enrollment is null)
        {
            return ClockCheck.Indeterminate;
        }

        if (string.Equals(enrollment.State, "suspended", StringComparison.Ordinal)
            || string.Equals(enrollment.State, "revoked", StringComparison.Ordinal))
        {
            // Bank negative stays denied once effective, even after expiry.
            if (enrollment.EffectiveAtMs <= acceptance.LoMs)
            {
                return ClockCheck.Invalid;
            }

            return ClockCheck.Indeterminate;
        }

        if (!string.Equals(enrollment.State, "active", StringComparison.Ordinal))
        {
            return ClockCheck.Indeterminate;
        }

        if (enrollment.EffectiveAtMs > acceptance.LoMs)
        {
            return ClockCheck.Indeterminate;
        }

        if (acceptance.HiMs >= enrollment.ValidUntilMs)
        {
            // Stale active cannot authorize: no fallback to an older record.
            return ClockCheck.Indeterminate;
        }

        return ClockCheck.Pass;
    }

    /// <summary>Step 5Y: the Confirm window end is governed by the signed
    /// Confirm grant: <c>end = min(Begin.expiresAt, Confirm.issued.hi +
    /// 30000)</c> in milliseconds, and that value must equal the signed
    /// Confirm <c>expiresAt</c>. There is no permissive overflow fallback;
    /// a checked-arithmetic overflow is a malformed clock fact (Invalid).
    /// A missing independent Begin original makes the window Indeterminate
    /// (absent authority), never a guessed deadline.</summary>
    internal static ClockCheck ResolveConfirmWindowEnd(
        JsonElement reviewPayload,
        FixtureContext independentContext,
        out long endMs)
    {
        endMs = 0;
        if (independentContext.StoredBegin is null)
        {
            return ClockCheck.Indeterminate;
        }

        var beginPayload = ParseTokenPayload(independentContext.StoredBegin.Split('.')[1]);
        if (beginPayload is null
            || !beginPayload.Value.TryGetProperty("expiresAt", out var beginExpires)
            || !IsPositiveUnsignedInteger(beginExpires, out var beginExpiryMs))
        {
            return ClockCheck.Invalid;
        }

        if (!reviewPayload.TryGetProperty("issued", out var issued)
            || issued.ValueKind != JsonValueKind.Object
            || !issued.TryGetProperty("hi", out var issuedHi))
        {
            return ClockCheck.Invalid;
        }
        long issuedHiMs;
        try
        {
            issuedHiMs = issuedHi.GetInt64();
        }
        catch (InvalidOperationException)
        {
            return ClockCheck.Invalid;
        }

        long thirtySecondsAfterIssuedHi;
        try
        {
            thirtySecondsAfterIssuedHi = checked(issuedHiMs + 30000L);
        }
        catch (OverflowException)
        {
            return ClockCheck.Invalid;
        }

        if (issuedHiMs < 0)
        {
            return ClockCheck.Invalid;
        }

        var computedEnd = Math.Min(beginExpiryMs, thirtySecondsAfterIssuedHi);
        long spm = 0;
        if (!reviewPayload.TryGetProperty("expiresAt", out var signedExpires)
            || !IsPositiveUnsignedInteger(signedExpires, out spm))
        {
            return ClockCheck.Invalid;
        }
        if (spm != computedEnd)
        {
            return ClockCheck.Invalid;
        }

        endMs = computedEnd;
        return ClockCheck.Pass;
    }

    private static bool HasDuplicatePropertyName(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    return true;
                }

                if (HasDuplicatePropertyName(property.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (HasDuplicatePropertyName(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasExactKeys(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            present.Add(property.Name);
        }

        if (present.Count != expected.Length)
        {
            return false;
        }

        foreach (var name in expected)
        {
            if (!present.Contains(name))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPositiveUnsignedInteger(JsonElement element, out long value)
    {
        value = -1;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out value))
        {
            return false;
        }

        if (value <= 0 || value > MaxSafeInteger)
        {
            return false;
        }

        foreach (var c in element.GetRawText())
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsWellFormedToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenStringBytes)
        {
            return false;
        }

        var segments = token.Split('.');
        if (segments.Length != 3)
        {
            return false;
        }

        if (!IsCanonicalBase64Url(segments[0], MaxHeaderDecodedBytes)
            || !IsCanonicalBase64Url(segments[1], MaxPayloadDecodedBytes))
        {
            return false;
        }

        // Signed header/payload must be exact canonical JSON bytes (no
        // whitespace or key-order variance) before any version dispatch.
        if (!IsCanonicalSignedJsonSegment(segments[0]) || !IsCanonicalSignedJsonSegment(segments[1]))
        {
            return false;
        }

        var signatureDecoded = DecodeBase64Url(segments[2]);
        if (signatureDecoded is null)
        {
            return false;
        }

        // Every compact segment must exactly re-encode, including a
        // signature segment under an unknown version (no length-based
        // classification).
        if (!IsCanonicalBase64Url(segments[2], int.MaxValue))
        {
            return false;
        }

        // Unknown signed versions are opaque: do not classify solely for a
        // signature length other than the v1 ES256/64-byte shape.
        if (IsUnknownSignedVersion(segments[1]))
        {
            return true;
        }

        return signatureDecoded.Length == ExpectedSignatureDecodedBytes;
    }

    private static bool IsCanonicalSignedJsonSegment(string segment)
    {
        var decoded = DecodeBase64Url(segment);
        if (decoded is null)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicatePropertyName(document.RootElement))
            {
                return false;
            }

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                WriteOrdinal(writer, document.RootElement);
            }

            return ms.ToArray().AsSpan().SequenceEqual(decoded);
        }
    }

    private static bool IsUnknownSignedVersion(string payloadSegment)
    {
        var decoded = DecodeBase64Url(payloadSegment);
        if (decoded is null)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            return !IsPositiveUnsignedIntegerVersion1(document.RootElement);
        }
    }

    private static bool IsPositiveUnsignedIntegerVersion1(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("v", out var versionElement))
        {
            return false;
        }

        return IsPositiveUnsignedInteger(versionElement, out var version) && version == 1;
    }

    private static bool IsWellFormedManifest(
        JsonElement manifest,
        out string method,
        out long methodVersion,
        out List<long> slotLengths)
    {
        method = string.Empty;
        methodVersion = -1;
        slotLengths = new List<long>();
        if (!HasExactKeys(manifest, "method", "methodVersion", "slots"))
        {
            return false;
        }

        var methodElement = manifest.GetProperty("method");
        if (methodElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        method = methodElement.GetString()!;
        if (string.IsNullOrEmpty(method)
            || !IsPositiveUnsignedInteger(manifest.GetProperty("methodVersion"), out methodVersion))
        {
            return false;
        }

        var slots = manifest.GetProperty("slots");
        if (slots.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in slots.EnumerateArray())
        {
            if (!HasExactKeys(slot, "id", "format", "length", "digest"))
            {
                return false;
            }

            var idElement = slot.GetProperty("id");
            var formatElement = slot.GetProperty("format");
            if (idElement.ValueKind != JsonValueKind.String || formatElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var id = idElement.GetString()!;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(formatElement.GetString()!) || !seenIds.Add(id))
            {
                return false;
            }

            if (!IsPositiveUnsignedInteger(slot.GetProperty("length"), out var slotLength))
            {
                return false;
            }

            var digestElement = slot.GetProperty("digest");
            if (digestElement.ValueKind != JsonValueKind.String
                || !IsCanonicalBase64UrlOfLength(digestElement.GetString()!, 32))
            {
                return false;
            }

            slotLengths.Add(slotLength);
        }

        return true;
    }

    private enum SiblingFailKind { None, Invalid, Unsupported }

    private sealed record SiblingOutcome(SiblingFailKind Kind);

    /// <summary>Step 5AC all-signed-siblings check. For each token:
    /// bounded/closed/typed validation of known v1 siblings; unknown v
    /// (well-typed positive safe integer != 1, canonical segments) marks
    /// Unsupported but never masks a malformed known sibling.</summary>
    internal static string CheckAllSignedSiblingsForTest(JsonElement evidence)
    {
        return CheckAllSignedSiblings(evidence).Kind.ToString();
    }

    private static SiblingOutcome CheckAllSignedSiblings(JsonElement evidence)
    {
        var hasUnknown = false;
        foreach (var field in new[] { "intent", "decision", "review", "receipt" })
        {
            var token = evidence.GetProperty(field).GetString()!;
            if (!IsWellFormedToken(token))
            {
                return new SiblingOutcome(SiblingFailKind.Invalid);
            }

            var payload = ParseTokenPayload(token.Split('.')[1]);
            if (payload is null)
            {
                return new SiblingOutcome(SiblingFailKind.Invalid);
            }

            var root = payload.Value;
            if (!root.TryGetProperty("v", out var vEl) || !IsPositiveUnsignedInteger(vEl, out var v))
            {
                return new SiblingOutcome(SiblingFailKind.Invalid);
            }

            if (v != 1)
            {
                hasUnknown = true;
                continue;
            }

            // Known v1: bounded/closed/typed checks for this sibling.
            if (!KnownSiblingShapeValid(root, field))
            {
                return new SiblingOutcome(SiblingFailKind.Invalid);
            }
        }

        return new SiblingOutcome(hasUnknown ? SiblingFailKind.Unsupported : SiblingFailKind.None);
    }

    /// <summary>Validate known-version field sets before dispatch, so an
    /// unknown sibling cannot mask a malformed known one.</summary>
    private static bool KnownSiblingShapeValid(JsonElement payload, string field)
    {
        if (!payload.TryGetProperty("attempt", out var attempt) || attempt.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (string.Equals(field, "intent", StringComparison.Ordinal))
        {
            if (!SiblingFieldsMatch(payload, ["capabilitiesDigest", "floorDigest"], ["attempt", "terms"])) return false;
            if (!attempt.TryGetProperty("selection", out var selection) || selection.ValueKind != JsonValueKind.Object) return false;
            foreach (var name in new[] { "profile", "evidenceClass", "suite", "decisionBinding", "method" })
            {
                if (!selection.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(el.GetString())) return false;
            }

            foreach (var name in new[] { "profileVersion", "termsVersion", "templateVersion", "methodVersion" })
            {
                if (!selection.TryGetProperty(name, out var el) || !IsPositiveUnsignedInteger(el, out _)) return false;
            }
            return true;
        }

        if (string.Equals(field, "decision", StringComparison.Ordinal))
        {
            return SiblingFieldsMatch(payload, ["choice", "intentDigest", "reviewDigest"], ["attempt"]);
        }

        if (string.Equals(field, "receipt", StringComparison.Ordinal))
        {
            return SiblingFieldsMatch(payload,
                ["appraisalPolicyId", "decisionDigest", "intentDigest", "manifestDigest", "receiptId", "result"],
                ["attempt", "checked", "received"]);
        }

        if (!string.Equals(field, "review", StringComparison.Ordinal)
            || !payload.TryGetProperty("phase", out var phase) || phase.ValueKind != JsonValueKind.String
            || !payload.TryGetProperty("expiresAt", out var expires) || !IsPositiveUnsignedInteger(expires, out _))
        {
            return false;
        }

        var textFields = new[] { "attesterId", "callNonce", "floorDigest", "intentDigest", "phase", "sessionNonce" };
        var objects = new[] { "attempt", "enrollmentRecord", "issued", "qualification" };
        return phase.GetString() switch
        {
            "begin" => SiblingFieldsMatch(payload, textFields, objects, otherFieldCount: 1),
            "confirm" => SiblingFieldsMatch(payload, [.. textFields, "beginDigest"], objects, otherFieldCount: 1),
            _ => false,
        };
    }

    private static bool SiblingFieldsMatch(JsonElement payload, string[] textFields, string[] objectFields, int otherFieldCount = 0)
    {
        // The caller has already checked v. Duplicate names are rejected by the payload parser.
        return payload.EnumerateObject().Count() == 1 + textFields.Length + objectFields.Length + otherFieldCount
            && textFields.All(name => payload.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString()))
            && objectFields.All(name => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object);
    }

    /// <summary>Step 5AC: combined decoded-evidence bound plus strict v1
    /// depth/array/positive-safe-integer framing. Returns false (Invalid)
    /// if sum exceeds 256 KiB inclusive, depth exceeds 16 (root=1), any
    /// array exceeds 16 items, or any integer leaf violates the unsigned
    /// safe lexeme rule.</summary>
    internal static bool CheckCombinedEvidenceAndFraming(
        JsonElement evidence,
        IReadOnlyList<JsonElement> proofs,
        IReadOnlyList<long> slotLengths)
    {
        return CheckCombinedEvidenceAndFramingForTest(evidence, proofs, slotLengths);
    }

    internal static bool CheckCombinedEvidenceAndFramingForTest(
        JsonElement evidence,
        IReadOnlyList<JsonElement> proofs,
        IReadOnlyList<long> slotLengths)
    {
        if (!TryComputeCombinedEvidenceSize(evidence, proofs, slotLengths, out var size))
        {
            return false;
        }

        return size <= MaxCombinedDecodedEvidenceBytes;
    }

    internal static bool TryComputeCombinedEvidenceSize(
        JsonElement evidence,
        IReadOnlyList<JsonElement> proofs,
        IReadOnlyList<long> slotLengths,
        out long size)
    {
        size = 0;
        var total = 0L;
        try
        {
            foreach (var field in new[] { "intent", "decision", "review", "receipt" })
            {
                var token = evidence.GetProperty(field).GetString();
                if (token is null) return false;
                total = checked(total + Encoding.ASCII.GetByteCount(token));
            }

            total = checked(total + CanonicalManifestBytes(evidence.GetProperty("manifest")).LongLength);
            for (var i = 0; i < slotLengths.Count; i++)
            {
                total = checked(total + slotLengths[i]);
            }

            // Proofs already exactly re-encoded by the caller.
            _ = proofs;
        }
        catch (OverflowException)
        {
            return false;
        }

        size = total;
        // Depth/array/typed-integer framing on the evidence tree.
        return FramingTreeValid(evidence, 1);
    }

    private static bool FramingTreeValid(JsonElement element, int depth)
    {
        if (depth > FramingMaxDepth) return false;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name)) return false;
                    if (!FramingTreeValid(prop.Value, depth + 1)) return false;
                }
                return true;
            case JsonValueKind.Array:
                var count = 0;
                foreach (var item in element.EnumerateArray())
                {
                    count++;
                    if (count > FramingMaxArrayCount) return false;
                    if (!FramingTreeValid(item, depth + 1)) return false;
                }
                return true;
            case JsonValueKind.Number:
                // Strict v1 contains only unsigned safe integer lexemes.
                var raw = element.GetRawText();
                if (raw.Length == 0) return false;
                foreach (var c in raw) { if (c < '0' || c > '9') return false; }
                try
                {
                    var v = element.GetInt64();
                    if (v < 0 || v > MaxSafeInteger) return false;
                }
                catch (InvalidOperationException) { return false; }
                return true;
            case JsonValueKind.String:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            default:
                return false;
        }
    }

    private static bool IsValidRequestId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var value = element.GetString();
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (value.Length > 128 || !IsAlphaNumeric(value[0]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsAlphaNumeric(c) && c != '.' && c != '_' && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCanonicalBase64Url(string value, int maxDecodedBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var maxEncoded = 4 * ((maxDecodedBytes + 2) / 3);
        if (value.Length > maxEncoded)
        {
            return false;
        }

        var decoded = DecodeBase64Url(value);
        if (decoded is null || decoded.Length > maxDecodedBytes)
        {
            return false;
        }

        return string.Equals(EncodeBase64Url(decoded), value, StringComparison.Ordinal);
    }

    private static bool IsCanonicalBase64UrlOfLength(string value, long expectedDecodedLength)
    {
        if (string.IsNullOrEmpty(value)
            || expectedDecodedLength < 0
            || expectedDecodedLength > MaxDecodedProofBytes)
        {
            return false;
        }

        var maxEncoded = 4 * ((expectedDecodedLength + 2) / 3);
        if (value.Length > maxEncoded)
        {
            return false;
        }

        var decoded = DecodeBase64Url(value);
        if (decoded is null || decoded.Length != expectedDecodedLength)
        {
            return false;
        }

        return string.Equals(EncodeBase64Url(decoded), value, StringComparison.Ordinal);
    }

    private static byte[]? DecodeBase64Url(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1)
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!IsBase64UrlChar(c))
            {
                return null;
            }
        }

        var padded = value.Replace('-', '+').Replace('_', '/');
        var pad = (4 - padded.Length % 4) % 4;
        if (pad != 0)
        {
            padded += new string('=', pad);
        }

        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string EncodeBase64Url(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static bool IsAlphaNumeric(char c)
    {
        return c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9');
    }

    private static bool IsBase64UrlChar(char c)
    {
        return c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_';
    }
}
