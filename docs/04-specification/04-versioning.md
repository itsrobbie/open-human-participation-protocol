# Versioning

## Version format

Examples using versions beyond 1.0 illustrate negotiation. The reference system uses 1.0. The builders use defaults or configuration, and checking that a version field exists does not enforce the full range rules below. Check compatibility before exchanging messages.

Protocol versions follow MAJOR.MINOR format (e.g., `1.0`, `1.2`, `2.0`).

---

## What each part means

**MAJOR** (breaking): New ceremony steps, removed fields, changed semantics, altered security model. Existing clients cannot operate without code changes.

**MINOR** (compatible): New optional fields, new input types, new resolution methods. Existing peers can keep using the previously agreed feature set.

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

This Resolver supports versions 1.0 through 1.3.

### Requester picks a version

The Requester includes a `version` field in every ParticipationRequest. It must choose a version within the Resolver's advertised range.

If the Requester wants to use 1.2 features and the Resolver supports 1.0-1.3: use version 1.2.

If the Requester wants to use 2.0 features and the Resolver supports 1.0-1.3: choose a mutually supported version only if it preserves all required semantics. Otherwise stop with a version mismatch.

### Resolver validates

The Resolver checks the `version` field. If it falls outside the supported range, the request is rejected with an error indicating version mismatch.

---

## Forward compatibility rules

### Minor version differences

Select a version both peers support. A Resolver advertising only 1.0 cannot accept a 1.2 request under these rules.

Within an agreed version, a reader can ignore an unfamiliar optional field only when doing so preserves the signed meaning and what the Requester permits. For example, omitting a display hint may leave all choices intact. Omitting a requirement for a particular kind of evidence could change whether the service is allowed to act.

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

This fallback applies to baseline display types when a simplified display preserves the meaning of the request.

If a Client App receives a request with a `type` it doesn't recognise (e.g., a 1.0 Client App gets a request using a 1.2 type):

- It should fall back to `text` input
- It must not reject the request
- It should indicate to the user that the display may be simplified

This allows new types to be deployed without requiring all Client Apps to update simultaneously.

The fallback does not extend to critical semantics. If seeing the request as plain text would change what the human is being asked to approve, or would hide a condition the sender requires, the Client App must not silently simplify it. That case belongs to the future critical-field handling in [Proposals](05-proposals.md#evidence-requirements-and-strict-transport-future-work), not to baseline text fallback.

---

## Practical version strategy

For OHPP 1.0:
- All types defined in this spec (`select`, `multiselect`, `text`, `number`, `date`, `datetime`, `signature`) are part of 1.0
- A future minor release could add optional fields and types
- Major version 2.0 will only happen if the ceremony structure or security model needs breaking changes

---

## Next

- [Message Schemas →](01-message-schemas.md)
- [Ceremonies →](02-ceremonies.md)
- [Security →](03-security.md)
- [Proposals →](05-proposals.md)
