# Ceremonies

OHPP defines four ceremonies. Two are core (Registration, Participation), one enables verification after the fact, and one describes cross-provider delegation as future work.

---

## Registration

Links a Requester to a user's Resolver. Happens once per user-app pair.

### Sequence

```
Requester                     Client App                    Resolver
    │                              │                           │
    │── 1. Generate challenge ─────│                           │
    │                              │                           │
    │── 2. Present ohpp:// link ───>│                           │
    │                              │                           │
    │                              │── 3. Forward challenge ──>│
    │                              │                           │
    │                              │                   4. Fetch app-metadata
    │                              │                      GET https://{appId}/.well-known/ohpp/app-metadata
    │                              │                           │
    │<───── 5. POST RegistrationResponse to callback ─────────│
    │                              │                           │
    │── 6. Discover endpoints ────────────────────────────────>│
    │      GET {resolverBaseUrl}/.well-known/ohpp/metadata      │
    │                              │                           │
    │── 7. Store credentials ──────│                           │
    │      (resolverBaseUrl, userId, accessToken)              │
```

### Step details

**Step 1** - Requester generates a RegistrationChallenge containing only: `challengeId`, `requesterAppId`, `expiresAt`, `createdAt`. No Resolver URL is needed at this point.

**Step 2** - The challenge is base64url-encoded into an `ohpp://` URI and presented as a clickable link. The OS routes it to the user's installed Client App. QR codes are an optional visual convenience encoding the same URI.

**Step 3** - The Client App receives the challenge and forwards it to its own Resolver. This is an internal call (provider-specific, not protocol-standardised).

**Step 4** - The Resolver fetches `https://{requesterAppId}/.well-known/ohpp/app-metadata` over TLS. This is the anti-spoofing check: only the real domain owner can serve content at that URL. The Resolver reads the app name, icon, and callback path from this metadata.

**Step 5** - The Resolver constructs the callback URL as `https://{requesterAppId}{registrationCallback}` and POSTs a RegistrationResponse containing: `challengeId`, `resolverBaseUrl`, `userId`, `accessToken`, `registrationId`, `createdAt`.

**Step 6** - The Requester now knows the Resolver URL for the first time. It fetches `/.well-known/ohpp/metadata` to discover all endpoints.

**Step 7** - The Requester stores the provider binding for this account, including `resolverBaseUrl`, `userId`, `accessToken` and `registrationId`. Registration is complete.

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
- The Resolver verifies Requester identity by fetching metadata from the claimed domain over TLS
- The callback URL is always constructed from the appId domain, so it cannot be redirected by an attacker
- Challenge expiry limits the window for interception

---

## Participation

The Resolver signs a record of the answer and how it was obtained. What this establishes about human participation depends on the evidence the Requester verifies. A delegated or automated answer can also carry a valid signature. How a rule or delegate is authorised is provider setup outside this exchange; the generic exchange carries only the signed result and its method evidence.

### Sequence

```
Requester                         Resolver                      Attester (Client App)
    │                                │                               │
    │── 1. POST ParticipationRequest ──>│                            │
    │   (Bearer token + validation.userId)                           │
    │                                │                               │
    │                        2. Validate request                     │
    │                           - token valid?                       │
    │                           - userId matches token?              │
    │                           - schema valid?                      │
    │                           - not expired?                       │
    │                                │                               │
    │                                │── 3. Route to device(s) ─────>│
    │                                │                               │
    │                                │                       4. Present to human
    │                                │                          (summary, options)
    │                                │                               │
    │                                │                       5. Human participates
    │                                │                          (biometric/PIN + decision)
    │                                │                               │
    │                                │<── 6. Signed attestation ─────│
    │                                │                               │
    │<── 7. Return ParticipationAttestation ─│                       │
    │                                │                               │
    │── 8. Verify signature ─────────│                               │
    │      (fetch JWKS from endpoints.keys)                          │
```

### Step details

