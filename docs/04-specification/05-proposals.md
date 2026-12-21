# Proposals

Forward-looking additions under discussion. Nothing here is part of OHPP 1.0. Each proposal states its intended version, its compatibility impact, and a reference implementation path so it can be evaluated before it becomes normative.

---

## Resolution webhook (resolver to requester)

**Status:** proposed for 1.1. Optional, backward compatible (MINOR change).

### The gap

After a human answers a participation request, the request reaches a terminal state (`resolved`, `expired`, or `cancelled`) on the Resolver. Today the only way a Requester learns this is by **polling** `participate_status`. See [Ceremonies: polling and status](02-ceremonies.md#polling-and-status).

The protocol already has a resolver-to-requester push for exactly one event: **registration** (`registrationCallback`). There is no equivalent for **resolution**. That asymmetry is the gap: registration is event-driven, but resolution is poll-only.

Polling is fine as a baseline, but it has real costs:

- **Latency.** The Requester learns the outcome no sooner than its next poll. For an interactive experience this is visible lag.
- **Missed-while-away.** A Requester that is not actively polling at the moment of resolution (for example, because the relevant screen is closed, or the process was idle) does not find out until something else happens to poll. In practice this shows up as work that silently stalls.
- **Waste.** Every Requester polling every pending request is a lot of empty round-trips for events that are, individually, rare.

This surfaced concretely in the demo pizza app's multi-step ordering flow. Each step is an independent participation request; the app must send step N+1 only after step N resolves. With poll-only delivery, the flow only advanced while the user sat on the ordering screen (the only thing polling), so answering a step on the phone and navigating away froze the flow. See the reference alternative below.

### The proposal

Generalise the registration-callback pattern to resolution.

1. A Requester MAY publish an optional `resolutionCallback` relative path in its [`RequesterAppMetadata.endpoints`](01-message-schemas.md#requesterappmetadata). This is discovered by the Resolver at registration, exactly like `registrationCallback` - neither party needs build-time knowledge of the other; the link is a URL derived from published metadata plus the `appId` the Resolver already stores on every request.
2. When a request reaches a terminal state, the Resolver POSTs a small, signed [`ResolutionNotification`](01-message-schemas.md#resolutionnotification-proposed) to `https://{appId}{resolutionCallback}`.
3. On receipt, the Requester reads the outcome over its authenticated channel (`GET participate_status` / the attestation) and verifies the attestation against the JWKS - the same steps it does when polling.

```
Requester                              Resolver
    │  (request already PENDING)          │
    │                             human answers on device
    │                                     │  request -> RESOLVED
    │<── POST ResolutionNotification ─────│   (doorbell: requestId + status,
    │     (signed; no attestation)        │    NOT the attestation)
    │── GET participate_status ──────────>│
    │<── attestation ─────────────────────│
    │── verify signature (JWKS) ──────────│
```

### Design principles

- **Doorbell, not payload.** The notification carries only `requestId`, `status`, and optionally `transactionId`. It never carries the decision or attestation. The Requester always fetches and verifies the attestation over its authenticated channel, so the security model is identical to polling. A forged, replayed, or tampered notification can at most cause a redundant status fetch; it can never fabricate an outcome.
- **Signed.** The notification is signed with the Resolver's JWKS key, and includes the `registrationId`, so a Requester can reject bogus calls cheaply before doing any work.
- **Complements polling; never replaces it.** Webhooks get lost. Delivery is best-effort: the Resolver retries with backoff, and the Requester keeps polling (or a periodic reconcile) as a backstop. A dropped notification self-heals on the next poll.
- **Idempotent by contract.** The same `requestId` may be delivered more than once, and may arrive after the Requester already learned the outcome by polling. Handlers must treat repeat deliveries as no-ops.
- **No lifecycle or sequencing change.** Each request stays independent. This proposal does not introduce multi-step, sequential, or conversational requests; any "flow" remains application-level orchestration layered on single request/attestation exchanges. The webhook only shortens the time between "human answered" and "Requester knows."

### Security considerations

- The callback endpoint is an unauthenticated inbound POST from the public internet. Treat every field as untrusted. The signature check plus the mandatory re-fetch-and-verify are what make it safe to act on.
- Requesters should rate-limit and de-duplicate by `requestId`/`notificationId` to blunt spam and replay.
- Resolvers must only notify the Requester that owns the request, and must not include any other user's or request's data.

### Compatibility and versioning

This is a MINOR change per [Versioning](04-versioning.md): it adds one optional metadata field and one optional message, and adds nothing required. A Resolver that does not implement it, or a Requester that does not publish `resolutionCallback`, behaves exactly as 1.0 (poll-only). Older clients ignore what they do not recognise.

### Reference alternative (available today, app-level)

Until/unless this is adopted, a Requester can achieve device-driven behaviour purely on its own side, within the current protocol, by running its own poll-and-advance loop server-side rather than depending on a user-facing screen to poll. The demo pizza app does this: a background sequencer periodically polls each in-progress flow's current step and, on resolution, sends the next request. This is the "Option A" pattern - fully spec-compliant (the Requester simply polls, as the protocol intends) and it does not require any resolver change.

Even if the resolution webhook is adopted, this app-side reconcile remains valuable as the backstop that covers missed notifications. The two compose: the webhook removes latency in the common case; the periodic reconcile guarantees eventual consistency when a notification is dropped.

---

## Evidence requirements and strict transport (future work)

**Status:** future work. Not part of OHPP 1.0, and not part of the baseline transport. Strict transport and evidence method contracts still need design and review before any peer can require them.

### Why baseline ignore-unknown is not enough

Baseline behaviour ignores unknown fields when ignoring them preserves the signed interpretation and permission. That rule cannot carry a requirement. A field an old peer is allowed to ignore cannot make that peer require evidence, and a new 1.x field, an ignorable header, or a version bump alone has the same problem on a path where unknown fields are dropped and the request is projected again before handling.

A requirement the sender depends on needs a boundary an old peer demonstrably cannot complete: explicit negotiation, separate routing, or mandatory refusal on unknown critical fields. Until that boundary exists, an evidence requirement stated over the baseline transport is a statement the receiving peer may never enforce.

### Capability and policy admission

Under this future work, a Requester states its floor before discovery completes: a policy ID with a version, one profile ID with a version, an ordered list of allowed method IDs with versions, and a nonempty set of required claim IDs. A peer offer counts only after the caller has authenticated it and checked issuer, intended recipient or scope, freshness, and required options under that policy. An offer alone installs no verifier and contributes no verified claim.

Selection is exact. Profile, method, and version must match exactly, in policy order, with the first eligible entry winning. Peer ordering and higher versions confer no priority, and matching never guesses version compatibility. One selected method must cover the whole floor through a locally configured verifier. If no entry qualifies, there is no selection. Selection establishes compatibility only; it proves nothing about the evidence itself.

### Binding

The caller holds exact expected-context bytes defined by the selected profile, with the same meaning for every method the profile permits. The context binds the action snapshot, requester and intended recipient or scope, the caller's policy and floor, a fresh attempt, and expiry. A method checks its authenticated selection, the reviewed action, and the actual decision against that context, using original bytes rather than a reserialised DTO as signing input. The same context meaning across methods is what lets a replacement method be challenged and reviewed at the same or a stronger floor, instead of quietly lowering it.

### Verdict semantics

A method verifier reports one outcome per attempt: `Checked` with source-specific claims, `Invalid`, `Unsupported`, or `Indeterminate` when trusted context is unavailable. From that report the Requester derives a verdict:

- `RequirementsMet` is the only outcome that satisfies the evidence prerequisite. It requires a checked report whose claim IDs cover the entire floor.
- `RequiredClaimsUnverified` means a valid checked subset was established, with provenance and limits for each claim, but part of the floor remains unverified.
- `Missing`, `Invalid`, `Unsupported`, and `Indeterminate` carry zero verified claims. A malformed or contradictory report, duplicate or undeclared claims, or claims attached to a non-checked status collapses to `Invalid` with zero claims exposed.

Unverified required claims are always the floor minus the verified IDs. A verdict supplies no selected option, no validity flag for the underlying ceremony, no business allowance, and no inference about identity, comprehension, device posture, or protected presentation. The application still makes its own decision and checks current authority before acting. Verification and acceptance remain separate checks.

### Critical fields

Optional fields can be ignored only when ignoring them preserves signed interpretation and permission. A field that carries critical semantics must be refused by a peer that does not understand it, on a boundary that peer cannot complete. That refusal, plus authenticated capability offers scoped to the caller and operation, is the admission rule this future work needs. Retro-fitting it onto a 1.x ignore-unknown path would silently drop the requirement, so strict traffic needs its own negotiated boundary.

### Current .NET state

The .NET Requester SDK ships a local, in-process slice of this design: callers declare an `EvidenceRequirement`, select a method with `ParticipationEvidence.SelectMethod`, and check original evidence with `ParticipationEvidence.Verify`, reading `VerifiedClaims` and `UnverifiedRequiredClaims` from the result. The slice has no HTTP client, transport adapter, default verifier, plugin loader, or persistence, and a legacy resolution supplies zero evidence claims to it. Related work includes [strict cryptography](https://github.com/ohpp-org/sdk-dotnet/tree/main/src/OHPP.Protocol.StrictCrypto/) and [isolated lab exercises](../06-getting-started/05-development.md#synthetic-lab). These do not establish a mandatory interoperable evidence profile. The [SDK guide](https://github.com/ohpp-org/sdk-dotnet/blob/main/README.md) shows the local calling pattern.

---

## Next

- [Message Schemas](01-message-schemas.md)
- [Ceremonies](02-ceremonies.md)
- [Security](03-security.md)
- [Versioning](04-versioning.md)
