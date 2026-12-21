# Run a Resolver

A Resolver is the server-side component that routes participation requests between Requesters and users' devices. Running one makes you a participation service provider.

---

## Who would run a Resolver?

- A company building a participation service product (like building an email provider)
- An enterprise deploying OHPP internally (like running your own mail server)
- A developer building and testing OHPP integrations locally

For most Requesters (apps integrating OHPP), you don't need to run a Resolver. Your users choose their own provider, and you interact with it via the standard protocol. This guide is for people building or hosting the infrastructure.

---

## What a Resolver must do

### Required endpoints

| Endpoint | Purpose |
|----------|---------|
| `/.well-known/ohpp/metadata` | Discovery (advertise your endpoints and version) |
| `endpoints.participate` | Receive participation requests from Requesters |
| `endpoints.participate_status` | Status polling and cancellation |
| `endpoints.keys` | Publish JWKS (public keys for attestation verification) |

### Required capabilities

1. **Registration handling**: Receive challenges from Client Apps, fetch Requester app-metadata over TLS, verify domain ownership, issue Bearer tokens, call back to Requester's registration endpoint
2. **Request routing**: Accept participation requests, validate Bearer tokens + userId cross-check, deliver requests to the user's registered Client App
3. **Attestation relay**: Receive signed attestations from Client Apps, return them to Requesters
4. **Key publication**: Serve JWKS with current signing keys, support rotation

### Optional capabilities and proposals

The provider chooses how to route to one or more compatible devices. [Cross-provider delegation](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers) lets one provider act as a Requester to another. The reference Resolver receives an ordinary question in this demo. [Resolution notifications](../04-specification/05-proposals.md) are proposed wake-up signals to poll. Neither is required to try the reference flow. Keep the status path as the source of the signed result.

## ServiceMetadata format

Your `/.well-known/ohpp/metadata` endpoint must return:

```json
{
  "name": "My OHPP Resolver",
  "protocolVersion": {
    "min": "1.0",
    "max": "1.0"
  },
  "endpoints": {
    "participate": "https://resolver.example.com/api/participate",
    "participate_status": "https://resolver.example.com/api/participate/{requestId}/status",
    "keys": "https://resolver.example.com/.well-known/ohpp/keys",
    "federation": null
  }
}
```

---

## Security requirements

### Token issuance

During registration, generate an opaque Bearer token that:
- Uniquely identifies the app-user registration pair
- Cannot be guessed or enumerated
- Can be revoked by the user at any time

### Request validation

For every incoming participation request:
1. Validate Bearer token (present, not expired, not revoked)
2. Cross-check: token's associated userId must match `validation.userId` in the body
3. Validate schema (required fields, type/options consistency)
4. Check request hasn't expired
5. Verify app is registered for this user
6. Apply rate limits

