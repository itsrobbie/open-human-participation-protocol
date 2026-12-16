# Security

## Transport security

All communication between Requester and Resolver must use TLS 1.2 or higher. The protocol does not define transport between Resolver and Attester (that's provider-internal), but TLS is strongly recommended there too.

---

The local examples also expose development HTTP endpoints. Those addresses are for isolated testing and do not change the public transport requirements.

## Authentication model

### Bearer tokens

During registration, the Resolver issues an opaque Bearer token to the Requester. Submission, status and cancellation requests include this token in the `Authorization` header:

```
Authorization: Bearer {accessToken}
```

The token identifies both the app and the user-registration pair. The Requester does not need to understand the token's structure.

### Cross-check: validation.userId

Every `ParticipationRequest` includes `requester.appId` and `validation.userId`. The Resolver checks both against the registration authenticated by the Bearer token. Polling and cancellation use the token to identify the registration and verify ownership of the requested record. The reference uses 401 for missing or invalid credentials and 400 for a user reference that does not match the registration. Discovery and JWKS are public reads and need no token.

### Token lifecycle

- Issued during registration
- Valid until revoked or rotated
- If a Resolver returns 401, the Requester must re-register
- Token rotation is a Resolver implementation choice (not protocol-defined)

---

## Anti-spoofing: registration verification

The challenge names the Requester's domain in `requesterAppId`. Fetch `https://{requesterAppId}/.well-known/ohpp/app-metadata` over authenticated TLS, require a matching `appId` and resolve the callback path on that HTTPS origin. A challenge app ID is a domain name. Reject URL components such as embedded credentials, ports and paths in this field. Reject redirects for the metadata read and the callback. The Requester must match the response to a pending challenge for the initiating account before storing the binding. Domain verification identifies the Requester's origin. The registration binds an opaque Resolver account to the local account.

Alternate and the reference registration clients reject redirects. For local fixtures only, the reference Resolver permits explicitly configured HTTP development origins. The callback stays on the configured origin.

## Attestation integrity

### Signing

A direct response with embedded device proof involves three signature checks (see [Attestation envelope](01-message-schemas.md#attestation-envelope)):

- **Resolver (outer) signature.** The Resolver signs the canonical inner attestation. Every reader verifies this against the Resolver's JWKS. This is the baseline check.
- **Device signature.** For new direct answers, the client signs the exact UTF-8 bytes of a response object that contains no signature field (`id`, `requestId`, `version`, `decision`, `resolution`, `issuedAt`). Those bytes are submitted as the existing `attestationPayload` string with a separate `deviceSignature`. Private keys never leave the device; where the private key is stored (for example a secure enclave) is a provider implementation decision.
- **Resolver endorsement.** The Resolver also signs the decoded `signedInner` bytes in the optional `deviceAttestation`. This endorses the enrolled public key alongside the device payload and signature. No signature over reconstructed bytes is ever claimed for legacy payloads.

### Approved algorithms

| Algorithm | Key type | Curve | Notes |
|-----------|----------|-------|-------|
| ES256 | EC | P-256 | Resolver signatures, delegated signatures and embedded device proof. SHA-256, 64-byte P1363 signatures, unpadded base64url. |
| EdDSA | OKP | Ed25519 | Optional outer-only capability. The Node reader supports it. The .NET baseline reader supports ES256. |

No other algorithms are permitted. This keeps the verification surface small and auditable.

### Verification

Anyone with the envelope and the trusted Resolver public key can check who signed the record. To accept the decision for a particular request, also retain the original request and binding.

1. Use keys discovered from the registered Resolver's `endpoints.keys`. Select the public key whose `kid` matches `outerSignature.keyId` and check its compatibility with the algorithm.
2. Verify `outerSignature` over the [canonical inner bytes](01-message-schemas.md#canonical-signed-json). Reject malformed signatures or unsupported algorithms.
3. Require the signed `requestId` and `version` to match the expected request. Verify the answer fields for the requested type, including the allowed option keys or value constraints and the decision time.
4. Validate the [signed resolution method](01-message-schemas.md#resolution-methods) and its required fields. For the same-Resolver delegated profile, verify the nested signature and its linkage with the same trusted key. For a direct-only policy, accept only a verified `direct` result.
5. For a policy needing device evidence, require `direct` with [valid embedded device proof](01-message-schemas.md#deviceattestation-optional-embedded-device-verification). Check both signatures over the decoded bytes and all key and field bindings. Missing or invalid required evidence ends verification for that policy.

A Resolver signature authenticates the Resolver's record of the answer and reported method. Same-Resolver delegated evidence authenticates the nested record from that Resolver. Embedded evidence authenticates the exact payload signed by the enrolled key and endorsed by the Resolver. Those checks provide no assurance about identity, physical presence, comprehension, protected presentation, hardware genuineness or exact-action review. The same device public key can be recognised across recipients.

The [synthetic example](examples/device-attestation.json) pairs the signed record with public verification keys for offline use. For a real exchange, establish key trust through the registered Resolver independently of the envelope.

### Cross-provider verification

Use this path only with explicit support for the [cross-provider delegated profile](01-message-schemas.md#cross-provider-delegated-profile). Retain the original parent ID and a forwarding record with the expected child ID and registered delegate. Admit the remote origin independently of the receipt. Discover keys only at the configured home and admitted remote origins. Reject an origin mismatch, shared signing keys, mixed profiles or recursive forwarding.

Verify each ES256 signature with its own issuer's key. Bind the home inner record to the original request and the child envelope to the expected child ID. Check both versions, the endpoint and delegate binding, the child's direct browser method, and the matching single choice and timestamp. The application checks the offered key, original deadline, active request state and policy before any effect. A remote receipt alone supplies evidence only for its child request.

Acceptance relies on the home Resolver to honour the owner's grant, forward the original question and reject stale grants. It relies on the remote Resolver for the direct browser account assertion. The signatures bind records and the reported answer. The remote receipt provides no proof of the exact terms presented to the delegate or of the delegate's personal identity.

---

## Key management

### Key publication

Resolvers publish their public keys at the URL specified in `endpoints.keys` (from `/.well-known/ohpp/metadata`). Keys are in JWKS format (RFC 7517).

### Key rotation

When rotating keys:
- New key is added to the JWKS
- Old key remains for an overlap period (recommended: 30 days minimum)
- Attestations signed with old keys remain verifiable during overlap
- After overlap, old keys may be removed (existing attestations become unverifiable by external parties without cached keys)

The Alternate in-memory fixture generates a new signing key on restart. Plan historical verification around the provider's actual retention policy.

### Private key storage

The protocol recommends (but does not mandate) that private keys are stored in device secure enclaves (iOS Secure Enclave, Android StrongBox/TEE). This is a provider implementation decision.

---

## Replay protection

Each ParticipationRequest has a unique `id` (UUID v4 for new clients, in canonical lowercase hyphenated spelling wherever it appears). Resolvers must reject a duplicate request id atomically, without changing the existing request. The timestamps bound acceptance of a request. A signed response can be read again, so the Requester must manage repeated reads and apply its business effect at most once.

Attestations also carry unique IDs and reference the original request ID (the returned `requestId`, device inbox, cancellation, and response all use the same canonical spelling), so an attestation for one request cannot be replayed as the answer to another. Verifiers must still check that the `requestId` inside the signed data is the request they expected.

---

## Markdown content security

The `action.description` and `action.rationale` fields support Markdown. Client Apps that render Markdown must:

1. **Not load external resources** - images, iframes, and links to external URLs must not be fetched without explicit user action. This prevents tracking pixels, beacon images, and data exfiltration.
2. **Sanitize output** - rendered HTML must be sanitized to prevent XSS and script injection.
3. **Fall back gracefully** - if a Client App cannot render Markdown safely, it must display the raw text.

The `action.summary` field is plain text only. No Markdown allowed.

---

## Rate limiting

The protocol does not define rate limiting rules. Resolvers should implement rate limiting as appropriate for their infrastructure. Recommended considerations:

- Per-app limits (prevent a single Requester from flooding a user)
- Per-user limits (prevent abuse via many registered apps)
- Global limits (infrastructure protection)

Rate limit responses should use standard HTTP 429 with `Retry-After` header.

---

## Revocation

Users can revoke any app registration at any time through their Client App or Resolver's interface. Revocation must be immediate:

- No new requests accepted from the revoked app
- Pending requests from the revoked app are cancelled
- The Bearer token becomes invalid
- Existing attestations remain verifiable (they were valid at time of issuance)

---

## What the protocol does not cover

The protocol intentionally leaves these to the provider implementation:

| Concern | Why it's not in the protocol |
|---------|------------------------------|
| Biometric verification method | Provider differentiator. iOS Face ID, Android fingerprint, PIN - all valid. |
| User identity verification | How the Resolver knows the user is who they claim to be. Out of scope. |
| Device attestation (hardware genuineness) | Whether the device itself is genuine hardware. Platform-level concern. Embedded `deviceAttestation` proves only that an enrolled key signed the exact bytes; it is not hardware attestation. |
| Client App distribution | How users get the app. App stores, sideloading - not protocol business. |
| Resolver ↔ Attester transport | Internal to provider. Push, WebSocket, carrier pigeon. |

---

## Next

- [Versioning →](04-versioning.md)
- [Message Schemas →](01-message-schemas.md)
