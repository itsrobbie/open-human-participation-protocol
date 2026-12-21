# OHPP specification

**Baseline message version: `1.0`** · [Messages](01-message-schemas.md) · [Ceremonies](02-ceremonies.md) · [Security](03-security.md) · [Versioning](04-versioning.md)

These four chapters define the public exchange between a Requester and a Resolver. Read the chapters from the same Git revision. Use the [proposals](05-proposals.md) to follow design work. A proposal, demonstration or SDK convenience method does not add a requirement to the baseline.

## Trace one exchange

| Step | What to implement | Where to look |
| --- | --- | --- |
| 1. Link an account | The Requester generates a challenge. The Resolver reads `/.well-known/ohpp/app-metadata` at the Requester's domain and sends the registration response to the advertised callback. | [Registration](02-ceremonies.md#registration) |
| 2. Discover the service | The Requester reads `/.well-known/ohpp/metadata` at the registered Resolver. Use the published endpoint templates. | [ServiceMetadata](01-message-schemas.md#servicemetadata) |
| 3. Ask | Send a typed question. Retain the original request, its ID, the registration and the evidence your application requires. | [ParticipationRequest](01-message-schemas.md#participationrequest) |
| 4. Follow the request | Use the returned ID to poll the registered Resolver. Pending, expired and cancelled states supply no decision. | [Status and cancellation](02-ceremonies.md#polling-and-status) |
| 5. Verify | Check the signed response against the expected ID and keys, then apply your policy to the signed decision and method. | [Verification](02-ceremonies.md#verification) · [Device evidence](01-message-schemas.md#deviceattestation-optional-embedded-device-verification) |

The client connection, device enrollment and local confirmation mechanism belong to the provider. The Requester owns the consequences of the answer. An option called `confirm` has no special meaning to OHPP.

## Check an implementation

[Run the conformance suite](06-conformance.md) with the [five signed exchanges](examples/conformance.json) or your own test data. The [JSON Schema](schemas/ohpp-1.0.schema.json) covers message structure. The [compatibility matrix](06-conformance.md#compatibility-matrix) shows which combinations have been exercised.

## Read the examples correctly

The message tables and field rules define the shape of the data. Some JSON blocks show type descriptions such as `"string (UUID v4)"`. Those blocks are templates. The [Requester walkthrough](../06-getting-started/02-integrate-requester.md) uses concrete sample values. Generate fresh identifiers and times for a live exchange.

The [signed example](examples/device-attestation.json) is a machine-readable test vector with synthetic public keys. Its top-level `jwks` and `attestation` package test inputs together. Only the envelope belongs in the attestation part of a status response. A live Requester discovers the keys independently at the selected Resolver.

To check an implementation, start with that file. Expect the signed request ID `22222222-2222-4222-8222-222222222222` and the text `café 🍕`. Check the Resolver signature on the inner attestation, the Resolver endorsement of the device evidence, and the enrolled device signature over the decoded payload bytes. The last two checks apply when the envelope includes device evidence. Preserve the bytes through storage and transport. Reordering JSON properties can break verification even if the parsed values compare equal.

## Interoperability limits in this revision

- **Body format.** Send the request object directly. The reference Resolver also accepts the older single string field `payload` used by the .NET client. The Node.js client sends the object.
- **Endpoint layout.** Both SDKs use the registered Resolver origin and discovered paths. Keep the cancel path beside the status path as described in [Ceremonies](02-ceremonies.md#polling-and-status).
- **Verification.** The shared example uses ES256. Check [SDK differences](../06-getting-started/02-integrate-requester.md#sdk-support) before relying on other algorithms. A direct method label alone does not supply device evidence. Check the signed method shape and apply your direct policy to the verified method; same-Resolver delegation requires the nested proof defined in [Resolution methods](01-message-schemas.md#resolution-methods).
- **Optional capabilities.** Check support for each input and method. The [local substitution example](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) exercises relinking with two compatible providers. The separate, opt-in [cross-provider delegated profile](01-message-schemas.md#cross-provider-delegated-profile) covers one forwarded `select` with two signing authorities. It is outside baseline OHPP 1.0. See [conformance](06-conformance.md#cross-provider-evidence) for the scope of the synthetic demo.
- **Stronger evidence.** The isolated lab and local SDK policies explore additional checks. There is no baseline wire requirement for a protected display, human identity or review of the exact action. See [evidence requirements](05-proposals.md#evidence-requirements-and-strict-transport-future-work).

[All documentation](../README.md) · [Run the reference system](../06-getting-started/01-quick-start.md)
