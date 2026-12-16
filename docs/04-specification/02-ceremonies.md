# Ceremonies

The public 1.0 exchange covers registration, participation and verification. The sections on resolution notifications and federation describe proposals.

---

## Registration

Links an account at a Requester to the provider the user selects. Repeat registration when the user changes providers or replaces credentials.

### Sequence

```text
Requester                 Client                     Resolver
    |                         |                          |
    |  1. Generate challenge  |                          |
    |--- 2. Present link ---->|                          |
    |                         |--- 3. Pass challenge --->|
    |<----------- 4. GET app-metadata -------------------|
    |<----------- 5. POST registration callback ---------|
    |  6. Save binding        |                          |
    |------------ 7. GET Resolver metadata ------------->|
```

### Step details

**Step 1** - Requester generates a RegistrationChallenge containing only: `challengeId`, `requesterAppId`, `expiresAt`, `createdAt`. No Resolver URL is needed at this point.

**Step 2** - The challenge is base64url-encoded into an `ohpp://` URI and presented as a clickable link. The OS routes it to the user's installed Client App. QR codes are an optional visual convenience encoding the same URI.

**Step 3** - The Client App receives the challenge and forwards it to its own Resolver. This is an internal call (provider-specific, not protocol-standardised).

**Step 4** - The Resolver fetches `https://{requesterAppId}/.well-known/ohpp/app-metadata` over TLS. TLS authenticates the serving origin. The Resolver checks that the returned app ID matches the challenge domain and reads the app name, icon and callback path.

**Step 5** - The Resolver constructs the callback URL as `https://{requesterAppId}{registrationCallback}` and sends a JSON POST with the RegistrationResponse fields `challengeId`, `resolverBaseUrl`, `userId`, `accessToken`, `registrationId`, `createdAt`.

**Step 6** - The Requester matches the callback to an outstanding, unexpired challenge for the initiating local account. Validate the response and record the Resolver binding for that account while consuming the challenge once. Return a 2xx response after saving the binding. Reject a callback with an unknown, expired or consumed challenge. A relink establishes a new binding. Keep any still-open requests associated with the binding under which they were created.

**Step 7** - Discover the linked Resolver's endpoints using the stored `resolverBaseUrl`.

### Error handling

| Condition | Behaviour |
|-----------|-----------|
| Challenge expired | Resolver rejects. No callback sent. |
| App-metadata unreachable | Resolver rejects registration (cannot verify Requester). |
| App-metadata `appId` doesn't match serving domain | Resolver rejects (possible spoofing). |
| Callback endpoint unreachable | Registration fails. The reference implementation preserves the previous registration. Retry policy is implementation-specific. |
| User already registered with this app | Return existing registration or error (implementer choice). |

### Security properties

- The Requester never needs to know the Resolver URL beforehand
- The Resolver verifies the Requester origin by fetching metadata over TLS
- Metadata and callback delivery stay on the Requester domain over HTTPS. Reject redirects.
- Challenge expiry limits the window for interception

---

## Discovery

Fetch `GET {resolverBaseUrl}/.well-known/ohpp/metadata` at the registered Resolver origin. An origin consists of the scheme, host and port. Use HTTPS for the public exchange. For new implementations, advertise absolute URLs on that origin or paths starting at its root. Use the discovered path and query for `participate`, `participate_status` and `keys` on the registered origin. The SDKs rebase paths from absolute endpoint URLs onto the selected origin for deployments with different hostnames. Keep credentials and key discovery on the selected Resolver origin. See [versioning](04-versioning.md) for how to use the advertised range.

## Participation

The Resolver signs the answer and its reported method. Rules and delegations depend on user authorisation and provider setup. The exchange carries the signed result and method evidence.

### Sequence

```text
Requester                                      Resolver
    |                                             |
    |--- POST discovered participate endpoint -->|
    |<-- requestId, pending ----------------------|
    |                                             |  Route to compatible client
    |                                             |  or evaluate provider policy
    |                                             |  Store signed resolution
    |--- GET discovered status URL -------------->|
    |<-- status and envelope if resolved ---------|
    |                                             |
    |  Verify against the registered Resolver's keys
```

### Step details

