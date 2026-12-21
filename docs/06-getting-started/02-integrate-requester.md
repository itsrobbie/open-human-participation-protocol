# Integrate as a Requester

This guide covers adding OHPP to an existing application. Your app becomes a Requester: it can send typed questions and verify signed answers and their reported resolution methods.

---

This walkthrough follows the HTTP exchange. The [SDK comparison](#sdk-support) shows how to use the supplied libraries. All times, IDs and tokens here are examples. Generate fresh values for a live exchange.

## What you need to implement

1. Serve app-metadata at `/.well-known/ohpp/app-metadata`
2. Generate registration challenges and present them as `ohpp://` links
3. Accept registration callbacks (receive Resolver credentials)
4. Send participation requests (when your app needs human input)
5. Poll status and verify the signed response against the original request and your evidence policy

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

Then discover the Resolver's endpoints.

```
GET https://participate.example.net/.well-known/ohpp/metadata
```

Cache the [discovery response](../04-specification/01-message-schemas.md#servicemetadata) by registered Resolver. Use `endpoints.participate`, `endpoints.participate_status` and `endpoints.keys` on that origin. Check `protocolVersion` and stop on a mismatch before submitting.

---

### Upgrading an existing deployment

Let active flows finish on the old stack first. Upgrade the Resolver before the SDKs and clients. New Node requests use the direct JSON body, which older wrapper-only Resolvers cannot read. The .NET SDK continues sending the compatible wrapper.

Some older responses carry a signed ID unrelated to the submitted request. Keep those records for history. Before issuing a replacement request, reconcile the application's original operation so a late response cannot apply the effect twice.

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
    "summary": "Which day should we deliver your pizza?",
    "category": "orders"
  },
  "options": [
    { "key": "fri", "label": "Friday" },
    { "key": "sat", "label": "Saturday" }
  ],
  "createdAt": "2026-07-15T10:40:00Z"
}
```

Response: `{ "requestId": "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d", "status": "pending" }`

Send the request body directly, as above. For compatibility, an older caller may instead send the same request JSON as a string in a sole `payload` field (`{ "payload": "<request JSON>" }`). A body that mixes the direct fields with `payload` is ambiguous and is rejected.

Choose a new UUID v4 for each request and use its lowercase hyphenated spelling throughout. A duplicate `id` fails without changing the existing request.

Keep the original request, selected version, account binding and evidence policy. Compare the success response's `requestId` with the submitted UUID. Poll the [status endpoint](../04-specification/02-ceremonies.md#polling-and-status) using the original registration's Bearer token. Substitute that ID into the discovered template. Pending leaves the request open. Expired, cancelled, unknown and locally timed-out outcomes provide no answer. If the Resolver supports cancellation, POST to the status URL with only its final `status` segment changed to `cancel`. A cancellation race may leave a terminal result to reconcile.

---

## Step 5: Verify attestations

A `resolved` status response carries the stored envelope at `attestation`. The example abbreviates the signatures and payload.

```json
{
  "status": "resolved",
  "attestation": {
    "innerAttestation": { "...": "..." },
    "outerSignature": { "algorithm": "ES256", "keyId": "resolver-key-1", "value": "..." },
    "issuedAt": "2026-12-01T09:30:00Z",
    "deviceAttestation": { "...": "... see below ..." }
  }
}
```

That envelope is the evidence. Any `selectedOption`, `selectedOptions`, or `value` fields beside it in the status response are unsigned convenience copies. Do not act on them alone; take the typed answer only from verified signed data.

### Verify the answer for your request

1. Require a successful `resolved` status read carrying a well-formed envelope. Use the registered Resolver's advertised JWKS. Select a compatible key by `outerSignature.keyId`.
2. Verify the Resolver signature over the [canonical inner bytes](../04-specification/01-message-schemas.md#canonical-signed-json). Use the same discovered key to verify nested evidence for same-Resolver delegation.
3. Check that the signed `requestId` and `version` match the submitted request. Validate the [resolution method and required fields](../04-specification/01-message-schemas.md#resolution-methods). If you require a direct response, accept only a verified `direct` result.
4. Read `decision.selectedOption`, `decision.selectedOptions` or `decision.value` from the verified inner record. Check the original type, option keys or input constraints, time and account. Apply your acceptance policy before acting. Treat missing, malformed, mismatched or unsupported evidence as a verification failure.

### Require embedded device evidence

Use the [embedded device verification rules](../04-specification/01-message-schemas.md#deviceattestation-optional-embedded-device-verification) if your application requires this optional profile. They check the Resolver endorsement of the enrolled public key, the device signature over the original payload bytes and their linkage to the signed inner record and expected request. Require the evidence on a verified `direct` result. Reject the outcome for this policy if proof is missing or invalid.

Successful verification authenticates the Resolver's reported method and answer, and with embedded proof it authenticates the enrolled key's signature. Identity, physical presence, comprehension, protected presentation and genuine hardware are outside those checks. The same device key can be recognised across recipients.

### Verify an opt-in cross-provider reply

For a forwarded delivery-day question, keep the original request and its home Resolver binding. Your app must already allow a particular remote Resolver origin. Before accepting a reply, retain the forwarding record with the child ID and registered delegate and match its origin to that configured origin. The local [interop walkthrough](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) shows how the owner grants forwarding in the demo.

For example, let `parentId` be the original ID from Step 4 and `userId` the home registration's user ID. The following values illustrate the independent origin and the two fields retained from the grant.

```js
const crossProvider = {
  resolverUrl: "https://resolver:8443",
  requestId: "22222222-2222-4222-8222-222222222222",
  delegatedTo: "example-delegate"
};