**Step 1** - Requester sends a ParticipationRequest (direct JSON body; see the legacy sole-`payload` wrapper in [Message schemas](01-message-schemas.md#participationrequest)) to the discovered `endpoints.participate` URL. Includes `Authorization: Bearer {accessToken}` header and top-level `validation.userId` in the body. Input constraints, when any, go in the separate top-level `inputValidation` field. The request `id` is a UUID v4 in canonical lowercase hyphenated form; that same spelling is the returned `requestId` and is used in the status/cancel URLs and the signed response.

**Step 2** - Resolver validates: Bearer token is valid, token matches the userId in the body, request schema is correct, request hasn't expired, app is registered for this user, rate limits not exceeded. A duplicate request `id` fails atomically without overwriting the existing request.

**Step 3** - Resolver delivers the request to the user's registered device(s). How this happens (push notification, WebSocket, polling, or another transport) is provider-specific and internal to the provider; this protocol does not standardise it, and changing requesters must not require client changes.

**Step 4** - Client App shows the request: app name, action summary, description (if provided), and options or input field based on the type.

**Step 5** - Human authenticates (biometric, PIN, or other method chosen by the provider) and makes their decision. The authentication method is the provider's choice and is not itself evidence in the attestation.

**Step 6** - For new direct device answers, the Client App builds a JSON object with `id` (new UUID v4), `requestId`, `version` (`"1.0"`), `decision` (`timestamp` and only the applicable `selectedOption`, `selectedOptions`, or `value` field), `resolution` (`method: "direct"`, `endpoint: { type: "device", id }` using the real registered device identifier), and `issuedAt` (the same UTC instant as `decision.timestamp`). The object omits the signature field. The Client App signs its exact UTF-8 bytes with the enrolled device key (ES256) and submits the object to the Resolver as the existing `attestationPayload` string together with the separate `deviceSignature` and `requestId`. Older payloads that contain only a decision field are the legacy form: the Resolver binds the actual pending request id into its representation without claiming device-signed context, and no signature over reconstructed bytes is claimed for them. The Resolver checks the registered key, the authenticated device and user, the submitted request/owner, direct method, times within the request lifetime, and that the typed answer uses allowed option keys or a `value`.

The reference Resolver uses its stored acceptance time as the lower bound for device answers. It allows a device clock at most 30 seconds ahead of its own clock. The signed time must still fall between request creation and expiry. If a slow device clock places a fresh answer before creation, synchronise the clock and answer again while the request remains open.

**Step 7** - The Resolver countersigns and stores the existing envelope (`innerAttestation`, `outerSignature`, `issuedAt`). For a new direct device answer the inner attestation carries the same `id`, `requestId`, `version`, `decision`, `method`/`endpoint`, and `issuedAt`, plus the device signature block. When embedded proof is supplied, the Resolver also stores the optional sibling `deviceAttestation`, in which it signs the device public-key snapshot taken from authenticated enrollment. The Requester then reads the envelope via status polling (Step 8); any resolution notification is only a prompt to poll.

**Step 8** - Requester polls status (below), fetches the Resolver's JWKS (from `endpoints.keys`), verifies `outerSignature` over `innerAttestation`, checks the signed method shape and any delegated signature for that method (see [Resolution methods](01-message-schemas.md#resolution-methods)), checks `innerAttestation.requestId` matches the submitted canonical id, and reads the typed answer from the verified inner attestation. The status projection fields beside the envelope are unsigned. Unknown, inconsistent, unauthenticated or incomplete method evidence must not drive action. A direct-only policy accepts only a verified direct result bound to the expected request. When the operation requires device proof, it additionally verifies `deviceAttestation` per [Message schemas](01-message-schemas.md#deviceattestation-optional-embedded-device-verification) and rejects the answer if that proof is missing or invalid; direct-device evidence is a separate check from the verified direct method. Only then does it apply its own business checks and act.

### Polling and status

Requesters discover `endpoints.participate_status`, whose value contains a `{requestId}` placeholder, and substitute the canonical request id. For example, with the default path layout:

```
GET  {resolverBaseUrl}/api/participate/{requestId}/status    (Bearer token required)
POST {resolverBaseUrl}/api/participate/{requestId}/cancel    (Bearer token required)
```

- `pending` - waiting for human response
- `resolved` - attestation envelope available at `attestation`
- `expired` - request timed out (if `expiry` was set)
- `cancelled` - Requester cancelled the request

To cancel a pending request, `POST` the cancel URL derived from the discovered status template by replacing the final `status` segment with `cancel`, with the same Bearer token. Always use the discovered URLs rather than assuming this layout.

The supplied clients resolve advertised paths against the selected Resolver origin. They derive the cancel URL from the status path. A server configured with an unrelated cancel path needs another agreement with those clients.

Polling is the baseline, always-available mechanism. It is simple and requires nothing of the Requester beyond a periodic `GET`, but it trades latency (the poll interval) for that simplicity, and it means a Requester that is not actively polling learns about a resolution late or not at all.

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

### What the current .NET checks establish

The .NET Requester SDK's `VerifyAttestationAsync` checks the outer ES256 signature against a published Resolver key, validates the signed method shape, verifies a delegated signature against that same key when the method is `delegated`, and verifies embedded device evidence when supplied. It can pass when that device evidence is absent, and it does not itself bind an expected request ID or enforce a direct-only policy; check the original request and policy before acting. Use `VerifyDirectAttestationAsync` to require a verified direct reply bound to the expected request ID, including an eligible browser reply. For direct device evidence, use `VerifyDirectDeviceAttestationAsync` with the expected request ID: it requires a direct result with valid device proof and binds the expected request ID on every path. The Node.js verifier and status client expose the direct-only choice explicitly (`requireDirect`); that choice checks the verified Resolver-signed method, not device evidence, and the status client also binds the polled request ID.

The baseline status answer fields (`selectedOption`, `selectedOptions`, `value`) are status projections the SDK returns alongside the attestation envelope. They are separate from the exact signed inner decision even after the outer signature verifies: the outer check covers the reserialised inner model, while the status fields come from the Resolver's status response, not from the signed bytes. A status field alone is a hint that the Resolver reports a resolution. Treat the signed inner decision as the outcome only after the attestation check above, under your own acceptance rules, and do not read a status projection as a substitute for it. Verification of a signature and acceptance of a decision stay separate decisions: a verified attestation still needs the application's own checks, and an application may decline an outcome even when the signature verifies.

A separate in-process evidence API in the .NET Requester SDK lets a caller declare required claims, select one compatible method, and read verified claims with provenance and limits. That API is local to the SDK process. It is not wired into the baseline transport, status polling, or attestation verification above, and supplies zero claims from a legacy resolution. Only `RequirementsMet` satisfies the evidence prerequisite. A `RequiredClaimsUnverified` result retains the claims the method established and lists the required claims that are still unverified. Claims outside the requirement cannot satisfy a missing required claim. End-to-end strict transport for evidence is future work, described in [Proposals](05-proposals.md#evidence-requirements-and-strict-transport-future-work).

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
              |          | human responds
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
