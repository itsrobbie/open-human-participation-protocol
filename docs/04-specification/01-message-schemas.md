# Message schemas

This section defines the JSON message formats exchanged between protocol participants. All messages use JSON (RFC 8259) and are transmitted over HTTPS.

---

These are annotated JSON templates. Use the [specification index](README.md) for a signed example and the compatibility notes for this revision.

## ParticipationRequest

Sent by a Requester to a Resolver when human participation is needed.

```json
{
  "id": "string (UUID v4)",
  "version": "string (protocol version, e.g. '1.0')",
  "requester": {
    "appId": "string (domain-based identifier, e.g. 'pizza.example.com')"
  },
  "validation": {
    "userId": "string (must match the userId from registration)"
  },
  "action": {
    "summary": "string (plain text, max 200 chars)",
    "description": "string | null (Markdown, max 2000 chars)",
    "rationale": "string | null (Markdown, max 500 chars)",
    "category": "string | null (Requester-defined tag, max 50 chars)"
  },
  "type": "string (one of: select, multiselect, text, number, date, datetime, signature)",
  "options": [
    {
      "key": "string (machine-readable, unique within request)",
      "label": "string (human-readable, max 100 chars)",
      "freeText": "boolean | null (default false)",
      "placeholder": "string | null",
      "validation": {
        "required": "boolean (default true)",
        "min": "number | null",
        "max": "number | null",
        "pattern": "string | null (ECMAScript regex)"
      }
    }
  ],
  "placeholder": "string | null",
  "masked": "boolean | null (default false)",
  "keyboard": "string | null (one of: default, email, phone, url, number)",
  "inputValidation": {
    "required": "boolean (default true)",
    "min": "number | null",
    "max": "number | null",
    "pattern": "string | null (ECMAScript regex)"
  },
  "expiry": "string | null (ISO 8601 timestamp)",
  "transaction": {
    "id": "string (UUID v4, same across related requests)",
    "label": "string | null (human-readable, max 100 chars)"
  },
  "createdAt": "string (ISO 8601 timestamp)"
}
```

### Required fields

- `id` - UUID v4, globally unique. New clients must use a UUID and its canonical lowercase hyphenated spelling everywhere it appears (`id`, returned `requestId`, status/cancel URLs, device inbox, and the signed response). The reference Resolver normalizes UUID spelling and rejects duplicate UUIDs atomically. A legacy opaque input can receive a generated UUID. Older callers must retain the returned `requestId`. New callers must compare it with their canonical submitted UUID.
- `version` - protocol version the Requester is speaking (`"1.0"`)
- `requester.appId` - the Requester's domain-based identifier
- `validation.userId` - must match the userId obtained during registration. This top-level object carries only `userId`; it is not input validation.
- `action.summary` - plain text, non-empty, max 200 characters
- `type` - one of the defined input types
- `createdAt` - ISO 8601 timestamp

### Conditionally required

- `options` - required when `type` is `select` or `multiselect`. Must contain at least 2 entries. Must be null or omitted for all other types.

### Optional fields

- `action.description` - longer detail, Markdown allowed
- `action.rationale` - why participation is needed, Markdown allowed
- `action.category` - Requester-defined grouping tag (not a global enum)
- `expiry` - must be in the future at submission time
- `transaction` - groups related requests for display purposes
- `placeholder` - hint text for input types
- `masked` - hides input characters (like a password field)
- `keyboard` - mobile keyboard layout hint
- `inputValidation` - constraints on the input value (distinct from top-level `validation.userId`). Per-option constraints keep the name `options[].validation`.
- `payload` wrapper (legacy, at the transport edge only) - some older callers send the request JSON as a string in a sole `{"payload": "<request JSON>"}` body. Send the direct object above in new code. A body mixing direct fields with `payload` is ambiguous and rejected; `payload` is never a field of `ParticipationRequest` itself.

---

## Input types

| Type | User interaction | `options` array | Attestation value |
|------|-----------------|----------------|-------------------|
| `select` | Pick one from a list | Required (min 2) | `selectedOption` = key |
| `multiselect` | Pick multiple | Required (min 2) | `selectedOptions` = [keys] |
| `text` | Free text field | Not used | `value` = string |
| `number` | Number field | Not used | `value` = string |
| `date` | Date picker | Not used | `value` = ISO 8601 date |
| `datetime` | DateTime picker | Not used | `value` = ISO 8601 datetime |
| `signature` | Signature pad / drawing | Not used | `value` = base64 image |

