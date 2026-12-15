# Integrate as a Requester

This guide covers adding OHPP to an existing application. Your app becomes a Requester: it can request human participation and receive signed attestations.

---

This walkthrough follows the HTTP exchange. The [SDK comparison](#sdk-support) shows how to use the supplied libraries. All times, IDs and tokens here are examples. Generate fresh values for a live exchange.

## What you need to implement

1. Serve app-metadata at `/.well-known/ohpp/app-metadata`
2. Generate registration challenges and present them as `ohpp://` links
3. Accept registration callbacks (receive Resolver credentials)
4. Send participation requests (when your app needs human input)
5. Verify attestation signatures

---

## Step 1: Serve app-metadata

Create a JSON endpoint at `/.well-known/ohpp/app-metadata` on your domain:

```json
{
  "appId": "pizza.example.com",
  "name": "Pizza Palace",
  "icon": "https://pizza.example.com/icon.png",
  "endpoints": {
    "registrationCallback": "/ohpp/registration-callback"
  },
  "version": "1.0"
}
```

Rules:
- Must be served over HTTPS
- `appId` must match your actual domain
- `registrationCallback` is relative to your domain root

---

## Step 2: Generate registration challenges

When a user wants to connect their OHPP account, generate a RegistrationChallenge:

```json
{
  "challengeId": "550e8400-e29b-41d4-a716-446655440000",
  "requesterAppId": "pizza.example.com",
  "expiresAt": "2026-07-15T10:35:00Z",
  "createdAt": "2026-07-15T10:30:00Z"
}
```

Encode the compact UTF-8 JSON as unpadded base64url. This link illustrates the example above. Generate a new challenge ID and fresh timestamps before trying it.

```html
<a href="ohpp://register?challenge=eyJjaGFsbGVuZ2VJZCI6IjU1MGU4NDAwLWUyOWItNDFkNC1hNzE2LTQ0NjY1NTQ0MDAwMCIsInJlcXVlc3RlckFwcElkIjoicGl6emEuZXhhbXBsZS5jb20iLCJleHBpcmVzQXQiOiIyMDI2LTA3LTE1VDEwOjM1OjAwWiIsImNyZWF0ZWRBdCI6IjIwMjYtMDctMTVUMTA6MzA6MDBaIn0">
  Connect OHPP
</a>
```

Also show a QR code encoding the same `ohpp://` URI for cross-device scanning.

Before presenting the link, store the pending `challengeId` and expiry against the signed-in local account.

---

## Step 3: Accept registration callbacks

Implement a POST endpoint at your `registrationCallback` path. The Resolver will call it with:

```json
{
  "challengeId": "550e8400-e29b-41d4-a716-446655440000",
  "resolverBaseUrl": "https://participate.example.net",
  "userId": "user-abc-123",
  "accessToken": "opaque-token-xyz",
  "registrationId": "b2e8f3a4-5c6d-4e7f-8a9b-0c1d2e3f4a5b",
  "createdAt": "2026-07-15T10:30:30Z"
}
```

Your application owns the [registration checks](../04-specification/02-ceremonies.md#registration), including when using an SDK callback handler. Match the callback to that account’s pending, unexpired challenge and consume it exactly once when saving the binding. Reject unknown, expired or already consumed challenges. Protect the token as a credential.

Keep these values for the account.

- `registrationId` identifies this binding
- `resolverBaseUrl` - for endpoint discovery
- `userId` - for `validation.userId` in future requests
- `accessToken` - for Bearer authentication

Then discover the Resolver's endpoints:

```
GET https://participate.example.net/.well-known/ohpp/metadata
```

Cache the response. You'll need `endpoints.participate` and `endpoints.keys`.

---

### Upgrading an existing deployment

Let active flows finish on the old stack first. Upgrade the Resolver before the SDKs and clients. New Node requests use the direct JSON body, which older wrapper-only Resolvers cannot read. The .NET SDK continues sending the compatible wrapper.

Some older responses carry a signed ID unrelated to the submitted request. Keep those records for history and never use them to fulfil a new request. If a Pizza order is stuck after upgrading, check Orders for an existing order first. If none exists, cancel the stuck flow and start a fresh one. Do not disable ID verification.

## Step 4: Send participation requests

When your app reaches a decision point:

```http
POST https://participate.example.net/api/participate
Authorization: Bearer opaque-token-xyz
Content-Type: application/json

{
  "id": "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d",
  "version": "1.0",
  "requester": { "appId": "pizza.example.com" },
  "validation": { "userId": "user-abc-123" },
  "type": "select",
  "action": {
    "summary": "Confirm your pizza order ($23.00)?",
    "category": "orders"
  },
  "options": [
    { "key": "confirm", "label": "Confirm order" },
    { "key": "cancel", "label": "Cancel" }
  ],
  "createdAt": "2026-07-15T10:40:00Z"
}
```

Response: `{ "requestId": "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d", "status": "pending" }`

Send the request body directly, as above. For compatibility, an older caller may instead send the same request JSON as a string in a sole `payload` field (`{ "payload": "<request JSON>" }`). A body that mixes the direct fields with `payload` is ambiguous and is rejected.

Use these `id` rules:

- Choose an unpredictable UUID (for example UUID v4) for new requests.
- Use its canonical lowercase hyphenated spelling (`9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d`) in the returned `requestId`, the status and cancel URLs, and everywhere you store or compare it.
- A duplicate `id` fails without changing the request already stored under that `id`, so generate a fresh `id` for each new request. Older non-UUID ids that a Resolver already accepts remain that Resolver's legacy behaviour; do not rely on them in new code.

Then poll until the status changes to `resolved`, `expired`, or `cancelled`. Substitute the canonical `requestId` into the discovered `participate_status` template and send the GET request with your Bearer token, for example `GET https://participate.example.net/api/participate/9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d/status`. To cancel a pending request, `POST` to the same URL with the final `status` segment replaced by `cancel` (`.../cancel`). Always discover these URLs from `/.well-known/ohpp/metadata` rather than assuming a host's path layout. A resolution notification published by the Resolver, if any, is only a prompt to poll; it is not the attestation.

---

## Step 5: Verify attestations

When status is `resolved`, the status response carries the stored envelope at `attestation`:

```json
{
  "attestation": {
    "innerAttestation": { "...": "..." },
    "outerSignature": { "algorithm": "ES256", "keyId": "resolver-key-1", "value": "..." },
    "issuedAt": "2026-12-01T09:30:00Z",
    "deviceAttestation": { "...": "... see below ..." }
  }
}
```

That envelope is the evidence. Any `selectedOption`, `selectedOptions`, or `value` fields beside it in the status response are unsigned convenience copies. Do not act on them alone; take the typed answer only from verified signed data.

### Always verify the Resolver signature

1. Fetch the Resolver's JWKS: `GET {endpoints.keys}`.
2. Find the key where `kid` matches `attestation.outerSignature.keyId`, and check the algorithm matches that key.
3. Verify `outerSignature` over the canonical bytes of `innerAttestation`. Both SDKs handle this step. The reference Resolver uses compact JSON in model field order and escapes supplementary characters as pairs of uppercase UTF-16 escapes. For example, the [signed example](../04-specification/examples/device-attestation.json) encodes the pizza emoji as `\uD83C\uDF55` in the Resolver signature input. When device evidence is present, verify the device signature over the original bytes.
4. Confirm `innerAttestation.requestId` is the canonical `id` you submitted, and read the typed answer (`decision.selectedOption`, `decision.selectedOptions`, or `decision.value`) from the verified inner attestation.
5. Check the signed [resolution method and required fields](../04-specification/01-message-schemas.md#resolution-methods). For a human-only request, require `direct` and the evidence your policy specifies. Reject automated, delegated, unknown or incomplete results for that request.
6. Check the original choices, account, expiry and policy before acting. A valid signature alone does not make a decision acceptable to your application.

If verification fails, treat the attestation as invalid. Do not proceed with the action.

### Optional embedded device verification

Device answers can also carry `attestation.deviceAttestation`, a sibling of `innerAttestation` (not inside it, so older readers keep working):

```json
{
  "deviceAttestation": {
    "signedInner": "<base64url UTF-8 JSON>",
    "outerSignature": { "algorithm": "ES256", "keyId": "<same Resolver kid>", "value": "<signature over the decoded signedInner bytes>" }
  }
}
```

The decoded `signedInner` is JSON of the form `{ "payload": "<base64url>", "signature": { ... }, "publicKeyJwk": { ... } }`. To verify it:

1. Decode `signedInner` strictly as unpadded base64url. Verify `deviceAttestation.outerSignature` (ES256) over those raw decoded bytes with the *same* Resolver JWKS key as the envelope. This Resolver signature endorses the enclosed device public key.
2. Decode `payload` strictly as unpadded base64url. Those bytes are the exact UTF-8 JSON the device signed. The object includes `id`, `requestId`, `version`, `decision`, `resolution`, and `issuedAt`, and omits the signature field. Verify its ES256 signature (64-byte P1363) with `publicKeyJwk`.
3. Check that `innerAttestation.signature` has the same algorithm and signature bytes as the endorsed `signedInner.signature`. Match the keys: `innerAttestation.signature.keyId`, `signedInner.signature.keyId`, and `signedInner.publicKeyJwk.kid` must all be the same device identifier, equal to `resolution.endpoint.id` in both signed copies.
4. Match every signed field (`id`, `requestId`, `version`, `decision` including its `timestamp`, `resolution.method`, `resolution.endpoint`, `issuedAt`) between the decoded device payload and `innerAttestation`, comparing timestamps as instants. Any mismatch, malformed encoding, or failed signature means the embedded proof is invalid.

A complete worked example with synthetic keys is in [device-attestation.json](../04-specification/examples/device-attestation.json). To require embedded device proof, use `VerifyDirectDeviceAttestationAsync` in the .NET SDK or `verifyDeviceAttestation` in the Node.js SDK and pass the expected request ID. If your operation requires device proof, reject an answer whose `deviceAttestation` is missing or invalid. An outer-only answer may still be acceptable under your own policy for lower-assurance cases, but label it honestly as Resolver-signed only.

### What verification does not prove

- It does not prove who the human is. The `userId` you registered is an opaque identifier on that Resolver, not an identity check.
- It does not prove physical presence, attention, comprehension, genuine hardware, or that protected on-screen content was shown. How the Resolver reaches the client app (push, polling, or another provider-specific transport) is outside this protocol.
- The same device public key can be recognised across recipients that receive answers from that device. No private key material is ever sent.

---

## Integration patterns

### Selective participation

Don't ask for participation on everything. Choose the moments that matter:

```
IF amount > $50 → request participation
IF new recipient → request participation
IF repeat order, same address, under $30 → let the agent through
```

The protocol doesn't mandate when to ask. Your app decides based on business logic, risk assessment, and UX goals.

### Missing participation

Decide which actions require participation before sending a request. If a link is missing or a required response cannot be verified, keep the action blocked. A separate flow is appropriate only if the service already permits it for that action.

If a question expires or a user cancels, do not interpret that as a signed choice. Check the original state before issuing a new request. Keep the business operation idempotent so a delivery retry cannot apply the outcome twice.

## SDK support

| Integration | [.NET](../../sdks/dotnet/README.md) | [Node.js](../../sdks/node/README.md) |
| --- | --- | --- |
| Configure | `AddOhppRequester` and host callback routes | `OhppRequesterClient` and a credential store, optional Express middleware |
| Send | `SendRequestAsync`, compatibility wrapper | `sendRequest`, direct object |
| Poll and cancel | `GetStatusAsync`, `CancelRequestAsync` | `getStatus`, `cancelRequest` |
| Require enrolled device evidence | `VerifyDirectDeviceAttestationAsync` | `verifyDeviceAttestation` |

Both clients use the configured Resolver origin with discovered endpoint paths. Both expect cancellation to be a sibling of the status path. Use ES256 for interoperability with the reference Resolver and both readers. The Node reader also handles EdDSA outer signatures. The .NET baseline reader expects ES256.

Other languages can implement the [public exchange](../04-specification/README.md) directly.

## Next

- [Run a Resolver →](03-run-resolver.md)
- [FAQ →](04-faq.md)
