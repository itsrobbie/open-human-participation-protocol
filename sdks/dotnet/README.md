# OHPP .NET SDKs

Use these .NET 8 projects from the checkout. Start with the [Requester guide](../../docs/06-getting-started/02-integrate-requester.md) for the complete exchange.

| Project | Purpose |
| --- | --- |
| [OHPP.Protocol](src/OHPP.Protocol/) | Shared messages, serialization and validation |
| [OHPP.Sdk](src/OHPP.Sdk/) | Requester operations and verification |
| [OHPP.Sdk.Server](src/OHPP.Sdk.Server/) | Resolver endpoints |
| [OHPP.Protocol.StrictCrypto](src/OHPP.Protocol.StrictCrypto/) | Separate cryptography for the opt-in strict implementation |

For a direct response that requires device proof, use `VerifyDirectDeviceAttestationAsync` with the expected request ID. For a request-bound direct-only policy without a device requirement, use `VerifyDirectAttestationAsync` with the expected request ID: it accepts a verified signed `direct` result, rejects automated, delegated, mismatched or blank-ID results, and still verifies any supplied device proof. Keep the original request and policy alongside the result.

[Upgrade readers before writers](../../docs/04-specification/01-message-schemas.md#upgrade-automated-results). Keep the compatible reader on rollback once new results exist. Older .NET readers cannot parse `auto-approved`.

New automated results use `ResolutionMethod.AutoApproved` (`auto-approved`). Historical `autoApproved` results now read as `ResolutionMethod.LegacyAutoApproved` to preserve their signed spelling. Treat both as automated. For a direct-only action, require `ResolutionMethod.Direct` and the necessary evidence.

## OHPP.Sdk (Requester)

For any application that wants to request human participation before completing an action.

### Installation

Reference `OHPP.Sdk` in your project. Register in DI:

```csharp
builder.Services.AddOhppRequester(options =>
{
    options.AppId = "your-app.example.com";
    options.AppName = "Your Application";
    options.CallbackPath = "/ohpp/callback";
    options.BaseUrl = "https://your-app.example.com";
});
```

Provide an `IRegistrationStore` and map the callback route to `CallbackHandler`. See the [Insurance service wiring](../../demo/mock-apps/dotnet/insurance-claims/src/InsuranceClaims.Presentation/Program.cs) and the [registration checks your application owns](../../docs/06-getting-started/02-integrate-requester.md#step-3-accept-registration-callbacks).

### Usage

This example shows one status read for an operation that requires a direct device signature. Use `OHPP.Protocol` and `OHPP.Sdk` in an async method. Supply the registered user ID, Resolver URL and access token from your store. Save the original request before sending it.

```csharp
var request = new ParticipationRequestBuilder()
    .ForUser(userId)
    .FromApp("your-app.example.com")
    .WithSummary("When would you like to collect your order?")
    .OfType(RequestType.Select)
    .AddOption("now", "As soon as possible")
    .AddOption("later", "Choose a later time")
    .ExpiresIn(TimeSpan.FromMinutes(5))
    .Build();

var result = await requesterClient.SendRequestAsync(request, resolverUrl, accessToken);
if (!result.Success || result.RequestId != request.Id) return;

var status = await requesterClient.GetStatusAsync(request.Id, resolverUrl, accessToken);
if (!status.Success || status.Status != RequestStatus.Resolved ||
    status.Attestation is not { } envelope) return;

var proof = await requesterClient.VerifyDirectDeviceAttestationAsync(
    envelope, request.Id, resolverUrl);
if (!proof.Valid) return;

var decision = envelope.InnerAttestation.Decision;
```

If pending, schedule another status read for the same ID up to expiry. Send the request only once. Before acting, check the signed choice against the original options, the expiry and your own policy.

`GetStatusAsync` retrieves the envelope. For policies that permit all supported methods, call `VerifyRequestAttestationAsync(envelope, request.Id, resolverUrl)` before reading the signed answer. For direct responses use `VerifyDirectAttestationAsync` or the device check above. Check the signed version against the submitted version. [Compare the results across SDKs](../../docs/04-specification/06-conformance.md).

### Local evidence API (in-process only)

`OHPP.Sdk` also ships a synchronous, local evidence API. It is not wired into `SendRequestAsync`, status polling, or `VerifyAttestationAsync`, and a legacy resolution supplies zero evidence claims to it. There is no HTTP transport, default verifier, or plugin loader behind it: you supply the method catalog and the trust inputs yourself, in trusted local code.

Declare the floor before discovery, select one method from offers you have already authenticated, then verify the original evidence bytes against the pinned selection:

```csharp
using OHPP.Protocol.Models;
using OHPP.Sdk;

// 1. Declare the floor: one policy, one profile, ordered allowed methods, required claims.
var requirement = new EvidenceRequirement(
    new EvidenceId("policy-main", 2),
    new EvidenceId("review-profile", 1),
    new[] { new EvidenceId("review-method", 2), new EvidenceId("review-method", 1) },
    new[] { "human-present", "action-reviewed" });

// 2. Pin the attempt. The expected context is exact bytes your profile defines;
//    it should bind the action snapshot, requester, intended recipient or scope,
//    your policy and floor, the fresh attempt, and its expiry.
var expectedContext = BuildExpectedContext(requirement, request, attemptId, expiresAt);

// 3. Select. Offers are descriptors you have already authenticated for issuer,
//    recipient/scope, freshness, and required options. Registrations are your
//    local catalog: exact descriptor, the claims that verifier may establish,
//    and the verifier delegate itself. Policy order decides; offer order and
//    higher versions confer no priority. Null means no eligible match.
var selection = ParticipationEvidence.SelectMethod(
    requirement,
    expectedContext,
    authenticatedOffers,
    new[] { new EvidenceMethodRegistration(descriptor, supportedClaims, verifier) });

if (selection is null)
{
    // No compatible method. The strict evidence branch is unavailable:
    // record why selection failed under your own policy and return.
    // Do not act on the action without evidence.
    return;
}

// 4. Verify the original bytes you actually received. Pass the submitted
//    descriptor exactly as received (or null when you received no evidence);
//    never substitute selection.Descriptor, which would hide a mismatch.
//    Null is Missing, malformed bytes are Invalid, and a different
//    profile/method/version than the pinned selection is Unsupported.
//    Only the pinned verifier runs.
var verdict = ParticipationEvidence.Verify(
    selection,
    submittedEvidence is null
        ? null
        : new EvidenceSubmission(submittedEvidence.Descriptor, submittedEvidence.OriginalBytes),
    DateTimeOffset.UtcNow);

// 5. Read the projection. Only RequirementsMet satisfies the evidence
//    prerequisite. VerifiedClaims carry Id, Source, and Limits for each
//    claim the method actually established; UnverifiedRequiredClaims is
//    always the floor minus the verified IDs. The verdict carries no
//    selected option and no business allowance: your application still
//    makes its own decision and checks current authority before acting.
foreach (var claim in verdict.VerifiedClaims)
{
    Log($"verified {claim.Id} from {claim.Source}: {claim.Limits}");
}
if (verdict.Status != EvidenceVerificationStatus.RequirementsMet)
{
    Log($"unverified: {string.Join(", ", verdict.UnverifiedRequiredClaims)}");
    return;
}
```

A verifier you register receives the exact selected descriptor, the pinned expected context, and the original evidence as read-only spans, plus the reference time you supply. It owns strict parsing of the original bytes and returns an `EvidenceMethodReport` of `Checked` with claims, `Invalid`, `Unsupported`, or `Indeterminate` when trusted context is unavailable. The SDK performs no method cryptography and never treats a reserialised DTO as signing input. SDK limits are 64 entries per policy, offer, registration, or claim collection, 64 KiB of expected context, 384 KiB of opaque evidence, and 256 characters per provenance or limits field. The SDK checks input byte lengths before copying or invoking the verifier and validates the claims it receives before returning them.

The baseline transport is unchanged by this API. `SendRequestAsync` still POSTs the same `payload` wrapper with version `1.0` and no evidence members, and there is no evidence submission overload on `IOhppRequesterClient`. End-to-end strict transport and evidence method contracts remain future work; see the proposals document linked from the specification.

### Key classes
- `IOhppRequesterClient` — send requests, poll status, cancel, verify attestations
- `ParticipationRequestBuilder` — fluent builder for protocol-compliant requests
- `ParticipationEvidence` — select one compatible evidence method and verify original evidence against it (local, in-process; see below)
- `EvidenceVerificationResult` — typed outcome with verified and unverified required claims; no public constructor
- `ChallengeGenerator` — create registration challenge URIs (`ohpp://register?challenge=...`)
- `CallbackHandler` — handle inbound registration callbacks
- `EndpointDiscovery` — cached Resolver metadata lookup

## OHPP.Sdk.Server (Resolver)

For anyone building their own OHPP Participation Service (Resolver).

### Installation

Reference `OHPP.Sdk.Server`. Register in DI:

```csharp
builder.Services.AddOhppResolver<MyResolverServices, MyAuthAccessor>(options =>
{
    options.BaseUrl = "https://resolver.example.com";
    options.Name = "My Resolver";
});

app.UseOhppResolver();
```

### What you implement

| Interface | Purpose |
|-----------|---------|
| `IOhppResolverServices` | Your business logic — store requests, manage keys, return status |
| `IOhppAuthContextAccessor` | Bridge your auth middleware to the SDK's auth model |

The SDK handles: routing, payload validation, serialisation, metadata serving, JWKS format.

## OHPP.Protocol (Shared)

Used by both SDKs. Contains:
- Protocol DTOs (`ParticipationRequest`, `AttestationEnvelope`, `RegistrationChallenge`, etc.)
- Enums (`RequestType`, `RequestStatus`, `ResolutionMethod`, `SignatureAlgorithm`)
- Constants (max lengths, well-known paths, token prefixes)
- `OhppJsonSerialiser` — canonical JSON serialisation for signing
- `ParticipationRequestValidator` — schema validation

## Tests

Run the SDK unit tests through the repository Makefile:

```bash
make test-unit-sdk
```

That gate builds and runs the Protocol, Sdk, and Sdk.Server unit test projects. Counts change as tests are added, so this README does not pin a fixed total.
