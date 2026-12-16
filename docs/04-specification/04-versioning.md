# Versioning

## Version format

A version is a string of the form `MAJOR.MINOR`. Each component is an unsigned decimal integer in the range 0 through 2147483647. Use ASCII digits and no leading zeroes except for `0` itself. For example, `1.0` and `1.10` are valid. `01.0`, `1.0.0` and `1.0-beta` are invalid. Compare the pair numerically, so `1.10` is later than `1.2`.

The common exchange documented here uses `1.0`. Other versions in examples illustrate range selection.

---

## What each part means

A **major** version changes the ceremony, removes fields, changes semantics or alters the security model in a way that breaks existing peers.

A **minor** version can add optional fields, input types or resolution methods while preserving the previously agreed feature set.

---

## How version negotiation works

### Resolver advertises its range

Every Resolver publishes a supported version range in `/.well-known/ohpp/metadata`:

```json
{
  "protocolVersion": {
    "min": "1.0",
    "max": "1.3"
  }
}
```

This example advertises 1.0 through 1.3 inclusive. Require two well-formed bounds with the same major and with the minimum at or below the maximum.

### Requester picks a version

The Requester includes its selected version in every `ParticipationRequest`. Before sending, check that it is well formed, is a supported 1.x version for a 1.x implementation and falls in the advertised range. If choosing from available versions, select one both peers support and that preserves the required semantics. If the caller or configuration already selected a version, send that version unchanged or report a mismatch. A failed compatibility check must stop submission.

### Resolver validates

Check the submitted version against the configured range before persisting or routing the request. Reject malformed and out-of-range versions with a version mismatch error. A 1.0-only implementation advertises `min` and `max` as `"1.0"`. A successful signed result carries the same version as the request. The Requester verifies that binding before using the decision.

Both Requester SDKs check the advertised interval before sending. The reference Resolver and Alternate both advertise and accept only `1.0`. The server SDK supports a configurable range for other implementations. Only advertise versions your signers can return. The [signed test cases](06-conformance.md) exercise `1.0` only.

---

## Forward compatibility rules

### Minor version differences

Select a version both peers support. A Resolver advertising only 1.0 cannot accept a 1.2 request under these rules.

Within an agreed version, a reader can ignore an unfamiliar optional field only when doing so preserves the signed meaning and what the Requester permits. For example, omitting a display hint may leave all choices intact. Omitting a requirement for a particular kind of evidence could change whether the service is allowed to act.

Optional envelope or transport fields can be ignored under that rule. Fields in the signed inner record must remain verifiable under the agreed signature format. A sender cannot assume that a reader that reconstructs the known model will verify a new signed member.

A future critical requirement needs a mechanism that prevents an unaware peer from completing the exchange. An optional field, an ignorable header or a version number alone cannot meet that requirement. See the [evidence and transport proposals](05-proposals.md#evidence-requirements-and-strict-transport-future-work).

### Major version differences

No forward compatibility. A 1.x Resolver cannot process a 2.x request, and vice versa. Hard fail with a version mismatch error.

---

## What triggers a major version

- Removing a required field
- Changing the meaning of an existing field
- Adding a required field with no default
- Changing ceremony flow (new mandatory steps)
- Changing the signature scheme requirements
- Altering the discovery mechanism

---

## What fits in a minor version

- Adding a new optional field to any message
- Adding a new input type (e.g., `range`, `file`)
- Adding a new resolution method
- Adding a new endpoint to ServiceMetadata
- Extending validation options
- Adding new keyboard hints

---

## Client App type fallback

A compatible provider/client pair may simplify the display or offer text input for an unfamiliar type only when it preserves the question and the expected answer semantics. Indicate any simplified display to the user. If the type cannot be rendered faithfully or the answer cannot be represented as required, leave it unanswered and report the capability limit. The Requester still validates the reply against the original type.

The seven published input types are part of 1.0. A list of types in the specification or a version match does not establish the supported combinations for a particular provider, client or evidence profile.

---

## Next

- [Message Schemas →](01-message-schemas.md)
- [Ceremonies →](02-ceremonies.md)
- [Security →](03-security.md)
- [Proposals →](05-proposals.md)
