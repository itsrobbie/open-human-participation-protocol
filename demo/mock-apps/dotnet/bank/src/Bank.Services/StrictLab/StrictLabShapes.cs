using System.Text.Json;
using Bank.Domain.StrictLab;

namespace Bank.Services.StrictLab;

/// <summary>
/// Closed-shape readers/writers for the v5 lab profile and the frozen v5
/// Initiation. Every reader enforces exact member sets and primitive
/// rules; writers emit canonical JCS (ordinal order). The lab descriptor
/// owns: Selection {profile=lab-bank-transfer, evidenceClass=scripted-choice,
/// suite=jcs-es256-1, decisionBinding=lab-jws-1, method=ohpp.lab-staged-choice,
/// versions 1, options={qualificationId}}; Floor requiredClaims
/// [exact-action-signature, synthetic-attempt-binding]; qualification and
/// enrollment record shapes from corrected contract section 3.
/// </summary>
public static class StrictLabShapes
{
    public const string LabProfile = "lab-bank-transfer";
    public const string LabEvidenceClass = "scripted-choice";
    public const string LabSuite = "jcs-es256-1";
    public const string LabDecisionBinding = "lab-jws-1";
    public const string LabMethod = "ohpp.lab-staged-choice";
    public const string CapabilitiesTyp = "ohpp.pc1.capabilities";
    public const string IntentTyp = "ohpp.pc1.intent";
    public const string ProviderStatusTyp = "ohpp.pc1.provider-status";
    public const long LabEpochSeconds = 2000000000L;

    // ---------------- Scope ----------------
    public static bool TryReadScope(JsonElement el, out StrictLabScope? scope)
    {
        scope = null;
        if (!StrictLabCodec.ExactKeys(el, "bankId", "bankOrigin", "environment", "registrationId", "resolverId", "resolverOrigin", "subjectId", "tenantId")) return false;
        var environment = StrictLabCodec.GetString(el, "environment");
        var bankId = StrictLabCodec.GetString(el, "bankId");
        var resolverId = StrictLabCodec.GetString(el, "resolverId");
        var tenantId = StrictLabCodec.GetString(el, "tenantId");
        var subjectId = StrictLabCodec.GetString(el, "subjectId");
        var registrationId = StrictLabCodec.GetString(el, "registrationId");
        var bankOrigin = StrictLabCodec.GetString(el, "bankOrigin");
        var resolverOrigin = StrictLabCodec.GetString(el, "resolverOrigin");
        if (!StrictLabCodec.IsId(environment) || !StrictLabCodec.IsId(bankId) || !StrictLabCodec.IsId(resolverId)
            || !StrictLabCodec.IsId(tenantId) || !StrictLabCodec.IsId(subjectId) || !StrictLabCodec.IsId(registrationId)
            || !StrictLabCodec.IsOrigin(bankOrigin) || !StrictLabCodec.IsOrigin(resolverOrigin)) return false;
        scope = new StrictLabScope(environment!, bankId!, resolverId!, tenantId!, subjectId!, registrationId!, bankOrigin!, resolverOrigin!);
        return true;
    }

    public static bool ScopeEquals(StrictLabScope a, StrictLabScope b) => a.Equals(b);

    internal static void WriteScope(Utf8JsonWriter w, StrictLabScope s)
    {
        w.WriteStartObject();
        w.WriteString("bankId", s.BankId);
        w.WriteString("bankOrigin", s.BankOrigin);
        w.WriteString("environment", s.Environment);
        w.WriteString("registrationId", s.RegistrationId);
        w.WriteString("resolverId", s.ResolverId);
        w.WriteString("resolverOrigin", s.ResolverOrigin);
        w.WriteString("subjectId", s.SubjectId);
        w.WriteString("tenantId", s.TenantId);
        w.WriteEndObject();
    }

