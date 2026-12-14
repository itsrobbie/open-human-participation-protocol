namespace Bank.Domain.StrictLab;

/// <summary>Closed v5 Scope (common field table). Immutable value object;
/// equality is exact member equality, never a flattened key string.</summary>
public sealed record StrictLabScope(
    string Environment,
    string BankId,
    string ResolverId,
    string TenantId,
    string SubjectId,
    string RegistrationId,
    string BankOrigin,
    string ResolverOrigin);

/// <summary>Closed v5 Terms. Minor units only; no floating point anywhere.</summary>
public sealed record StrictLabTerms(
    string RequesterLabel,
    string BeneficiaryLabel,
    string SourceId,
    string DestinationId,
    string Reference,
    long DestinationRevision,
    string Action,
    string Execution,
    string Currency,
    long Amount,
    long Fee,
    long Total);

/// <summary>Closed v5 Selection. The lab descriptor owns the literals:
/// profile lab-bank-transfer, evidenceClass scripted-choice, suite
/// jcs-es256-1, decisionBinding lab-jws-1, method ohpp.lab-staged-choice,
/// all versions 1, options exactly {qualificationId}.</summary>
public sealed record StrictLabSelection(
    string Profile,
    string EvidenceClass,
    string Suite,
    string DecisionBinding,
    string Method,
    long ProfileVersion,
    long TermsVersion,
    long TemplateVersion,
    long MethodVersion,
    string QualificationId);

/// <summary>v5 EnrollmentRef: credentialId, positive epoch, keyRef D32.</summary>
public sealed record StrictLabEnrollmentRef(string CredentialId, long Epoch, string KeyRef);

/// <summary>v5 Clock interval {sourceId, lo, hi} in milliseconds.</summary>
public sealed record StrictLabClock(string SourceId, long LoMs, long HiMs);

/// <summary>One offer inside Capabilities: selection plus enrollment.</summary>
public sealed record StrictLabOffer(StrictLabSelection Selection, StrictLabEnrollmentRef Enrollment);

/// <summary>Bank-owned Limits record (v5): GBP 1234 ceilings, zero fee.</summary>
public sealed record StrictLabLimits(
    string Id,
    long MaxAmount,
    long MaxTotal,
    string Currency,
    long Fee);

/// <summary>Bank-owned Floor: scope, policy/limits/trust/qualification ids,
/// policyVersion, ordered required claims and exactly one allowed Selection.
 /// The floor digest is C("ohpp.pc1.floor", JCS(floor)).</summary>
public sealed record StrictLabFloor(
    StrictLabScope Scope,
    string PolicyId,
    string LimitsId,
    string TrustSetId,
    string QualificationId,
    long PolicyVersion,
    IReadOnlyList<string> RequiredClaims,
    IReadOnlyList<StrictLabSelection> Allowed);

/// <summary>Lab qualification record (corrected contract section 3):
/// exact JCS {v,id,scope,scriptDigest,trustSetId}; scriptDigest is
/// C("ohpp.lab.1.script", exact sealed script bytes).</summary>
public sealed record StrictLabQualification(
    long V,
    string Id,
    StrictLabScope Scope,
    string ScriptDigest,
    string TrustSetId);

/// <summary>Lab enrollment record (corrected contract section 3): exact JCS
/// {v,id,scope,selection,enrollment,paymentPoint,clockKeyId,qualification,
/// admitted,admissionOrder}. Typed refs use {id,digest} under the
/// qualification/enrollment tags.</summary>
public sealed record StrictLabEnrollmentRecord(
    long V,
    string Id,
    StrictLabScope Scope,
    StrictLabSelection Selection,
    StrictLabEnrollmentRef Enrollment,
    string PaymentPoint,
    string ClockKeyId,
    TypedRef Qualification,
    StrictLabClock Admitted,
    long AdmissionOrder);

/// <summary>Ref(X) = exactly {id, digest}; digest is
/// C("ohpp.pc1.record." + tag, JCS(record)).</summary>
public sealed record TypedRef(string Id, string Digest);

/// <summary>Scoped purpose grant as independently held history (never read
/// from a request body). Windows are ms; fixed validity is [Lo,Hi).</summary>
public sealed record StrictLabGrant(
    string Purpose,
    string Issuer,
    string Kid,
    StrictLabScope Scope,
    string ResourceId,
    long OriginalLoMs,
    long OriginalHiMs,
    long CurrentLoMs,
    long CurrentHiMs,
    long Order);

/// <summary>Ordered status observation held by the Bank or imported from
/// the provider. State strings: active/suspended/retired/revoked.</summary>
public sealed record StrictLabStatusObservation(
    string AuthorityId,
    string Kind,
    string ResourceId,
    long Sequence,
    string State,
    long EffectiveAtMs,
    long ValidUntilMs,
    StrictLabScope Scope,
    StrictLabClock Observed,
    long SourceOrder);

/// <summary>Typed first-import wrapper over an independently signed
/// provider observation: {v,id,scope,authorityId,resourceId,sequence,
/// observationDigest,clock,order}. observationDigest is
/// C("ohpp.pc1.provider-status", original provider token bytes).</summary>
public sealed record StrictLabStatusImport(
    string Id,
    StrictLabScope Scope,
    string AuthorityId,
    string ResourceId,
    long Sequence,
    string ObservationDigest,
    StrictLabClock Clock,
    long Order);

