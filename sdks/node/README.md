# OHPP Requester SDK for Node.js

Use `@ohpp/sdk` to ask for participation from a JavaScript or TypeScript service. The package provides ES modules. The [Pizza demo](../../demo/mock-apps/node/pizza/) shows a local integration.

## Build from this checkout

Run from the repository root with Node.js and npm. The development container uses Node 20.

```sh
npm ci --prefix sdks/node
make build-node-sdk
make test-unit-node-sdk
```

See the [package entry points](package.json) and [public exports](src/index.ts). From a separate test project you can install the built directory with `npm install /path/to/open-human-participation-protocol/sdks/node`.

Use `ResolutionMethod` for new messages. Write `auto-approved` for an automated reply. When reading `innerAttestation.resolution.method`, handle `auto-approved`, `autoApproved` and `auto_approved` as automated. Older signed records retain their original spelling. Do not replace historical cases in a reader with a single check for the new spelling. For a human-only action require `direct` and the necessary evidence. See the [upgrade order](../../docs/04-specification/01-message-schemas.md#upgrade-automated-results).

## Connect a service

`sendRequest` checks the selected protocol version against the advertised range. Compare the signed version and answer to the original request after verification. [Check the same five exchanges in both SDKs](../../docs/04-specification/06-conformance.md).

1. Create [client options](src/domain/config.ts) with your app ID, name, base URL, callback path, Resolver URL and a [credential store](src/domain/interfaces.ts).
2. Expose the metadata and registration callback described in the [Requester guide](../../docs/06-getting-started/02-integrate-requester.md). Express users can import `ohppAppMetadataMiddleware` and `ohppCallbackMiddleware` from `@ohpp/sdk/express`.
3. Use [OhppRequesterClient](src/services/ohpp-requester-client.ts) to call `sendRequest`. Store the returned request ID and the original question. Use `getStatus` to poll or `cancelRequest` to withdraw the question.
4. Match the signed result to the expected request and evaluate the method and answer before applying any effect. `getStatus(requestId, userId, { requireDirect: true })` polls and fails closed unless the verified signed method is `direct`; call `verifyAttestation(envelope, { expectedRequestId, requireDirect })` when checking an envelope directly. These options check the Resolver-signed method only, not device evidence or the person's identity. If you require device evidence, call `verifyDeviceAttestation(envelope, expectedRequestId)` and require a valid result. Request IDs match by UUID value across hyphenated/compact spellings, case-insensitively; opaque IDs must match exactly. By default, a `delegated` result requires nested direct evidence signed by the same Resolver. Preserve the original Resolver binding through verification.

[Response format](../../docs/04-specification/01-message-schemas.md#attestation-envelope) · [Signed example](../../docs/04-specification/examples/device-attestation.json) · [.NET SDK](../dotnet/README.md)

## Verify a forwarded select response

For a one-hop browser response from a second Resolver, use the `ohpp-cross-provider-1` profile. Configure the second Resolver's distinct HTTPS origin independently. Retain the original request ID, the child request ID and the delegate's account ID from the forwarding grant before accepting a response.

```ts
const crossProvider = { resolverUrl: trustedRemoteOrigin, requestId: childId, delegatedTo };
const status = await client.getStatus(parentId, userId, { crossProvider });
const verification = await client.verifyAttestation(envelope, {
  expectedRequestId: parentId,
  crossProvider,
});
```

The opt-in accepts only this profile for resolved results. It checks both ES256 signatures with independent Resolver keys and binds the single choice and its timestamp to the parent request and direct browser response. Direct-only and device-required policies refuse this profile. Before acting, check the original deadline, offered option and any application rules for the effect. The result relies on the home Resolver's forwarding record and the remote Resolver's signed account assertion.
