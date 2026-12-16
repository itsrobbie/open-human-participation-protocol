# Message schemas

This section defines the JSON message formats exchanged between protocol participants. All messages use JSON (RFC 8259) and are transmitted over HTTPS.

---

The interoperable 1.0 exchange uses registration, discovery, typed requests, authenticated polling and an ES256 Resolver-signed envelope. A Resolver can report a direct answer or an answer supplied by a user rule. Rule setup and authorisation belong to the provider. Embedded device verification and same-Resolver one-hop delegation have separate evidence rules. Support for either profile depends on the peers. The client-to-Resolver interface is provider-specific.

These are annotated JSON templates. Use the [specification index](README.md) for the signed example and implementation notes.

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
      "freeText": "optional boolean (default false)",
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
  "masked": "optional boolean (default false)",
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
- `transaction` - groups related requests by a Requester-generated UUID. Use the same `id` on each related request and supply a human-readable `label` on the first if available. The Resolver passes it through for display, logging or filtering. Each request retains its own lifecycle and result.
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
| `date`, `datetime` | No portable numeric bound defined | No portable numeric bound defined |
| `multiselect` | Minimum selections | Maximum selections |
| `signature` | N/A | N/A |
| `freeText` option | Minimum character length | Maximum character length |

All validation is client-side UX guidance. Requesters must validate returned values independently. `pattern` uses ECMAScript regex flavour for cross-platform compatibility.

---

### Reference implementation limits

The current direct device parser accepts one answer field with a timestamp. A choice plus free text is not portable on this path. Ask a separate text question when both inputs matter. The reference device mapper uses `action.rationale` with a legacy top-level fallback. Its client transport maps `transaction.id` and `transaction.label` to `transactionId` and `transactionLabel`. These names are specific to that transport. The Flutter signature input currently supplies a placeholder. Do not use it as evidence of a captured handwritten signature.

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
    "value": "string (base64url signature or provider marker, see below)",
    "keyId": "string (opaque identifier, enrolled device key ID for device proof)"
  },
  "issuedAt": "string (ISO 8601 timestamp)"
}
```

### Required fields

Use the decision fields for the request type as described below. The following resolution fields depend on the method.

- `resolution.endpoint.type` and `resolution.endpoint.id` - required and nonblank for every method.
- `resolution.autoApproveRule` - required and nonblank for `auto-approved` only. Describe the rule that supplied the answer. It must be absent or null for `direct` and `delegated`.
- `resolution.delegatedTo` - required and nonblank when method is `delegated`. It must be absent or null for `direct` and `auto-approved`.
- `resolution.delegatedAttestation` - required for same-Resolver `delegated` so the Requester can check the chain. It must be absent or null for `direct` and `auto-approved`.
- `resolution.delegatedSignature` - required for same-Resolver `delegated` (see [Resolution methods](#resolution-methods)). It must be absent or null for `direct` and `auto-approved`.

### Decision field rules

- For `select`: `selectedOption` must match one of the request's `options[].key`
- For `multiselect`: `selectedOptions` must be a non-empty array of valid keys
- For input types (`text`, `number`, `date`, `datetime`, `signature`): `value` must be a string in the format shown in the input types table
- If the selected option had `freeText: true`: `value` contains what the user typed
- New direct device answers carry only the applicable fields above and omit the others. Scalar free text travels in `value`, and signature input in `value` as base64 image data.
- `timestamp` must be after the request's `createdAt` and before `expiry` (if set)

### Signature

For a direct answer with embedded device proof, the inner `signature` holds the device's ES256 signature and enrolled key ID. The signature covers the original device payload, as described below.

Resolver-signed answers without device proof still carry the inner `signature` object. Its fields can be provider markers. For example, the reference Resolver uses `identity-provider-authenticated` for browser responses, `provider-rule-attested` for rule responses and `provider-delegated-attested` for the outermost delegated record. The marker and key identifier are covered by the Resolver signature. Readers verify `outerSignature` and applicable profile signatures. Marker text carries no cryptographic assurance and its spelling is provider-specific.

### Attestation envelope

A resolved status response carries the stored evidence as an envelope.

```json
{
  "innerAttestation": "ParticipationAttestation",
  "outerSignature": { "algorithm": "ES256", "keyId": "<Resolver JWKS kid>", "value": "base64url (Resolver signature)" },
  "issuedAt": "string (ISO 8601)",
  "deviceAttestation": "optional DeviceAttestation (see below)"
}
```

The Resolver signs the canonical `innerAttestation` bytes with the key identified by `outerSignature.keyId`. The envelope's own `issuedAt` is the packaging time and lies outside that signature. The signed `issuedAt` is inside `innerAttestation`. Status and its convenience copies of the decision lie outside the signature. Read the decision only from the verified inner record.

#### Canonical signed JSON

Use the following serialization for `outerSignature` and for the detached `delegatedSignature` over the nested attestation. Encode compact JSON as UTF-8 without a byte order mark, indentation or a final newline. Use the wire names and order in this table, recursively. Omit absent or null optional members. Preserve the order of array items, the exact string values and the case of method and algorithm names. Carry this property order through the status response so readers that preserve received order reconstruct the same bytes.

| Object | Member order |
| --- | --- |
| `ParticipationAttestation`, including a nested one | `id`, `requestId`, `version`, `decision`, `resolution`, `signature`, `issuedAt` |
| `decision` | `selectedOption`, `selectedOptions`, `value`, `timestamp` |
| `resolution` | `method`, `endpoint`, `autoApproveRule`, `delegatedTo`, `delegatedAttestation`, `delegatedSignature` |
| `endpoint` | `type`, `id` |
| `signature` or `delegatedSignature` | `algorithm`, `value`, `keyId` |

Escape quote and backslash as `\"` and `\\`. Use `\b`, `\t`, `\n`, `\f` and `\r` for those control characters and uppercase hexadecimal in other Unicode escapes. Ordinary printable BMP characters such as `é` and ASCII punctuation such as `<>&'` use literal UTF-8. Encode a supplementary character as two uppercase UTF-16 escapes, high surrogate first. For example, the worked example signs the JSON string `"café \uD83C\uDF55"`. The reference uses .NET's relaxed JSON encoder. That encoder also escapes blocked BMP characters, including C0 and C1 controls without a short escape, separators other than ASCII space, private-use and unassigned characters. The Node reader compacts the parsed object in received order using JavaScript JSON string escaping and rewrites supplementary characters to uppercase surrogate escapes. The serializers can produce different bytes for blocked BMP characters and some control escapes. Signature verification for those strings depends on the reader and writer pair.