/// <summary>One independently signed provider observation original.</summary>
public sealed record StrictLabProviderOriginal(
    string AuthorityId,
    string Kind,
    string ResourceId,
    long Sequence,
    string State,
    string SignedOriginal,
    StrictLabClock Observed,
    long EffectiveAtMs,
    long ValidUntilMs,
    StrictLabScope Scope);

/// <summary>Authenticated originator from trusted caller context only.
/// Namespace is the authenticated originator namespace that binds dedupe.</summary>
public sealed record StrictLabOriginator(string Namespace, string Principal, StrictLabScope Scope);

/// <summary>Fence/tick supplied by the transaction host after acquisition.
/// The custody participant owns no clock, generation or commit path.</summary>
public sealed record StrictLabFence(long TickMs, long Order, long Generation, string ClockSourceId);

/// <summary>Complete held Bank configuration/authority snapshot, read
/// through the host transaction after fence acquisition. A missing or
/// inconsistent member holds; there is no default and no caller echo.</summary>
public sealed record StrictLabHeldSnapshot(
    StrictLabScope Scope,
    string Environment,
    string MandateId,
    long MandateRevision,
    long MandateLimitMinor,
    StrictLabTerms InstructionTerms,
    long CurrentDestinationRevision,
    long AvailableMinor,
    StrictLabLimits Limits,
    StrictLabFloor Floor,
    StrictLabQualification Qualification,
    string QualificationRefDigest,
    byte[] SealedScriptBytes,
    StrictLabEnrollmentRecord EnrollmentRecord,
    string EnrollmentRecordRefDigest,
    StrictLabSelection ExpectedSelection,
    string CapabilityKid,
    string CapabilityPointB64Url,
    string ResolverPrincipalKid,
    string IntentKid,
    string IntentPointB64Url,
    StrictLabGrant IntentGrant,
    IReadOnlyList<StrictLabGrant> Grants,
    IReadOnlyList<StrictLabStatusObservation> BankStatuses,
    IReadOnlyList<StrictLabStatusObservation> ProviderObservations,
    IReadOnlyList<StrictLabStatusImport> ProviderImports,
    StrictLabProviderOriginal? ProviderOriginal,
    string ProviderStatusKid,
    string ProviderPointB64Url,
    string TrustSetId,
    string TrustDescriptor,
    string ExpectedDiscoveryNonce,
    string ExpectedOperationId,
    string ExpectedRequestId,
    string ExpectedChallenge,
    StrictLabClock EnrollmentStartClock,
    StrictLabClock EnrollmentFinishClock,
    byte[] PolicyRecordJcs,
    byte[] TrustRecordJcs,
    string ExpectedFirstImportId,
    long ExpectedFirstImportOrder,
    string ExpectedFirstImportDigest);

/// <summary>Durable initiation row written once at T+4. Key is the full
/// scoped namespace (environment, bankId, tenantId, subjectId, requestId,
/// originator namespace, initiationId); floor/policy/trust/qualification
/// and instruction terms are pinned by exact bytes + typed refs.</summary>
public sealed record StrictLabInitiationRecord(
    string Environment,
    string BankId,
    string TenantId,
    string SubjectId,
    string RequestId,
    string OriginatorNamespace,
    string InitiationId,
    string MandateId,
    string InitiationDigest,
    byte[] CanonicalInitiationBytes,
    string OperationId,
    string EffectDedupeId,
    long Revision,
    string FloorDigest,
    byte[] FloorCanonicalBytes,
    string ExpectedDiscoveryNonce,
    string PolicyRefId,
    string PolicyRefDigest,
    string TrustRefId,
    string TrustRefDigest,
    string QualificationRefId,
    string QualificationRefDigest,
    byte[] InstructionTermsJcs,
    long TickMs,
    long Order);

/// <summary>Durable selection row written at T+6.</summary>
public sealed record StrictLabSelectionRecord(
    string OperationId,
    string CapabilitiesDigest,
    byte[] CapabilitiesOriginalBytes,
    TypedRef SelectedSelection,
    TypedRef SelectedEnrollment,
    string AuthorityRef,
    string SourceClockSourceId,
    long SourceOrder,
    long TickMs,
    long Order);

/// <summary>Minted-expectation marker: written with Selection, flagged
/// minted in the same commit as the Intent. minted=true with no intent
/// row means committed custody is missing - hold, never re-mint.</summary>
public sealed record StrictLabExpectedIntent(
    string OperationId,
    string RequestId,
    string Challenge,
    bool Minted,
    string? IssuedIntentDigest = null,
    string? CapabilitiesDigest = null,
    string? FloorDigest = null,
    string? IntentGrantRef = null);

/// <summary>Durable Intent row committed atomically at T+8. The token is
/// released to the caller only after confirmed commit.</summary>
public sealed record StrictLabIntentRecord(
    string OperationId,
    long Revision,
    string RequestId,
    string Challenge,
    string IntentToken,
    string IntentDigest,
    string CapabilitiesDigest,
    string FloorDigest,
    long TickMs,
    long Order,
    long IntentExpiresAtMs,
    string IntentKid,
    string IntentGrantRef);
