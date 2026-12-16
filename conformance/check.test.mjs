import assert from 'node:assert/strict';
import { generateKeyPairSync, randomUUID, sign } from 'node:crypto';
import { test } from 'node:test';
import { checkBundle } from './check.mjs';

const { publicKey, privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
const keyId = 'synthetic-resolver';
const timestamp = '2025-01-01T00:00:01.000Z';

function evidence(method = 'auto-approved') {
  const name = method === 'direct' ? 'direct-select' : 'automatic-select';
  const request = {
    id: randomUUID(),
    version: '1.0',
    requester: { appId: 'requester.example' },
    validation: { userId: 'synthetic-user' },
    action: { summary: 'Choose a color' },
    type: 'select',
    options: [{ key: 'blue', label: 'Blue' }, { key: 'green', label: 'Green' }],
    createdAt: '2025-01-01T00:00:00.000Z',
    expiry: '2025-01-01T00:00:02.000Z',
  };
  const innerAttestation = {
    id: randomUUID(),
    requestId: request.id,
    version: '1.0',
    decision: { selectedOption: method === 'direct' ? 'blue' : 'green', timestamp },
    resolution: method === 'direct'
      ? { method, endpoint: { type: 'browser', id: 'web:synthetic-user' } }
      : {
          method,
          endpoint: { type: 'rule', id: 'synthetic-rule' },
          autoApproveRule: 'Choose green for color requests',
        },
    signature: { algorithm: 'ES256', value: 'c3ludGhldGlj', keyId },
    issuedAt: timestamp,
  };
  const status = { requestId: request.id, status: 'resolved', selectedOption: 'green' };

  // These rejection tests exercise one signed case. Complete positive bundles
  // are run by the conformance target using the shared provider captures.
  const otherNames = [
    'direct-select', 'direct-multiselect', 'direct-text', 'automatic-select', 'delegated-select',
  ].filter((other) => other !== name);
  const bundle = {
    jwks: { keys: [{ ...publicKey.export({ format: 'jwk' }), kid: keyId, alg: 'ES256', use: 'sig' }] },
    cases: [{ name, request, status }, ...otherNames.map((other) => ({ name: other }))],
  };

  function seal() {
    // The synthetic inner model contains only ASCII and has no null fields.
    const bytes = Buffer.from(JSON.stringify(innerAttestation));
    const value = sign('sha256', bytes, { key: privateKey, dsaEncoding: 'ieee-p1363' })
      .toString('base64url');
    status.attestation = {
      innerAttestation,
      outerSignature: { algorithm: 'ES256', keyId, value },
      issuedAt: timestamp,
    };
    return bundle;
  }

  return { request, status, innerAttestation, seal };
}

test('rejects a valid signature for a different request, even when the status omits its optional ID', async () => {
  const { request, status, seal } = evidence();
  request.id = randomUUID();
  delete status.requestId;
  await assert.rejects(checkBundle(seal()), /automatic-select.*signed request ID/);
});

test('rejects an answer outside the original request options', async () => {
  const { request, seal } = evidence();
  request.options[1] = { key: 'red', label: 'Red' };
  await assert.rejects(checkBundle(seal()), /automatic-select.*options/);
});

test('rejects a different signed decision despite a matching unsigned projection', async () => {
  const { innerAttestation, seal } = evidence();
  innerAttestation.decision.selectedOption = 'blue';
  await assert.rejects(checkBundle(seal()), /automatic-select.*signed decision/);
});

test('rejects a signed version outside the 1.0 profile', async () => {
  const { innerAttestation, seal } = evidence();
  innerAttestation.version = '1.1';
  await assert.rejects(checkBundle(seal()), /automatic-select.*version/);
});

test('rejects a signed decision at expiry, comparing timestamp offsets as instants', async () => {
  const { request, seal } = evidence();
  request.expiry = '2025-01-01T01:00:01.000+01:00';
  await assert.rejects(checkBundle(seal()), /automatic-select.*request lifetime/);
});

test('refuses unavailable device proof on an otherwise signed direct result', async () => {
  const { seal } = evidence('direct');
  await assert.rejects(checkBundle(seal()), /direct-select.*required device evidence/);
});
