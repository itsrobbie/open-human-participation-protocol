# Test your OHPP implementation

Can two different Requesters read the same signed reply and agree on what happened? This exercise checks five exchanges with the Node.js and .NET SDKs. It covers an OHPP 1.0 profile using ES256. A profile identifies the particular features being tested.

## Run the comparison

Install Git, GNU Make, Python 3.12, Node.js 24 with npm and the .NET 8 SDK. Run the command below from the protocol repository root. Each run fetches pinned commits of both SDKs and World into a temporary directory and installs build dependencies. You can [use adjacent checkouts](../06-getting-started/05-development.md#running-tests) for the Git fetches. The exercise uses synthetic accounts and local keys. It needs neither a phone nor a running server.

```sh
make conformance
```

The suite reads the [published replies](examples/conformance.json) and generates another set with [Alternate](https://github.com/ohpp-org/world/tree/main/demo/interop/alternate/), a separate Resolver implementation. Both SDKs check the replies against the original requests and the public keys for that run. A failing check returns a nonzero exit status.

If you are writing a **Requester**, start with the published replies. Use the table below as your expected results. Verify the evidence before exposing a decision to the rest of your application. Repeat with a different expected request ID. Even a correctly signed answer must fail that check.

If you are writing a **Resolver**, use your own client or test harness to produce the five replies below, then [check your own output](#check-your-own-output). You can use any language and any internal client transport.

## Compatibility matrix

Each row describes a separate request to Alternate. The keys `blue` and `green` are arbitrary option identifiers in this exercise. The two rightmost columns show what the Requester should accept under stricter policies.

| Case | Question | Signed answer | Reported method | Direct only | Device proof required |
| --- | --- | --- | --- | --- | --- |
| `direct-select` | `select` | `blue` | Direct, with device proof | Accept | Accept |
| `direct-multiselect` | `multiselect` | `["blue","green"]` | Direct, with device proof | Accept | Accept |
| `direct-text` | `text` | `café` | Direct, with device proof | Accept | Accept |
| `automatic-select` | `select` | `green` | Automatic rule | Refuse | Refuse |
| `delegated-select` | `select` | `blue` | One delegate on the same Resolver | Refuse | Refuse |

Both readers should accept all five replies when the Requester allows the reported method. When required evidence is unavailable, stop. For example, a valid rule signature cannot satisfy a request for a direct device reply. A provider-specific preference for Face ID adds no biometric claim to the signed result.

| Implementation | Checked here | Limits |
| --- | --- | --- |
| Node.js and .NET Requesters | Read the same five ES256 replies and apply the evidence policies above | Other algorithms are outside this comparison. See [SDK support](../06-getting-started/02-integrate-requester.md#sdk-support). |
| Alternate Resolver | Produce fresh replies with its own state, keys, local rule and delegation | Synthetic users and software keys. This baseline exercise covers only the five cases above. |
| Reference Resolver | Separate [provider substitution](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) with one Insurance question and [participation choices](../06-getting-started/01-quick-start.md#try-participation-choices-with-marketplace) in Marketplace | This suite does not run the five cases against the reference Resolver. |
| Other implementations | Run the same check with your own synthetic capture | No unaffiliated implementation has been tested here. |

## Cross-provider evidence

The optional [cross-provider delegated profile](01-message-schemas.md#cross-provider-delegated-profile) has separate offline evidence cases. The five baseline vectors above still compare Node.js and .NET. The cross-provider cases apply to the opt-in Node.js verifier and use a second origin and independent ES256 keys.

| Input | Expected result |
| --- | --- |
| Both signatures verify, the retained parent and child bindings match, and the Requester allows forwarding | Accept as delegated |
| Valid signatures with a different parent ID or a different child ID from the retained grant | Refuse |
| A child envelope submitted by itself for the parent request | Refuse |
| Forwarded evidence under a direct-only or device-required policy, or with a baseline reader | Refuse |

See the [Node.js SDK](https://github.com/ohpp-org/sdk-node/blob/main/README.md#verify-a-forwarded-select-response) for verification steps. Use `#/$defs/CrossProviderEnvelope` in the [schema](schemas/ohpp-1.0.schema.json) for structural checks. In a separate [local demonstration](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers), Alternate forwarded one `select` to the reference Resolver's browser path. The Node.js Requester verified both signatures and recorded one booking across repeated reads. The walkthrough also covers explicit relinking. Offline evidence checks do not exercise the forwarding transport or grant lifecycle. Adoption by unrelated providers and readers requires separate evidence.

## Check your own output

1. Create a new request for each case. Use version `1.0`, a distinct lowercase UUID and the registered app and user. Offer the two keys `blue` and `green` on each choice request. Keep the original request for comparison.
2. Obtain each answer through your implementation. For direct cases include [device evidence](01-message-schemas.md#deviceattestation-optional-embedded-device-verification). For the others include the [rule description or signed delegation](01-message-schemas.md#resolution-methods).
3. Fetch the public key set from the Resolver's advertised keys endpoint. Save each resolved status body alongside the corresponding original request. Preserve the signed bytes, JSON property order and timestamp spellings.
4. Use the [complete example](examples/conformance.json) as a template. Set `BUNDLE` to an absolute path or a path relative to the protocol root. Your capture replaces the fresh Alternate replies. The published examples still run.

```sh
make conformance BUNDLE=/path/to/replies.json
```

The file is a **test fixture**. Its top-level `jwks` contains the public key set. Its `cases` array contains five objects, each with the exact `name` from the table, the original `request` and the full `status` response including `attestation`. Do not include registration secrets, private keys or real personal data.

Only use bundled keys in a controlled test. Anyone can generate a key and sign a fixture. In a real exchange the Requester determines the trusted Resolver independently from its registration and [discovers its keys](02-ceremonies.md#verification). It checks the signed inner decision against the outstanding request and applies its own rules before acting.

## Validate individual messages

Download the [JSON Schema](schemas/ohpp-1.0.schema.json) and use a Draft 2020-12 validator with format checks enabled. Select the definition for the message you are reading, for example `#/$defs/ParticipationRequest` or `#/$defs/StatusResponse`. Other definitions cover discovery, registration, public keys and signed evidence.

The schema describes message structure for all seven question types. It cannot tell whether a key is trusted, a signature is valid, a selected option was offered in another message or the person saw a particular screen. Keep those checks separate. See the [message rules](01-message-schemas.md) and [verification ceremony](02-ceremonies.md#verification).

## What a pass means

A pass establishes agreement on these signed examples with these readers. It does not test a provider's live HTTP endpoints, certify an implementation, establish human presence or guarantee compatibility with every client. Record the repository revision, provider version and cases run when sharing results.