### Free text on select options

Any option in a `select` or `multiselect` request can set `freeText: true`. When the user picks that option, the Client App shows a text input field. For a single choice the schema describes a key in `selectedOption` with typed input in `value`. See the implementation limits below before using combined fields.

### Validation interpretation by type

| Type | `min` means | `max` means |
|------|------------|------------|
| `text` | Minimum character length | Maximum character length |
| `number` | Minimum numeric value | Maximum numeric value |
| `date` | Earliest allowed (ISO 8601) | Latest allowed (ISO 8601) |
| `datetime` | Earliest allowed (ISO 8601) | Latest allowed (ISO 8601) |
| `multiselect` | Minimum selections | Maximum selections |
| `signature` | N/A | N/A |
| `freeText` option | Minimum character length | Maximum character length |

All validation is client-side UX guidance. Requesters must validate returned values independently. `pattern` uses ECMAScript regex flavour for cross-platform compatibility.

---

### Reference implementation limits

The current direct device parser accepts one answer field with a timestamp. A choice plus free text is not portable on this path. Ask a separate text question when both inputs matter. The validation model uses numeric bounds, so confirm support before relying on date bounds expressed as strings. The Flutter signature input currently supplies a placeholder. Do not use it as evidence of a captured handwritten signature.

## ParticipationAttestation

The inner record of a resolution. Read the method before interpreting who or what answered.

```json
{
  "id": "string (UUID v4)",
  "requestId": "string (references the ParticipationRequest.id)",
  "version": "string (protocol version)",
  "decision": {
    "selectedOption": "string | null (key of selected option - select type)",
    "selectedOptions": ["string (selected option key)"],
    "value": "string | null (user input - input types and freeText)",
    "timestamp": "string (ISO 8601, when the decision was recorded)"
  },
  "resolution": {
    "method": "string (one of: direct, auto-approved, delegated)",
    "endpoint": {
      "type": "string (device for the direct device proof format)",
      "id": "string (opaque device identifier)"
    },
    "autoApproveRule": "string | null (rule description if auto-approved)",
    "delegatedTo": "string | null (delegate userId if delegated)",
    "delegatedAttestation": "ParticipationAttestation | null (nested)",
    "delegatedSignature": "SignatureInfo | null (same-Resolver ES256 signature over delegatedAttestation; delegated only)"
  },
  "signature": {
    "algorithm": "string (ES256 or EdDSA)",
    "value": "string (base64url-encoded)",
    "keyId": "string (enrolled device key ID for a direct device signature)"
  },
  "issuedAt": "string (ISO 8601 timestamp)"
}
```

### Required fields

Use the decision fields for the request type as described below. The following resolution fields depend on the method.