See [intake errors](../04-specification/02-ceremonies.md#participation) for the reference status codes.

### TLS

All endpoints must be served over HTTPS. During registration, the Resolver fetches Requester app-metadata over TLS - this is the domain verification step.

---

## Key management

### Generate signing keys

The reference Resolver signs with ES256 using a P-256 key. Check reader support before selecting a different permitted algorithm. The private key signs attestations. The public key goes in your JWKS.

### JWKS format

```json
{
  "keys": [
    {
      "kty": "EC",
      "kid": "resolver-key-2026-07",
      "alg": "ES256",
      "use": "sig",
      "crv": "P-256",
      "x": "base64url-encoded-x",
      "y": "base64url-encoded-y"
    }
  ]
}
```

### Rotation

When rotating:
1. Generate new keypair
2. Add new public key to JWKS (with new `kid`)
3. Start signing new attestations with new key
4. Keep old public key in JWKS for at least 30 days
5. After overlap period, remove old key (optional)

Verifiers cache JWKS. Give them time to pick up the new key before removing the old one.

---

## Client App communication

The protocol does not define how a Resolver talks to its Client Apps. This is your internal implementation. Common approaches:

| Method | Pros | Cons |
|--------|------|------|
| Push notifications (APNs/FCM) | Battery-efficient, works when app is closed | Delivery not guaranteed, latency variable |
| WebSocket | Real-time, bidirectional | Requires persistent connection, battery cost |
| Polling | Simple, works everywhere | Latency, battery cost, server load |

The reference provider sends requests through its device inbox and event stream. Both carry the request category and whether the provider requires the enrolled device. Portal has a separate **Pending** inbox for accounts eligible for browser approvals. An active keyed device blocks browser replies and assignment in this profile. **Saved choices** remains available for reviewing and managing existing choices.

## Participation controls

- **Automatic answers** apply to future single-select requests that match the saved app ID and category and still offer the exact option key and label. Recreate older automatic choices without a saved label. The Resolver evaluates enabled rules in priority order. An earlier matching rule can take precedence. A tie or an unsupported condition leaves the request for review.
- **Manual delegation** assigns one pending single-select request to another user on the same Resolver. Both accounts must be eligible for browser approvals. The delegate gets the question and its options in their inbox. After assignment, only that delegate can answer. The Requester receives the signed delegated result with a nested answer.
- **Required device** takes precedence over automatic rules. The reference provider requires the device when the authenticated app ID and exact category match either a configured scope or an enabled device choice. By default it binds the request to the eligible iOS enrollment and its key at intake if exactly one is available. Browser replies and delegation are unavailable for that request. Rule edits and changes in enrollment cannot relax the requirement on a pending request. Without the required active enrollment, the request stays unanswered.

Manage saved choices in **Portal → Questions → Saved choices**. This includes compatible rules you created with another client on the same provider. Disabling one choice leaves your other rules in place. Check for other matching rules if you want to answer every request yourself.

When Portal saves a choice, it uses the pending request ID as the `Idempotency-Key` header on the provider’s `POST /api/rules` endpoint. Retrying the same save for that user, request and choice returns the existing rule while it remains unchanged. If you lose the response, check Saved choices before trying again. A different pending request can create another rule. This is a reference-provider API convention.

On the reference iPhone client, a device-required request calls for Face ID before the enrolled key signs the chosen answer. Cancelling or being unable to use Face ID leaves it pending. Passcode fallback is unavailable on this path. This check belongs to the provider’s client. It adds no OHPP wire fields, and the signed evidence does not identify a biometric method.

A provider can reserve an entire category without asking each person to save a choice. For example, the local Insurance demonstration uses these two Resolver environment settings together.

```sh
Participation__DeviceRequired__0__AppId=insurance-claims.demo.test
Participation__DeviceRequired__0__Category=insurance-claim
```

The settings apply to new matching requests across that provider. Enroll the iPhone before sending the request. If the key changes or no single eligible key was available at intake, send a new request after resolving the enrollment issue. An old client may not recognise the provider's device requirement. Use the updated reference client for the local Face ID check.

[OHPP World](https://github.com/ohpp-org/world/blob/main/demo/world.md) explicitly allows a CLI software key for two synthetic categories with `AllowCli=true` on those scopes. This setting applies only if every matching configured scope allows it. A matching user choice to require the iPhone takes priority. Without that stricter choice, exactly one eligible enrolment across the permitted types must be present. Use separate accounts to compare the CLI and iPhone.

The Requester sets its own evidence policy. In its trusted HTTPS profile, Insurance uses the existing SDK to require verified direct device evidence for the expected request before accepting a decision. In the default local profile it verifies the attestation without requiring device proof. The requester check and the provider’s choice of local authentication are separate.

---

## Reference implementation

The [reference Resolver](https://github.com/ohpp-org/platform/blob/main/resolver/README.md) targets .NET 8. Use
[the quick start](01-quick-start.md) for the local demo. The
[protocol specification](../04-specification/01-message-schemas.md) defines
the contract for independent implementations. The optional strict lab
exercises a subset of the transport and requires separate configuration.

---

## Next

- [FAQ →](04-faq.md)
- [Integrate as a Requester →](02-integrate-requester.md)