For new common-profile writers, use UTC signed timestamps as `YYYY-MM-DDTHH:mm:ss[.fffffff]+00:00`. Include a fraction only when nonzero, with up to seven digits and trailing zeros removed. For example, `2026-12-01T09:30:00.1234+00:00`. Emit the signed timestamp spelling in the envelope. A reader should preserve that spelling when reconstructing signed bytes. When comparing verified timestamps for linkage or expiry, compare instants with the available precision. The unsigned envelope time and the device's raw signed JSON have their own wire spellings.

Sign the resulting bytes directly using ECDSA P-256 with SHA-256. Encode the 64-byte IEEE P1363 signature (`r` followed by `s`, each a 32-byte unsigned big-endian integer) as unpadded base64url. Verify using the key from the registered Resolver's [JWKS](#publickeyset-jwks). Only those bytes enter the signature, with no JSON wrapper or JWS header. Some legacy JavaScript signers used literal supplementary characters. The Node reader also accepts that encoding. Treat it as reader compatibility.

An independently written reader can reproduce the bytes of the [signed device example](examples/device-attestation.json) by applying this table to `attestation.innerAttestation`. The optional device layer uses the exact encoded bytes below.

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

The decoded `payload` bytes are the exact UTF-8 JSON the client signed. The object includes `id`, `requestId`, `version` (`"1.0"`), `decision`, `resolution` (`method: "direct"`, `endpoint: { type: "device", id }`), and `issuedAt`, and omits the signature field. `decision.timestamp` and `issuedAt` are the same UTC instant. Every encoded value is unpadded base64url and every signature is ES256 (SHA-256, 64-byte P1363). Decode using the URL-safe alphabet and reject encodings that differ when re-encoded without padding. Sign and verify the raw decoded bytes.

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

**Optional delegated profile (same Resolver, one hop).** For `delegated`, `resolution.delegatedAttestation` is a nested `ParticipationAttestation` for the same request: its method is `direct`, its endpoint is `{ "type": "browser", "id": "web:<delegatedTo>" }`, its `requestId` and `version` match the outer attestation, and its `decision` is identical to the outer decision, including `timestamp` as the same instant. The nested result carries no rule or delegation fields. `resolution.delegatedSignature` is an ES256 `SignatureInfo` whose `keyId` matches `outerSignature.keyId`; its value is the same Resolver's signature over the canonical serialisation of the nested attestation, using [canonical signed JSON](#canonical-signed-json). Verify it against the same trusted Resolver JWKS key as `outerSignature`. Do not fetch another provider's keys for this profile, and do not accept a nested delegation chain. The outer signature covers all fields, including `delegatedSignature` and the nested attestation. Treat malformed delegated evidence, including invalid base64url or a signature of the wrong length, as invalid. This profile shows only that the same trusted Resolver signed the delegate's nested answer for this request. The delegate's individual identity is outside this profile's assurance.

#### Cross-provider delegated profile

`ohpp-cross-provider-1` is an opt-in OHPP 1.0 profile for one forwarded `select` with a direct browser reply and separate ES256 signing keys. The baseline schema and same-Resolver readers retain their existing rules.

The home Resolver's normal resolved status carries an envelope whose signed inner record uses the original parent `requestId` and version `1.0`. It copies the remote inner decision exactly, including its timestamp. The parent resolution has these members in this order.

| Member | Value |
| --- | --- |
| `method` | `delegated` |
| `endpoint` | Copy of the remote inner `resolution.endpoint` |
| `delegatedTo` | The delegate's registered user ID at the remote Resolver |
| `forwarded` | An object with `profile`, `resolver`, `requestId`, `attestation` in that order |