    // ---------------- Terms ----------------
    public static bool TryReadTerms(JsonElement el, out StrictLabTerms? terms)
    {
        terms = null;
        if (!StrictLabCodec.ExactKeys(el, "action", "amount", "beneficiaryLabel", "currency", "destinationId", "destinationRevision", "execution", "fee", "reference", "requesterLabel", "sourceId", "total")) return false;
        var requester = StrictLabCodec.GetString(el, "requesterLabel");
        var beneficiary = StrictLabCodec.GetString(el, "beneficiaryLabel");
        var source = StrictLabCodec.GetString(el, "sourceId");
        var destination = StrictLabCodec.GetString(el, "destinationId");
        var reference = StrictLabCodec.GetString(el, "reference");
        var action = StrictLabCodec.GetString(el, "action");
        var execution = StrictLabCodec.GetString(el, "execution");
        var currency = StrictLabCodec.GetString(el, "currency");
        if (!StrictLabCodec.IsText(requester) || !StrictLabCodec.IsText(beneficiary)
            || !StrictLabCodec.IsId(source) || !StrictLabCodec.IsId(destination) || !StrictLabCodec.IsId(reference)
            || action != "transfer" || execution != "now-once" || currency != "GBP") return false;
        if (!StrictLabCodec.TryGetUInt(el, "destinationRevision", out var destRev) || destRev < 1) return false;
        if (!StrictLabCodec.TryGetUInt(el, "amount", out var amount) || amount < 1) return false;
        if (!StrictLabCodec.TryGetUInt(el, "fee", out var fee)) return false;
        if (!StrictLabCodec.TryGetUInt(el, "total", out var total)) return false;
        if (fee != 0 || total != checked(amount + fee)) return false;
        terms = new StrictLabTerms(requester!, beneficiary!, source!, destination!, reference!, destRev, action!, execution!, currency!, amount, fee, total);
        return true;
    }

    internal static void WriteTerms(Utf8JsonWriter w, StrictLabTerms t)
    {
        w.WriteStartObject();
        w.WriteString("action", t.Action);
        w.WriteNumber("amount", t.Amount);
        w.WriteString("beneficiaryLabel", t.BeneficiaryLabel);
        w.WriteString("currency", t.Currency);
        w.WriteString("destinationId", t.DestinationId);
        w.WriteNumber("destinationRevision", t.DestinationRevision);
        w.WriteString("execution", t.Execution);
        w.WriteNumber("fee", t.Fee);
        w.WriteString("reference", t.Reference);
        w.WriteString("requesterLabel", t.RequesterLabel);
        w.WriteString("sourceId", t.SourceId);
        w.WriteNumber("total", t.Total);
        w.WriteEndObject();
    }

    // ---------------- Selection (lab) ----------------
    public static bool TryReadLabSelection(JsonElement el, out StrictLabSelection? selection)
    {
        selection = null;
        if (!StrictLabCodec.ExactKeys(el, "decisionBinding", "evidenceClass", "method", "methodVersion", "options", "profile", "profileVersion", "suite", "templateVersion", "termsVersion")) return false;
        if (StrictLabCodec.GetString(el, "profile") != LabProfile
            || StrictLabCodec.GetString(el, "evidenceClass") != LabEvidenceClass
            || StrictLabCodec.GetString(el, "suite") != LabSuite
            || StrictLabCodec.GetString(el, "decisionBinding") != LabDecisionBinding
            || StrictLabCodec.GetString(el, "method") != LabMethod) return false;
        foreach (var name in new[] { "profileVersion", "termsVersion", "templateVersion", "methodVersion" })
            if (!StrictLabCodec.TryGetUInt(el, name, out var v) || v != 1) return false;
        if (!el.TryGetProperty("options", out var options) || !StrictLabCodec.ExactKeys(options, "qualificationId")) return false;
        var qid = StrictLabCodec.GetString(options, "qualificationId");
        if (!StrictLabCodec.IsId(qid)) return false;
        selection = new StrictLabSelection(LabProfile, LabEvidenceClass, LabSuite, LabDecisionBinding, LabMethod, 1, 1, 1, 1, qid!);
        return true;
    }