const status = await client.getStatus(parentId, userId, { crossProvider });
```

To verify a retained envelope, pass the same narrowly scoped forwarding record.

```js
const result = await client.verifyAttestation(envelope, { expectedRequestId: parentId, crossProvider });
```

For polling, require a verified resolved status. For a retained envelope, require successful verification. Supplying `crossProvider` restricts verification to forwarded evidence and requires both signatures and their linkage. Direct-only and device-required policies reject a forwarded result. The .NET and earlier readers refuse the forwarded profile.

Check that the signed single choice is one you offered, such as `fri`, and that the answer meets the original deadline. Confirm that the original operation is still open and can apply the choice once. Read only the signed decision. Treat pending, invalid, unsupported, expired or cancelled outcomes as supplying no decision. See [trust assumptions](../04-specification/03-security.md#cross-provider-verification).

If the user switches home provider, create a fresh link and send new requests through it. Keep previous receipts tied to their issuer and original operation. Use the [relinking rules](../04-specification/02-ceremonies.md#relinking) for pending requests and provider settings.

---

## Integration patterns

### Selective participation

Don't ask for participation on everything. Choose the moments that matter:

```
IF the requested delivery day is unavailable → ask for a new day
IF the requested day is available → keep the selected day
```

The protocol doesn't mandate when to ask. Your app decides based on business logic, risk assessment, and UX goals.

### Missing participation

Decide which actions require participation before sending a request. If a link is missing or a required response cannot be verified, keep the action blocked. A separate flow is appropriate only if the service already permits it for that action.

If a question expires or a user cancels, do not interpret that as a signed choice. Check the original state before issuing a new request. Keep the business operation idempotent so a delivery retry cannot apply the outcome twice.

## SDK support

| Integration | [.NET](https://github.com/ohpp-org/sdk-dotnet/blob/main/README.md) | [Node.js](https://github.com/ohpp-org/sdk-node/blob/main/README.md) |
| --- | --- | --- |
| Configure | `AddOhppRequester` and host callback routes | `OhppRequesterClient` and a credential store, optional Express middleware |
| Send | `SendRequestAsync`, compatibility wrapper | `sendRequest`, direct object |
| Poll | `GetStatusAsync` returns status and the envelope for separate verification | `getStatus` verifies a resolved envelope against the polled request and reads the signed decision |
| Verify a result with any supported method | `VerifyRequestAttestationAsync` with the expected request ID | `verifyAttestation` with `expectedRequestId` when verifying an envelope separately |
| Require a direct response | `VerifyDirectAttestationAsync` with the expected request ID | `getStatus` or `verifyAttestation` with `requireDirect`, including `expectedRequestId` for separate envelope verification |
| Cancel where supported | `CancelRequestAsync` | `cancelRequest` |
| Require enrolled device evidence | `VerifyDirectDeviceAttestationAsync` | `verifyDeviceAttestation` |

Use ES256 for the shared profile. Node also supports EdDSA for outer-only verification. Call the device-verification method with the expected request ID if your policy needs that proof. For both SDKs, check the signed version and typed decision against the retained request. For .NET, read the answer from `Attestation.InnerAttestation.Decision` after successful verification and request binding. For Node, consume a decision only from a successful verified `resolved` poll or a separately verified envelope.

Use the [conformance suite](../04-specification/06-conformance.md) to compare both SDKs on the same signed replies. Other languages can implement this exchange with the [public specification](../04-specification/README.md).

## Next

- [Run a Resolver →](03-run-resolver.md)
- [FAQ →](04-faq.md)