- `resolution.endpoint.type` and `resolution.endpoint.id` - required and nonblank for every method.
- `resolution.autoApproveRule` - required and nonblank for `auto-approved` only. Describe the rule that supplied the answer. It must be absent or null for `direct` and `delegated`.
- `resolution.delegatedTo` - required and nonblank when method is `delegated`. It must be absent or null for `direct` and `auto-approved`.
- `resolution.delegatedAttestation` - required for `delegated` so the Requester can check the chain. It must be absent or null for `direct` and `auto-approved`.
- `resolution.delegatedSignature` - required for `delegated` (see [Resolution methods](#resolution-methods)). It must be absent or null for `direct` and `auto-approved`.

### Decision field rules

- For `select`: `selectedOption` must match one of the request's `options[].key`
- For `multiselect`: `selectedOptions` must be a non-empty array of valid keys
- For input types (`text`, `number`, `date`, `datetime`, `signature`): `value` must be present
- If the selected option had `freeText: true`: `value` contains what the user typed
- New direct device answers carry only the applicable fields above and omit the others. Scalar free text travels in `value`, and signature input in `value` as base64 image data.
- `timestamp` must be after the request's `createdAt` and before `expiry` (if set)

### Signature

For direct answers with embedded device proof, `ParticipationAttestation.signature` is the device signature inside the inner attestation. It uses ES256 over the exact signed bytes described under [Attestation envelope](#attestation-envelope) below, with `keyId` naming the enrolled device key. Only ES256 and EdDSA are permitted for these signature fields; embedded device proof in this version uses ES256 only.

In the reference browser walkthrough, the inner signature value is an authentication marker. The Resolver signs the inner attestation. The marker supplies no device signature.

### Attestation envelope

Status responses carry the stored evidence as an envelope, not a bare attestation:

```json
{
  "innerAttestation": "ParticipationAttestation",
  "outerSignature": { "algorithm": "ES256", "keyId": "<Resolver JWKS kid>", "value": "base64url (Resolver signature)" },
  "issuedAt": "string (ISO 8601)",
  "deviceAttestation": "optional DeviceAttestation (see below)"
}
```

- `outerSignature` is the Resolver's signature over the canonical `innerAttestation`. Verify it against the Resolver's JWKS (see [Ceremonies](02-ceremonies.md#verification)). This is the baseline check every reader performs. The reference implementation serializes the inner model as compact UTF-8 JSON in model property order, omits nulls and escapes supplementary characters as uppercase UTF-16 surrogate pairs. Preserve field order and enum spelling. See the [worked example](examples/device-attestation.json).
- `selectedOption`, `selectedOptions`, and `value` beside the envelope in a status response are unsigned projections. Never treat them as the outcome; take the answer from the verified inner attestation (and embedded proof, when required).

#### DeviceAttestation (optional embedded device verification)

A direct device answer may also carry a sibling `deviceAttestation` (never inside `innerAttestation`, so readers that ignore it keep verifying the envelope exactly as before):

```json
{
  "signedInner": "base64url of UTF-8 JSON below",
  "outerSignature": { "algorithm": "ES256", "keyId": "<same Resolver JWKS kid>", "value": "base64url signature over the decoded signedInner bytes" }
}
```

Decoded `signedInner` is:

```json
{
  "payload": "base64url of the exact device-signed bytes",
  "signature": { "algorithm": "ES256", "keyId": "<opaque device id>", "value": "base64url device signature over the decoded payload bytes" },
  "publicKeyJwk": { "kid": "<same opaque device id>", "kty": "EC", "crv": "P-256", "use": "sig", "alg": "ES256", "x": "base64url (32 bytes)", "y": "base64url (32 bytes)" }
}
```

The decoded `payload` bytes are the exact UTF-8 JSON the client signed. The object includes `id`, `requestId`, `version` (`"1.0"`), `decision`, `resolution` (`method: "direct"`, `endpoint: { type: "device", id }`), and `issuedAt`, and omits the signature field. `decision.timestamp` and `issuedAt` are the same UTC instant. Every encoded value is unpadded base64url; every signature is ES256 (SHA-256, 64-byte P1363). Sign and verify the raw decoded bytes, never a re-serialisation.

1. Verify `deviceAttestation.outerSignature` over the decoded `signedInner` bytes with the same Resolver key used for the envelope. This endorses the enclosed device public key from enrollment.
2. Verify `signature` over the decoded `payload` bytes with `publicKeyJwk`.
3. Require `innerAttestation.signature.keyId`, `signedInner.signature.keyId`, and `publicKeyJwk.kid` to match `resolution.endpoint.id` in both signed copies.
4. Check that the algorithm and signature bytes inside `innerAttestation.signature` match the device signature inside the decoded `signedInner`.
5. Compare `id`, `requestId`, `version`, `decision` (including `timestamp`), `method`, `endpoint`, and `issuedAt` between the decoded payload and `innerAttestation`. Compare timestamps as instants.

Reject any mismatch, malformed encoding, or failed check. The Resolver also checks the answer against the pending request's allowed options and validity interval. The requester checks that `requestId` matches its expected request.

A worked example with synthetic keys is [device-attestation.json](examples/device-attestation.json). Check the expected request ID and verify the envelope, the Resolver endorsement and the original device signature. Successful verification establishes that the enrolled device key signed those exact bytes and the Resolver endorsed that key snapshot. It does not prove human identity, comprehension, protected presentation, exact-action review, or physical presence, and the device key can be correlated across recipients. An operation that requires device proof must reject a missing or invalid `deviceAttestation`; an outer-only answer remains acceptable only under an explicit lower-assurance policy and must not be relabelled as device proof. Embedded device proof is valid only on a `direct` result. It must not upgrade an automated or delegated result.

### Resolution methods

| Method | Meaning | Required fields |
|--------|---------|-----------------|
| `direct` | Resolver reports a direct response. Check device evidence separately. | Nonblank `endpoint.type`/`endpoint.id`; no rule or delegation fields |
| `auto-approved` | Matched a user-defined auto-approve rule | Nonblank `endpoint.type`/`endpoint.id` and nonblank `autoApproveRule`; no delegation fields |
| `delegated` | Answered by an authorised delegate on the same Resolver (see below) | Nonblank `endpoint.type`/`endpoint.id`, nonblank `delegatedTo`, `delegatedAttestation`, `delegatedSignature`; no `autoApproveRule` |

**Delegated profile (same Resolver, one hop).** No new method or transport is defined. For `delegated`, `resolution.delegatedAttestation` is a nested `ParticipationAttestation` for the same request: its method is `direct`, its endpoint is `{ "type": "browser", "id": "web:<delegatedTo>" }`, its `requestId` and `version` match the outer attestation, and its `decision` is identical to the outer decision, including `timestamp` as the same instant. The nested result carries no rule or delegation fields. `resolution.delegatedSignature` is an ES256 `SignatureInfo` whose `keyId` matches `outerSignature.keyId`; its value is the same Resolver's signature over the canonical serialisation of the nested attestation, using the serialisation described under [Attestation envelope](#attestation-envelope). Verify it against the same trusted Resolver JWKS key as `outerSignature`. Do not fetch another provider's keys for this profile, and do not accept a nested delegation chain. The outer signature covers all fields, including `delegatedSignature` and the nested attestation. Treat malformed delegated evidence, including invalid base64url or a signature of the wrong length, as invalid. This profile shows only that the same trusted Resolver signed the delegate's nested answer for this request. It does not prove the delegate's individual identity, and it is not cross-provider federation. Other delegation profiles remain future work.

#### Upgrade automated results

Use `auto-approved` for new results. Earlier .NET versions emitted `autoApproved`. The former Node.js type used `auto_approved`. Treat either historical form as automated if supported. Preserve the signed spelling through storage, status reads and verification. Never retry verification with another spelling. Reject unsupported methods and incomplete evidence.

1. Upgrade readers first, including every Resolver instance that reloads stored envelopes and every Requester that consumes them. Older .NET readers cannot parse `auto-approved`.
2. If a service both reads and writes these records, pause automated replies during the upgrade. Resume them only when all readers support the new spelling.
3. Once a new result has been stored, keep the compatible reader in any rollback build. A rollback to the old serializer cannot read that result. If necessary, pause automated replies while restoring compatible readers. Leave stored records unchanged.

The shared device example covers `direct` only. The legacy reference adapter does not reliably carry rule and delegation details. A verified outer signature over a well-shaped `direct` result bound to the expected `requestId` satisfies only a declared Resolver-trust direct policy; direct-device validation additionally requires valid embedded device evidence. Historical automated spellings are automated results, not direct, for policy checks. An unsigned or incomplete method label alone never qualifies, and unknown, inconsistent, unauthenticated or incomplete results must not drive action.

---

## RegistrationChallenge

Generated by the Requester to initiate registration. Deliberately minimal - the Resolver derives everything else from the Requester's published app-metadata.

```json
{
  "challengeId": "string (UUID v4)",
  "requesterAppId": "string (domain-based, e.g. 'pizza.example.com')",
  "expiresAt": "string (ISO 8601, short-lived - recommended 5 minutes)",
  "createdAt": "string (ISO 8601)"
}
```

All fields are required.

### Delivery

The challenge is encoded as a base64url JSON string and delivered via an `ohpp://` URI:

```
ohpp://register?challenge={base64url-encoded challenge JSON}
```

This URI must be presented as a tappable/clickable link. The user's OS routes it to their installed OHPP Client App. Additional delivery methods (QR code, NFC, copyable text) encode the same URI.

---

## RequesterAppMetadata

Published by every Requester at `https://{appId}/.well-known/ohpp/app-metadata`.

```json
{
  "appId": "string (must match the domain serving this file)",
  "name": "string (human-readable app name)",
  "icon": "string | null (URL to app icon)",
  "endpoints": {
    "registrationCallback": "string (relative path, e.g. '/ohpp/callback')",
    "resolutionCallback": "string | null (proposed, relative path, e.g. '/ohpp/resolution')"
  },
  "version": "string (protocol version supported)"
}
```

### Rules

- Must be served over HTTPS at exactly `/.well-known/ohpp/app-metadata`
- `appId` must match the serving domain (prevents hosting someone else's metadata)
- `registrationCallback` is a relative path - the Resolver constructs `https://{appId}{registrationCallback}`
- `resolutionCallback` (proposed for 1.1, optional) is a relative path the Resolver uses to notify the Requester the moment a request reaches a terminal state, so the Requester does not have to rely solely on polling. When absent, the Requester polls `participate_status` as today. See [Proposals: resolution webhook](05-proposals.md).
- Resolvers should cache with appropriate TTL (recommended 24 hours)

---

## RegistrationResponse

Sent by the Resolver to the Requester's registration callback.

```json
{
  "challengeId": "string (references the original challenge)",
  "resolverBaseUrl": "string (Resolver's base URL for discovery)",
  "userId": "string (opaque user identifier on this Resolver)",
  "accessToken": "string (opaque Bearer token for future requests)",
  "registrationId": "string (UUID v4)",
  "createdAt": "string (ISO 8601)"
}
```

All fields are required.

After receiving this, the Requester stores `resolverBaseUrl`, `userId`, and `accessToken` per user. If the Resolver returns 401 on a future request, the Requester must re-register.

---

## ResolutionNotification (proposed)

> Status: proposed for 1.1, optional. See [Proposals: resolution webhook](05-proposals.md). Not part of 1.0. Requesters and Resolvers that do not implement it fall back to polling `participate_status`, which remains the baseline mechanism.

Sent by the Resolver to the Requester's `resolutionCallback` (when the Requester published one) the moment a participation request reaches a terminal state. It is a lightweight signal - a doorbell that says "this request changed, go read it" - NOT the attestation itself.

```json
{
  "notificationId": "string (UUID v4, unique per delivery attempt group)",
  "registrationId": "string (the Requester's registration id on this Resolver)",
  "requestId": "string (the ParticipationRequest.id that changed)",
  "status": "string (one of: resolved, expired, cancelled)",
  "transactionId": "string | null (the request's transaction.id, if any)",
  "occurredAt": "string (ISO 8601, when the terminal transition happened)",
  "signature": {
    "algorithm": "string (ES256 or EdDSA)",
    "value": "string (base64url, over the payload minus this field)",
    "keyId": "string (references kid in the Resolver's JWKS)"
  }
}
```

### Rules

- The Resolver POSTs this to `https://{appId}{resolutionCallback}` for the owning Requester when a request it owns transitions to `resolved`, `expired`, or `cancelled`.
- The body carries NO decision, attestation, or personal data. On receipt the Requester fetches the outcome over its authenticated channel (`GET participate_status` / the attestation) and verifies the attestation signature against the JWKS, exactly as in the polling flow. The notification only removes the polling delay; it never becomes a source of truth.
- `signature` lets the Requester cheaply reject forged notifications before doing any work. It is verified against the Resolver's JWKS (the same keys used for attestations).
- Delivery is best-effort. The Resolver SHOULD retry with backoff and the Requester MUST NOT depend on it for correctness - polling remains the backstop. Handlers MUST be idempotent: the same `requestId` may be delivered more than once, and may arrive after the Requester already learned the outcome by polling.

---

## ServiceMetadata

Published by every Resolver at `/.well-known/ohpp/metadata`. This is one of the two fixed endpoints in the protocol.

```json
{
  "name": "string (service name)",
  "protocolVersion": {
    "min": "string (e.g. '1.0')",
    "max": "string (e.g. '1.3')"
  },
  "endpoints": {
    "participate": "string (URL for submitting requests)",
    "participate_status": "string (status URL template containing {requestId})",
    "keys": "string (URL to JWKS public keys)",
    "federation": "string | null (URL for forwarded requests, null if unsupported)"
  }
}
```

### Rules

- `/.well-known/ohpp/metadata` is fixed - all other URLs come from this document
- Requesters must perform discovery before any operation
- Requesters should cache with appropriate TTL
- `protocolVersion` defines the supported range - Requesters pick a version within it
- If the desired version falls outside the range, select a [mutually supported version](04-versioning.md#requester-picks-a-version) only when it preserves all required semantics. Otherwise stop with a version mismatch.

---

## PublicKeySet (JWKS)

Served at the URL from `endpoints.keys`.

```json
{
  "keys": [
    {
      "kty": "string (EC or OKP)",
      "kid": "string (matches outerSignature.keyId)",
      "alg": "string (ES256 or EdDSA)",
      "use": "sig",
      "crv": "string (P-256 or Ed25519)",
      "x": "string (base64url)",
      "y": "string | null (base64url, EC only)"
    }
  ]
}
```

Follows RFC 7517 (JSON Web Key Set). Multiple keys supported for rotation. Old keys are retained during rotation for verifying existing attestations.

---

## Next

- [Ceremonies →](02-ceremonies.md)
- [Security →](03-security.md)
- [Versioning →](04-versioning.md)