**Step 1** - Requester sends a ParticipationRequest (direct JSON body; see the legacy sole-`payload` wrapper in [Message schemas](01-message-schemas.md#participationrequest)) to the discovered `endpoints.participate` URL. Includes `Authorization: Bearer {accessToken}` header and top-level `validation.userId` in the body. Input constraints, when any, go in the separate top-level `inputValidation` field. The request `id` is a UUID v4 in canonical lowercase hyphenated form; that same spelling is the returned `requestId` and is used in the status/cancel URLs and the signed response.

**Step 2** - Resolver validates: Bearer token is valid, token matches the userId in the body, request schema and version are supported, request is within its validity period, app is registered for this user, rate limits not exceeded. A duplicate request `id` fails atomically without overwriting the existing request.

**Step 3** - On acceptance the Resolver returns a success response with `requestId` and `status: "pending"`. A Resolver can accept intake before a client receives the request. Check the returned `requestId` against the submitted ID and retain the original request and binding.

**Step 4** - The provider delivers the typed question to a compatible client or applies a rule or delegation the user has authorised. Client transport and configuration of rules and delegates belong to the provider. Switching Requesters requires no Requester-specific changes to a compatible client. Switching providers also requires compatible client transport.

**Step 5** - The provider collects the decision and records the method. A direct client path presents the app name, action summary, any supplied details and the typed options or input. Local authentication is provider-specific.

**Step 6** - For optional embedded device evidence, the client signs the original UTF-8 response bytes and the Resolver checks the signing key against the authenticated enrollment. See [DeviceAttestation](01-message-schemas.md#deviceattestation-optional-embedded-device-verification) for the evidence sent to the Requester. Clients on the shared demonstration transport submit `requestId`, the `attestationPayload` string and the separate `deviceSignature`. This submission is provider-specific. The reference checks the pending request and owner, typed decision, lifetime and clock skew. Its lower bound includes the stored acceptance time and it allows at most 30 seconds of device clock lead. Older decision-only client payloads on the reference path can yield Resolver-signed answers without embedded device evidence.

**Step 7** - The Resolver countersigns and stores the existing envelope (`innerAttestation`, `outerSignature`, `issuedAt`). For a new direct device answer the inner attestation carries the same `id`, `requestId`, `version`, `decision`, `method`/`endpoint`, and `issuedAt`, plus the device signature block. When embedded proof is supplied, the Resolver also stores the optional sibling `deviceAttestation`, in which it signs the device public-key snapshot taken from authenticated enrollment. The Requester then reads the envelope via status polling (Step 8); any resolution notification is only a prompt to poll.

**Step 8** - The Requester polls status and applies [verification](#verification). Use the verified signed answer only after checking the request context and applicable policy.

### Polling and status

Substitute the canonical request ID in `endpoints.participate_status`. Send `Authorization: Bearer {accessToken}` on the GET. The Resolver binds the read to the registration that owns the request. The following paths are examples.

```text
GET  {resolverBaseUrl}/questions/{requestId}/status
POST {resolverBaseUrl}/questions/{requestId}/cancel
```

| Status | Requester behaviour |
| --- | --- |
| `pending` | Keep polling while the application is willing to wait. |
| `resolved` | Require an envelope and verify it before using the signed answer. |
| `expired` | The Resolver reports that the request's expiry was reached. Apply the application's failure policy. |
| `cancelled` | Apply the application's cancellation policy. |

Unknown statuses, transport failures and malformed replies supply no usable decision. A Requester's local wait timeout supplies no information about whether the Resolver has reached a terminal state. Retry or reconcile according to application policy. A fresh request has its own unique ID.

Where cancellation is supported, POST with the same Bearer token and no request body to the status URL with only the final path segment `status` replaced by `cancel`. Preserve any earlier segments and the query. Cancellation applies to pending requests. If the request already reached a terminal state, read status to reconcile the outcome. The reference returns `{"status":"cancelled"}` on success and rejects cancellation of an already terminal request. Alternate also supports cancellation of pending requests. Both Requester SDKs derive the cancel URL from the final status segment.

### Resolution notification (proposed for 1.1)

> Status: proposed, optional, backward compatible. Not part of 1.0. See [Proposals: resolution webhook](05-proposals.md) for the full rationale and the reference application-level alternative.

Today the protocol has a resolver-to-requester callback for exactly one thing: registration (`registrationCallback`). It has no equivalent for resolution, so a Requester only learns that a human answered by polling. This proposal generalises the registration-callback pattern to resolution: a Requester MAY publish an optional `resolutionCallback` in its app-metadata, and the Resolver, on a terminal transition, POSTs a small signed [ResolutionNotification](01-message-schemas.md#resolutionnotification-proposed) to `https://{appId}{resolutionCallback}`.

```
Requester                              Resolver
    │                                     │
    │  (request already PENDING)          │
    │                             human answers on device
    │                                     │  request -> RESOLVED
    │<── POST ResolutionNotification ─────│   (doorbell: requestId + status,
    │     (signed; no attestation)        │    NOT the attestation)
    │                                     │
    │── GET participate_status ──────────>│   (Requester reads the outcome over
    │<── attestation ─────────────────────│    its authenticated channel)
    │── verify signature (JWKS) ──────────│
```

Design principles:

- **Doorbell, not payload.** The notification carries only `requestId` + `status` (+ optional `transactionId`), never the decision or attestation. The Requester still fetches and verifies the attestation exactly as in the polling flow, so a forged or replayed notification can, at worst, trigger a redundant status fetch - never a forged outcome.
- **Signed.** The notification is signed with a Resolver signing key so the Requester can reject bogus calls cheaply.
- **Complements polling, does not replace it.** Delivery is best-effort: the Resolver retries with backoff, and the Requester keeps polling (or a periodic reconcile) as a backstop so a dropped notification self-heals. Handlers must be idempotent.
- **Backward compatible.** The callback is optional. A Resolver that does not implement it, or a Requester that does not publish one, behaves exactly as 1.0 (poll-only). This qualifies as a MINOR version change (new optional field + new optional message); see [Versioning](04-versioning.md).

This does not change the request lifecycle or add a multi-step/sequential construct - each request is still independent, and any multi-step "flow" remains application-level orchestration on top of single request/attestation exchanges. The notification only reduces the latency between "human answered" and "Requester knows."

### Error handling

The reference implementation distinguishes parsing from request validation. Examples of intake responses follow.

| Condition | HTTP response |
| --- | --- |
| Malformed JSON or mixed object and wrapper | 400 Bad Request |
| Missing or invalid bearer token | 401 Unauthorized |
| User reference differs from the registration | 400 Bad Request |
| Duplicate request UUID | 409 Conflict |
| Invalid request fields or already expired | 422 Unprocessable Entity |
| Unknown or differently owned request on status read | 404 Not Found |

The reference Resolver can store a pending request before a device is enrolled. Acceptance of a request does not establish delivery.

## Verification

Any party holding an attestation can verify it independently. No live service calls are required beyond fetching the public keys (which can be cached).

### Sequence

```
Verifier                          Resolver (JWKS endpoint only)
    │                                │
    │── 1. Obtain attestation ───────│  (from Requester records, audit trail, etc.)
    │                                │
    │── 2. GET /.well-known/ohpp/metadata ──>│
    │<── endpoints.keys URL ─────────│
    │                                │
    │── 3. GET {endpoints.keys} ────>│
    │<── JWKS (public keys) ─────────│
    │                                │
    │── 4. Match keyId to kid ───────│
    │                                │
    │── 5. Verify signature ─────────│
    │      (ES256 or EdDSA)          │
    │                                │
    │── 6. Result: valid or invalid ─│
```

### What "valid" means

A valid outer (Resolver) signature proves the Resolver signed that inner attestation, and it has not been tampered with since. For a delegated result, a verified `delegatedSignature` additionally proves that the same Resolver signed the nested delegate attestation for this request. When `deviceAttestation` is present and also verifies, it additionally proves the enrolled device key signed those exact response bytes and the Resolver endorsed the enclosed device public key. See [Attestation envelope](01-message-schemas.md#attestation-envelope) for the full check sequence and the public example in [device-attestation.json](examples/device-attestation.json).

Neither result proves the identity of the human (identity verification is the provider's responsibility; `userId` is an opaque identifier on that Resolver), that the human carefully considered their decision, protected on-screen presentation, or physical presence. Resolver-to-client transport is provider-specific; changing the requester does not change the client, and changing the provider may change that transport.

### Check the expected request

Use [canonical signed JSON](01-message-schemas.md#canonical-signed-json) and [the security checks](03-security.md#verification). Compare the signed request ID and version with the original request. Check the signed method and any profile evidence it requires. Compare the decision type, values and decision time with the original request and evaluate the policy for that account and operation. The Requester applies these checks before any business effect. Only signed inner fields supply the decision.

The [Requester integration guide](../06-getting-started/02-integrate-requester.md#sdk-support) describes the SDK entry points. A separate in-process .NET evidence API appraises local claims and returns `RequirementsMet` only when the requested claims are established. The baseline HTTP messages do not carry that API's evidence requirements. [Strict evidence transport](05-proposals.md#evidence-requirements-and-strict-transport-future-work) is future work.

### Offline verification

Retain the original signed envelope, the trusted keys applicable at the time and the request context. A verifier with these inputs can check the signatures offline. The ordinary SDK calls can fetch keys over the network. A cached key alone says nothing about current trust status.

## Federation (cross-provider delegation)

This optional design describes forwarding between compatible Resolvers. Both parties need to support forwarding and the relevant delegation policy. The local substitution walkthrough demonstrates relinking, not federation. Cross-provider forwarding is future work, not current support. The verifiable delegated profile in this revision stays within one trusted Resolver and is verified only against that Resolver's JWKS (see [Resolution methods](01-message-schemas.md#resolution-methods)). Current verifiers must not accept a cross-issuer chain as a delegated result under that profile.

### Sequence

```
Requester            Resolver A (user's)          Resolver B (delegate's)       Delegate's Attester
    │                      │                            │                              │
    │── 1. Request ───────>│                            │                              │
    │                      │                            │                              │
    │              2. Check delegation rules             │                              │
    │                 (matches - forward to B)           │                              │
    │                      │                            │                              │
    │                      │── 3. POST to federation ──>│                              │
    │                      │   endpoint on Resolver B   │                              │
    │                      │                            │── 4. Route to delegate ──────>│
    │                      │                            │                              │
    │                      │                            │                    5. Delegate participates
    │                      │                            │                              │
    │                      │                            │<── 6. Inner attestation ──────│
    │                      │                            │                              │
    │                      │<── 7. Return inner ────────│                              │
    │                      │       attestation          │                              │
    │                      │                            │                              │
    │              8. Wrap: outer attestation            │                              │
    │                 method=delegated                   │                              │
    │                 delegatedAttestation=inner         │                              │
    │                      │                            │                              │
    │<── 9. Wrapped attestation ──│                     │                              │
```

### What the Requester sees

In that future design, the Requester would receive an attestation where:
- `resolution.method` = `"delegated"`
- `resolution.delegatedTo` identifies the delegate
- `resolution.delegatedAttestation` contains the full inner attestation from the delegate's Resolver

Both attestations would be independently verifiable using their respective Resolver's JWKS. That cross-provider verification is not part of the current profile. In the current same-Resolver profile, the nested attestation is the delegate's direct browser answer (`endpoint.id` = `web:<delegatedTo>`) for the same request, and `resolution.delegatedSignature` is verified against the same JWKS key as `outerSignature`.

### Delegation is a Resolver feature

The protocol does not define how delegation rules are configured. That's up to the Resolver/Client App implementation. Rule and delegate authorisation for the current same-Resolver profile is likewise provider setup outside the generic exchange. A future cross-provider profile would need its own endpoint and verification rules before any peer could require or rely on it. Resolvers may choose not to support federation at all (set `endpoints.federation` to null in their metadata).

---

## Request lifecycle (state machine)

```
                    +----------+
                    | CREATED  |
                    +----+-----+
                         | submit to Resolver
                         v
                    +----------+
              +-----| PENDING  |-----+
              |     +----+-----+     |
              |          |           | expiry reached
              |          |           v
              |          |     +----------+
              |          |     | EXPIRED  |
              |          |     +----------+
              |          |
              |          | decision recorded
              |          v
              |     +----------+
              |     | RESOLVED |
              |     +----------+
              |
              | cancelled by Requester
              v
         +----------+
         |CANCELLED |
         +----------+
```

Terminal states: RESOLVED, EXPIRED, CANCELLED. No transitions out of terminal states.

---

## Next

- [Security →](03-security.md)
- [Versioning →](04-versioning.md)
- [Proposals →](05-proposals.md)