    internal static void WriteSelectionObject(Utf8JsonWriter w, StrictLabSelection s)
    {
        w.WriteStartObject();
        w.WriteString("decisionBinding", s.DecisionBinding);
        w.WriteString("evidenceClass", s.EvidenceClass);
        w.WriteString("method", s.Method);
        w.WriteNumber("methodVersion", s.MethodVersion);
        w.WritePropertyName("options");
        w.WriteStartObject();
        w.WriteString("qualificationId", s.QualificationId);
        w.WriteEndObject();
        w.WriteString("profile", s.Profile);
        w.WriteNumber("profileVersion", s.ProfileVersion);
        w.WriteString("suite", s.Suite);
        w.WriteNumber("templateVersion", s.TemplateVersion);
        w.WriteNumber("termsVersion", s.TermsVersion);
        w.WriteEndObject();
    }

    public static byte[] SelectionJcs(StrictLabSelection s) => WriteJson(w => WriteSelectionObject(w, s));

    public static byte[] TermsJcs(StrictLabTerms terms) => WriteJson(w => WriteTerms(w, terms));

    // ---------------- EnrollmentRef / ref / clock ----------------
    public static bool TryReadEnrollmentRef(JsonElement el, out StrictLabEnrollmentRef? enrollment)
    {
        enrollment = null;
        if (!StrictLabCodec.ExactKeys(el, "credentialId", "epoch", "keyRef")) return false;
        var credentialId = StrictLabCodec.GetString(el, "credentialId");
        var keyRef = StrictLabCodec.GetString(el, "keyRef");
        if (!StrictLabCodec.IsId(credentialId) || !StrictLabCodec.IsD32(keyRef ?? "")) return false;
        if (!StrictLabCodec.TryGetUInt(el, "epoch", out var epoch) || epoch < 1) return false;
        enrollment = new StrictLabEnrollmentRef(credentialId!, epoch, keyRef!);
        return true;
    }

    internal static void WriteEnrollmentRef(Utf8JsonWriter w, StrictLabEnrollmentRef e)
    {
        w.WriteStartObject();
        w.WriteString("credentialId", e.CredentialId);
        w.WriteNumber("epoch", e.Epoch);
        w.WriteString("keyRef", e.KeyRef);
        w.WriteEndObject();
    }

    public static bool TryReadTypedRef(JsonElement el, out TypedRef? reference)
    {
        reference = null;
        if (!StrictLabCodec.ExactKeys(el, "digest", "id")) return false;
        var id = StrictLabCodec.GetString(el, "id");
        var digest = StrictLabCodec.GetString(el, "digest");
        if (!StrictLabCodec.IsId(id) || !StrictLabCodec.IsD32(digest ?? "")) return false;
        reference = new TypedRef(id!, digest!);
        return true;
    }

    internal static void WriteTypedRef(Utf8JsonWriter w, TypedRef r)
    {
        w.WriteStartObject();
        w.WriteString("digest", r.Digest);
        w.WriteString("id", r.Id);
        w.WriteEndObject();
    }

    public static bool TryReadClock(JsonElement el, out StrictLabClock? clock)
    {
        clock = null;
        if (!StrictLabCodec.ExactKeys(el, "hi", "lo", "sourceId")) return false;
        var sourceId = StrictLabCodec.GetString(el, "sourceId");
        if (!StrictLabCodec.IsId(sourceId)) return false;
        if (!StrictLabCodec.TryGetUInt(el, "lo", out var lo) || !StrictLabCodec.TryGetUInt(el, "hi", out var hi) || hi < lo) return false;
        clock = new StrictLabClock(sourceId!, lo, hi);
        return true;
    }