In `resolution.forwarded`, `profile` is `ohpp-cross-provider-1`, `resolver` is the admitted remote HTTPS origin (for example `https://resolver:8443`), and `requestId` is the distinct child ID. `attestation` is the full, unmodified child envelope. Preserve its property order, values and timestamp spellings when signing and reading the parent. Apply the [canonical signed JSON rules](#canonical-signed-json) with the resolution and forwarding member orders above. The home signature covers the forwarded envelope. Verify the remote signature over its own inner record.

The child uses version `1.0`, the child request ID, method `direct` and endpoint `{ "type": "browser", "id": "web:<delegatedTo>" }`. Both signed decisions contain the same single `selectedOption` and timestamp. The profile excludes `delegatedAttestation`, `delegatedSignature`, rule evidence, device evidence and further forwarding. Verify both signatures and bind the result to the retained [forwarding record](02-ceremonies.md#verification).

#### Upgrade automated results

Use `auto-approved` for new results. The Node reader also recognises `autoApproved` and `auto_approved`. The .NET reader recognises `autoApproved`. Treat supported historical forms as automated. Preserve the signed spelling through storage, status reads and verification. Never retry verification with another spelling. Reject unsupported methods and incomplete evidence.

1. Upgrade readers first, including every Resolver instance that reloads stored envelopes and every Requester that consumes them. Older .NET readers cannot parse `auto-approved`.
2. If a service both reads and writes these records, pause automated replies during the upgrade. Resume them only when all readers support the new spelling.
3. Once a new result has been stored, keep the compatible reader in any rollback build. A rollback to the old serializer cannot read that result. If necessary, pause automated replies while restoring compatible readers. Leave stored records unchanged.

A verified `direct` result bound to the expected request can satisfy a Requester policy that trusts the Resolver's report of the method. A device-required policy also requires the embedded proof checks. Unknown methods and incomplete or inconsistent evidence cannot satisfy either policy.

---

## RegistrationChallenge

Generated by the Requester to initiate registration. The Resolver derives the callback destination from the Requester's published app-metadata.

```json
{
  "challengeId": "string (UUID v4)",
  "requesterAppId": "string (domain-based, e.g. 'pizza.example.com')",
  "expiresAt": "string (ISO 8601, short-lived - recommended 5 minutes)",
  "createdAt": "string (ISO 8601)"
}
```

All fields are required. `challengeId` is a UUID v4, commonly written as 32 hexadecimal digits by the SDKs. A hyphenated UUID also works. Echo the original challenge ID spelling in the callback. This compatibility rule applies to challenge IDs. Participation requests use the canonical lowercase hyphenated UUID.

### Delivery

Encode the challenge using unpadded base64url of the UTF-8 JSON and deliver it in an `ohpp://` URI.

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
- `registrationCallback` is a path starting at the Requester's domain root. Resolve it on `https://{appId}` and enforce the same HTTPS origin throughout delivery.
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

After validating the callback, the Requester stores `resolverBaseUrl`, `userId`, `accessToken` and `registrationId` together for the local account. A later 401 requires re-registration.

---

## StatusResponse

An authenticated status read returns the current lowercase `status`. Only `resolved` carries an actionable candidate, subject to verification. A resolved response has this shape.

```json
{
  "status": "resolved",
  "requestId": "optional canonical UUID",
  "attestation": "AttestationEnvelope",
  "selectedOption": "optional unsigned projection",
  "selectedOptions": ["optional unsigned projection"],
  "value": "optional unsigned projection"
}
```

The reference Resolver omits the top-level `requestId` on status reads. If a Resolver includes it, it must match the polled ID. Always bind the signed `innerAttestation.requestId` to the original request. `pending`, `expired` and `cancelled` supply no decision. Read the [status and cancellation rules](02-ceremonies.md#polling-and-status) for the submission response and lifecycle.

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
    "participate": "string (same-origin URL or root-relative path for submitting requests)",
    "participate_status": "string (same-origin URL or root-relative path template containing {requestId})",
    "keys": "string (same-origin URL or root-relative path to JWKS)",
    "federation": "string | null (reserved, unused by the opt-in cross-provider profile)"
  }
}
```

### Rules

- Fetch `/.well-known/ohpp/metadata` on the registered Resolver origin. Resolve the advertised endpoint paths as described in [Ceremonies](02-ceremonies.md#discovery).
- Requesters must perform discovery before any operation
- Requesters should cache with appropriate TTL
- `protocolVersion` defines the supported range - Requesters pick a version within it
- Apply the [version selection and validation rules](04-versioning.md#requester-picks-a-version) before submission.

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

Follows RFC 7517 (JSON Web Key Set). The common profile uses an EC P-256 signing key with `alg: "ES256"`, `use: "sig"` and unpadded base64url `x` and `y` coordinates of 32 bytes each. Use distinct key IDs when publishing multiple keys. See [key rotation](03-security.md#key-rotation) for historical verification.

---

## Next

- [Ceremonies →](02-ceremonies.md)
- [Security →](03-security.md)
- [Versioning →](04-versioning.md)