    internal static void WriteClock(Utf8JsonWriter w, StrictLabClock c)
    {
        w.WriteStartObject();
        w.WriteNumber("hi", c.HiMs);
        w.WriteNumber("lo", c.LoMs);
        w.WriteString("sourceId", c.SourceId);
        w.WriteEndObject();
    }

    // ---------------- Initiation (frozen v5) ----------------
    public sealed record InitiationParsed(StrictLabScope Scope, string MandateId, string InitiationId, StrictLabTerms Terms);

    public static bool TryParseInitiation(byte[] canonicalBytes, out InitiationParsed? parsed)
    {
        parsed = null;
        using var doc = JsonDocument.Parse(canonicalBytes);
        var el = doc.RootElement;
        if (!StrictLabCodec.ExactKeys(el, "initiationId", "mandateId", "scope", "terms", "v")) return false;
        if (!StrictLabCodec.TryGetUInt(el, "v", out var v) || v != 1) return false;
        if (!el.TryGetProperty("scope", out var scopeEl) || !TryReadScope(scopeEl, out var scope)) return false;
        var mandateId = StrictLabCodec.GetString(el, "mandateId");
        var initiationId = StrictLabCodec.GetString(el, "initiationId");
        if (!StrictLabCodec.IsId(mandateId) || !StrictLabCodec.IsId(initiationId)) return false;
        if (!el.TryGetProperty("terms", out var termsEl) || !TryReadTerms(termsEl, out var terms)) return false;
        parsed = new InitiationParsed(scope!, mandateId!, initiationId!, terms!);
        return true;
    }

    public static byte[] BuildInitiation(StrictLabScope scope, string mandateId, string initiationId, StrictLabTerms terms) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("initiationId", initiationId);
            w.WriteString("mandateId", mandateId);
            w.WritePropertyName("scope"); WriteScope(w, scope);
            w.WritePropertyName("terms"); WriteTerms(w, terms);
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        });

    public static string InitiationDigest(byte[] canonicalInitiation) =>
        StrictLabCodec.Commitment("ohpp.pc1.initiation", canonicalInitiation);

    public static byte[] PolicyRecordJcs(string policyId, long policyVersion, string limitsId) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("id", policyId);
        w.WriteString("limitsId", limitsId);
        w.WriteNumber("version", policyVersion);
        w.WriteEndObject();
    });

    public static byte[] TrustRecordJcs(string trustSetId, string descriptor) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("descriptor", descriptor);
        w.WriteString("id", trustSetId);
        w.WriteEndObject();
    });

    // ---------------- Floor ----------------
    public static byte[] FloorJcs(StrictLabFloor floor) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WritePropertyName("allowed");
        w.WriteStartArray();
        foreach (var s in floor.Allowed) WriteSelectionObject(w, s);
        w.WriteEndArray();
        w.WriteString("limitsId", floor.LimitsId);
        w.WriteString("policyId", floor.PolicyId);
        w.WriteNumber("policyVersion", floor.PolicyVersion);
        w.WriteString("qualificationId", floor.QualificationId);
        w.WritePropertyName("requiredClaims");
        w.WriteStartArray();
        foreach (var claim in floor.RequiredClaims) w.WriteStringValue(claim);
        w.WriteEndArray();
        w.WritePropertyName("scope"); WriteScope(w, floor.Scope);
        w.WriteString("trustSetId", floor.TrustSetId);
        w.WriteEndObject();
    });

    public static string FloorDigest(StrictLabFloor floor) =>
        StrictLabCodec.Commitment("ohpp.pc1.floor", FloorJcs(floor));

    public static bool TryReadFloor(byte[] canonicalBytes, out StrictLabFloor? floor)
    {
        floor = null;
        using var doc = JsonDocument.Parse(canonicalBytes);
        var el = doc.RootElement;
        if (!StrictLabCodec.ExactKeys(el, "allowed", "limitsId", "policyId", "policyVersion", "qualificationId", "requiredClaims", "scope", "trustSetId")) return false;
        if (!el.TryGetProperty("scope", out var scopeEl) || !TryReadScope(scopeEl, out var scope)) return false;
        var policyId = StrictLabCodec.GetString(el, "policyId");
        var limitsId = StrictLabCodec.GetString(el, "limitsId");
        var trustSetId = StrictLabCodec.GetString(el, "trustSetId");
        var qualificationId = StrictLabCodec.GetString(el, "qualificationId");
        if (!StrictLabCodec.IsId(policyId) || !StrictLabCodec.IsId(limitsId) || !StrictLabCodec.IsId(trustSetId) || !StrictLabCodec.IsId(qualificationId)) return false;
        if (!StrictLabCodec.TryGetUInt(el, "policyVersion", out var policyVersion) || policyVersion < 1) return false;
        if (!el.TryGetProperty("requiredClaims", out var claimsEl) || claimsEl.ValueKind != JsonValueKind.Array) return false;
        var claims = new List<string>();
        foreach (var c in claimsEl.EnumerateArray())
        {
            var text = c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            if (text is null) return false;
            claims.Add(text);
        }
        if (!claims.SequenceEqual(StrictLabCodec.LabRequiredClaims)) return false;
        if (!el.TryGetProperty("allowed", out var allowedEl) || allowedEl.ValueKind != JsonValueKind.Array) return false;
        var allowed = new List<StrictLabSelection>();
        foreach (var item in allowedEl.EnumerateArray())
        {
            if (!TryReadLabSelection(item, out var selection)) return false;
            allowed.Add(selection!);
        }
        if (allowed.Count != 1 || allowed[0].QualificationId != qualificationId) return false;
        floor = new StrictLabFloor(scope!, policyId!, limitsId!, trustSetId!, qualificationId!, policyVersion, claims, allowed);
        return true;
    }

    // ---------------- Qualification / enrollment record (lab) ----------------
    public static byte[] QualificationJcs(StrictLabQualification q) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("id", q.Id);
        w.WritePropertyName("scope"); WriteScope(w, q.Scope);
        w.WriteString("scriptDigest", q.ScriptDigest);
        w.WriteString("trustSetId", q.TrustSetId);
        w.WriteNumber("v", q.V);
        w.WriteEndObject();
    });

    public static string QualificationDigest(StrictLabQualification q) =>
        StrictLabCodec.Commitment("ohpp.pc1.record.qualification", QualificationJcs(q));

    public static string ScriptDigest(byte[] sealedScriptBytes) =>
        StrictLabCodec.Commitment("ohpp.lab.1.script", sealedScriptBytes);

    public static byte[] EnrollmentRecordJcs(StrictLabEnrollmentRecord r) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteNumber("admissionOrder", r.AdmissionOrder);
        w.WritePropertyName("admitted"); WriteClock(w, r.Admitted);
        w.WriteString("clockKeyId", r.ClockKeyId);
        w.WritePropertyName("enrollment"); WriteEnrollmentRef(w, r.Enrollment);
        w.WriteString("id", r.Id);
        w.WriteString("paymentPoint", r.PaymentPoint);
        w.WritePropertyName("qualification"); WriteTypedRef(w, r.Qualification);
        w.WritePropertyName("scope"); WriteScope(w, r.Scope);
        w.WritePropertyName("selection"); WriteSelectionObject(w, r.Selection);
        w.WriteNumber("v", r.V);
        w.WriteEndObject();
    });

    public static string EnrollmentRecordDigest(StrictLabEnrollmentRecord r) =>
        StrictLabCodec.Commitment("ohpp.pc1.record.enrollment", EnrollmentRecordJcs(r));

    public static string KeyRefFromPaymentPoint(string paymentPointB64Url)
    {
        var point = StrictLabCodec.DecodeB64(paymentPointB64Url);
        if (point is null) return "";
        return StrictLabCodec.Commitment("ohpp.pc1.payment-point", point);
    }

    // ---------------- Capabilities ----------------
    public sealed record CapabilitiesParsed(StrictLabScope Scope, string DiscoveryNonce, long IssuedAt, long ExpiresAt, IReadOnlyList<StrictLabOffer> Offers);

    public static bool TryParseCapabilitiesPayload(byte[] payloadBytes, out CapabilitiesParsed? parsed)
    {
        parsed = null;
        var canonical = StrictLabCodec.Canonicalize(payloadBytes);
        if (canonical is null || !canonical.AsSpan().SequenceEqual(payloadBytes)) return false;
        using var doc = JsonDocument.Parse(payloadBytes);
        var el = doc.RootElement;
        if (!StrictLabCodec.ExactKeys(el, "discoveryNonce", "expiresAt", "issuedAt", "offers", "scope", "v")) return false;
        if (!StrictLabCodec.TryGetUInt(el, "v", out var v) || v != 1) return false;
        if (!el.TryGetProperty("scope", out var scopeEl) || !TryReadScope(scopeEl, out var scope)) return false;
        var nonce = StrictLabCodec.GetString(el, "discoveryNonce");
        if (!StrictLabCodec.IsNonce(nonce ?? "")) return false;
        if (!StrictLabCodec.TryGetUInt(el, "issuedAt", out var issuedAt)
            || !StrictLabCodec.TryGetUInt(el, "expiresAt", out var expiresAt)
            || expiresAt <= issuedAt) return false;
        if (!el.TryGetProperty("offers", out var offersEl) || offersEl.ValueKind != JsonValueKind.Array) return false;
        var offers = new List<StrictLabOffer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var offerEl in offersEl.EnumerateArray())
        {
            if (!StrictLabCodec.ExactKeys(offerEl, "enrollment", "selection")) return false;
            if (!offerEl.TryGetProperty("selection", out var selEl) || !TryReadLabSelection(selEl, out var selection)) return false;
            if (!offerEl.TryGetProperty("enrollment", out var enrEl) || !TryReadEnrollmentRef(enrEl, out var enrollment)) return false;
            var offerJcs = StrictLabCodec.Jcs(offerEl);
            if (!seen.Add(Convert.ToHexString(offerJcs))) return false; // duplicate offer
            offers.Add(new StrictLabOffer(selection!, enrollment!));
        }
        parsed = new CapabilitiesParsed(scope!, nonce!, issuedAt, expiresAt, offers);
        return true;
    }

    /// <summary>Canonical offer ordering: ascending ASCII JCS bytes, unique.</summary>
    public static bool IsCanonicalOfferOrder(IReadOnlyList<StrictLabOffer> offers)
    {
        var jcsList = offers.Select(o => WriteJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("enrollment"); WriteEnrollmentRef(w, o.Enrollment);
            w.WritePropertyName("selection"); WriteSelectionObject(w, o.Selection);
            w.WriteEndObject();
        })).ToList();
        for (var i = 1; i < jcsList.Count; i++)
            if (CompareBytes(jcsList[i - 1], jcsList[i]) >= 0) return false;
        return true;
    }

    private static int CompareBytes(byte[] a, byte[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
            if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
        return a.Length.CompareTo(b.Length);
    }

    // ---------------- Provider status payload ----------------
    public sealed record ProviderStatusParsed(string AuthorityId, string Kind, string ResourceId, long Sequence, string State, StrictLabScope Scope, StrictLabClock Observed, long EffectiveAt, long ValidUntil);

    public static bool TryParseProviderStatusPayload(byte[] payloadBytes, out ProviderStatusParsed? parsed)
    {
        parsed = null;
        var canonical = StrictLabCodec.Canonicalize(payloadBytes);
        if (canonical is null || !canonical.AsSpan().SequenceEqual(payloadBytes)) return false;
        using var doc = JsonDocument.Parse(payloadBytes);
        var el = doc.RootElement;
        if (!StrictLabCodec.ExactKeys(el, "authorityId", "effectiveAt", "kind", "observed", "resourceId", "scope", "sequence", "state", "v", "validUntil")) return false;
        if (!StrictLabCodec.TryGetUInt(el, "v", out var v) || v != 1) return false;
        var authorityId = StrictLabCodec.GetString(el, "authorityId");
        var kind = StrictLabCodec.GetString(el, "kind");
        var resourceId = StrictLabCodec.GetString(el, "resourceId");
        var state = StrictLabCodec.GetString(el, "state");
        if (!StrictLabCodec.IsId(authorityId) || !StrictLabCodec.IsId(kind) || !StrictLabCodec.IsId(resourceId)
            || state is not ("active" or "suspended" or "retired" or "revoked")) return false;
        if (!el.TryGetProperty("scope", out var scopeEl) || !TryReadScope(scopeEl, out var scope)) return false;
        if (!el.TryGetProperty("observed", out var observedEl) || !TryReadClock(observedEl, out var observed)) return false;
        if (!StrictLabCodec.TryGetUInt(el, "sequence", out var sequence) || sequence < 1) return false;
        if (!StrictLabCodec.TryGetUInt(el, "effectiveAt", out var effectiveAt)
            || !StrictLabCodec.TryGetUInt(el, "validUntil", out var validUntil)) return false;
        parsed = new ProviderStatusParsed(authorityId!, kind!, resourceId!, sequence, state!, scope!, observed!, effectiveAt, validUntil);
        return true;
    }

    public static byte[] StatusImportJcs(StrictLabStatusImport import) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("authorityId", import.AuthorityId);
        w.WritePropertyName("clock"); WriteClock(w, import.Clock);
        w.WriteString("id", import.Id);
        w.WriteString("observationDigest", import.ObservationDigest);
        w.WriteNumber("order", import.Order);
        w.WriteString("resourceId", import.ResourceId);
        w.WritePropertyName("scope"); WriteScope(w, import.Scope);
        w.WriteNumber("sequence", import.Sequence);
        w.WriteNumber("v", 1);
        w.WriteEndObject();
    });

    public static string StatusImportDigest(StrictLabStatusImport import) =>
        StrictLabCodec.Commitment("ohpp.pc1.record.status-import", StatusImportJcs(import));

    // ---------------- Intent / attempt ----------------
    public static byte[] AttemptJcs(StrictLabScope scope, StrictLabSelection selection, StrictLabEnrollmentRef enrollment,
        string operationId, string requestId, long revision, string challenge, long issuedAt, long expiresAt) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("challenge", challenge);
        w.WritePropertyName("enrollment"); WriteEnrollmentRef(w, enrollment);
        w.WriteNumber("expiresAt", expiresAt);
        w.WriteNumber("issuedAt", issuedAt);
        w.WriteString("operationId", operationId);
        w.WriteString("requestId", requestId);
        w.WriteNumber("revision", revision);
        w.WritePropertyName("scope"); WriteScope(w, scope);
        w.WritePropertyName("selection"); WriteSelectionObject(w, selection);
        w.WriteEndObject();
    });

    public static byte[] IntentPayloadJcs(byte[] attemptJcs, StrictLabTerms terms, string capabilitiesDigest, string floorDigest) => WriteJson(w =>
    {
        w.WriteStartObject();
        // attempt is embedded as parsed canonical object (already JCS);
        // write raw to preserve exact bytes.
        w.WritePropertyName("attempt");
        w.WriteRawValue(attemptJcs);
        w.WriteString("capabilitiesDigest", capabilitiesDigest);
        w.WriteString("floorDigest", floorDigest);
        w.WritePropertyName("terms"); WriteTerms(w, terms);
        w.WriteNumber("v", 1);
        w.WriteEndObject();
    });

    internal static byte[] WriteJson(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        body(w);
        w.Flush();
        return ms.ToArray();
    }
}
