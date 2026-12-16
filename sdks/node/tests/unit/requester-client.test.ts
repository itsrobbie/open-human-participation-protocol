import { describe, it, expect, vi, beforeEach } from 'vitest';
import { createSign, generateKeyPairSync } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { OhppRequesterClient } from '../../src/services/ohpp-requester-client.js';
import { InMemoryCredentialStore } from '../../src/infrastructure/in-memory-credential-store.js';
import type { OhppClientOptions } from '../../src/domain/config.js';
import type {
  AttestationEnvelope,
  JwkSet,
  ParticipationAttestation,
  RegistrationCredentials,
} from '../../src/domain/types.js';

// One fetch stub for the whole file: metadata/JWKS answered by URL substring
// (same shape as attestation-verification.test.ts), everything else drains the
// queued mockFetchResponses in order.

function makeOptions(): OhppClientOptions {
  return {
    appId: 'pizza.demo.test',
    appName: 'Demo Pizza',
    baseUrl: 'http://localhost:5030',
    callbackPath: '/ohpp/callback',
    resolverUrl: 'http://localhost:5050',
    credentialStore: new InMemoryCredentialStore(),
  };
}

function makeCredentials(): RegistrationCredentials {
  return {
    challengeId: 'abc123',
    resolverBaseUrl: 'http://localhost:5050',
    userId: 'user-1',
    accessToken: 'token-xyz',
    registrationId: 'reg-1',
    createdAt: '2026-01-01T00:00:00Z',
  };
}

const metadata = {
  name: 'Test Resolver',
  protocolVersion: { min: '1.0', max: '1.0' },
  endpoints: {
    participate: 'http://localhost:5050/api/participate',
    participate_status: 'http://localhost:5050/api/participate/{requestId}/status',
    keys: 'http://localhost:5050/.well-known/jwks',
  },
};
const metadataJson = JSON.stringify(metadata);
let advertisedMetadataJson = metadataJson;

const queuedResponses: Array<{ status: number; body: string }> = [];
let jwksBodyForTest = '';
const capturedUrls: string[] = [];
const capturedBodies: Array<{ url: string; body: string }> = [];
const mockFetch = vi.fn(async (url: string, init?: { method?: string; body?: string }) => {
    capturedUrls.push(url);
    if (init?.body) capturedBodies.push({ url, body: init.body });
    if (url.includes('metadata')) {
      // A queued status-0 entry models a network failure for discovery itself.
      if (queuedResponses[0]?.status === 0) {
        queuedResponses.shift();
        return { ok: false, status: 0, text: () => Promise.resolve('Network error') };
      }
      return { ok: true, status: 200, text: () => Promise.resolve(advertisedMetadataJson) };
    }
    if (url.includes('jwks')) {
      // Order-based tests queue the JWKS body explicitly; drain it when present.
      if (queuedResponses[0]?.body === jwksJson) {
        queuedResponses.shift();
      }
      return { ok: true, status: 200, text: () => Promise.resolve(jwksBodyForTest || jwksJson) };
    }
    while (queuedResponses.length > 0 && queuedResponses[0]!.body === metadataJson) {
      queuedResponses.shift();
    }
    const next = queuedResponses.shift();
    if (next) {
      let body = next.body;
      try {
        const parsed = JSON.parse(body) as { requestId?: string };
        if (parsed.requestId === '__echo__' && init?.body) {
          const sent = JSON.parse(init.body) as { id?: string };
          body = JSON.stringify({ requestId: sent.id });
        }
      } catch { /* keep queued body */ }
      return {
        ok: next.status >= 200 && next.status < 300,
        status: next.status,
        text: () => Promise.resolve(body),
      };
    }
    return { ok: false, status: 404, text: () => Promise.resolve('') };
});
vi.stubGlobal('fetch', mockFetch);

function mockMetadataAndJwks(jwksBody: string): void {
  jwksBodyForTest = jwksBody;
}

function mockFetchResponses(...responses: Array<{ status: number; body: string }>) {
  queuedResponses.length = 0;
  queuedResponses.push(...responses);
}

// Resolver-signed test envelopes
// getStatus may only report a resolved decision from a verified envelope whose
// innerAttestation.requestId matches the polled requestId. These fixtures sign
// a real ES256 payload exactly as AttestationVerifier expects (same approach as
// attestation-verification.test.ts) so no fake verifier shortcut is needed.
const { publicKey: resolverPub, privateKey: resolverPriv } = generateKeyPairSync('ec', {
  namedCurve: 'P-256',
});
const resolverPubJwk = resolverPub.export({ format: 'jwk' });

const jwksJson = JSON.stringify({
  keys: [{ kty: 'EC', kid: 'resolver-key-1', crv: 'P-256', x: resolverPubJwk.x, y: resolverPubJwk.y }],
});

function base64urlEncode(buf: Buffer): string {
  return buf.toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function makeSignedEnvelope(
  overrides: {
    requestId?: string;
    decision?: Partial<ParticipationAttestation['decision']>;
    resolution?: ParticipationAttestation['resolution'];
  } = {},
): AttestationEnvelope {
  const inner: ParticipationAttestation = {
    id: 'att-1',
    requestId: overrides.requestId ?? '11111111-1111-4111-8111-111111111111',
    version: '1.0',
    decision: {
      selectedOption: 'confirm',
      timestamp: '2026-01-01T00:00:00Z',
      ...overrides.decision,
    },
    resolution: overrides.resolution ?? { method: 'direct', endpoint: { type: 'web', id: 'dev-1' } },
    signature: { algorithm: 'ES256', value: 'inner-sig', keyId: 'device-key-1' },
    issuedAt: '2026-01-01T00:00:00Z',
  };
  const signer = createSign('SHA256');
  signer.update(JSON.stringify(inner));
  const sig = base64urlEncode(signer.sign({ key: resolverPriv, dsaEncoding: 'ieee-p1363' }));
  return {
    innerAttestation: inner,
    outerSignature: { algorithm: 'ES256', value: sig, keyId: 'resolver-key-1' },
    issuedAt: '2026-01-01T00:00:00Z',
  };
}

function expectNoActionableFields(result: {
  success: boolean;
  status?: string;
  attestation?: unknown;
  selectedOption?: string;
  selectedOptions?: string[];
  value?: string;
}): void {
  expect(result.success).toBe(false);
  expect(result.status).toBeUndefined();
  expect(result.attestation).toBeUndefined();
  expect(result.selectedOption).toBeUndefined();
  expect(result.selectedOptions).toBeUndefined();
  expect(result.value).toBeUndefined();
}

describe('OhppRequesterClient', () => {
  let client: OhppRequesterClient;
  let store: InMemoryCredentialStore;

  beforeEach(() => {
    // clearAllMocks would wipe the single fetch stub implementation above.
    mockFetch.mockClear();
    queuedResponses.length = 0;
    capturedUrls.length = 0;
    capturedBodies.length = 0;
    jwksBodyForTest = '';
    advertisedMetadataJson = metadataJson;
    store = new InMemoryCredentialStore();
    client = new OhppRequesterClient({ ...makeOptions(), credentialStore: store });
  });

  describe('sendRequest', () => {
    it('sendRequest_validParams_returnsRequestId', async () => {
      await store.store(makeCredentials());
      // First call: metadata discovery; Second call: participate POST
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ requestId: '__echo__' }) },
      );

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Confirm order' },
        options: [
          { key: 'yes', label: 'Yes' },
          { key: 'no', label: 'No' },
        ],
      });

      expect(result.success).toBe(true);
      const sent = capturedBodies.find((b) => b.url.includes('/api/participate') && !b.url.includes('/status'));
      expect(sent).toBeDefined();
      const sentBody = JSON.parse(sent!.body) as Record<string, unknown>;
      // Canonical top-level public body (see integrate-requester guide), no payload wrapper.
      expect(sentBody.payload).toBeUndefined();
      expect(sentBody.version).toBe('1.0');
      expect(sentBody.id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
      expect(sentBody.requester).toEqual({ appId: 'pizza.demo.test' });
      expect(sentBody.validation).toEqual({ userId: 'user-1' });
      expect((sentBody.action as { summary?: string }).summary).toBe('Confirm order');
      expect(sentBody.type).toBe('select');
      expect(typeof sentBody.createdAt).toBe('string');
      expect(result.requestId).toBe(sentBody.id);
    });

    it.each([
      { version: '1.10', min: '1.2', max: '1.10' },
      { version: '1.12', min: '1.12', max: '1.2147483647' },
    ])('sends configured protocol version $version within $min–$max', async ({ version, min, max }) => {
      await store.store(makeCredentials());
      client = new OhppRequesterClient({ ...client.config, protocolVersion: version });
      advertisedMetadataJson = JSON.stringify({ ...metadata, protocolVersion: { min, max } });
      mockFetchResponses({ status: 200, body: JSON.stringify({ requestId: '__echo__' }) });

      const result = await client.sendRequest({ userId: 'user-1', type: 'text', action: { summary: 'Choose a label' } });

      expect(result.success).toBe(true);
      expect(JSON.parse(capturedBodies[0]!.body)).toMatchObject({ version });
    });

    it.each([
      { version: undefined, range: { min: '1.1', max: '1.5' }, reason: 'default below minimum' },
      { version: '1.10', range: { min: '1.0', max: '1.9' }, reason: 'selected minor above maximum' },
      { version: '1.01', range: { min: '1.0', max: '1.9' }, reason: 'leading zero in selected minor' },
      { version: '1.1.0', range: { min: '1.0', max: '1.9' }, reason: 'patch number in selected version' },
      { version: '2.0', range: { min: '2.0', max: '2.0' }, reason: 'unsupported selected major' },
      { version: '1.5', range: { min: '1.0', max: '1.2147483648' }, reason: 'advertised minor exceeds int32' },
      { version: '1.5', range: { min: '1.-1', max: '1.9' }, reason: 'negative advertised minor' },
      { version: '1.5', range: { min: '1.9', max: '1.1' }, reason: 'reversed range' },
      { version: '1.5', range: { min: '1.0', max: '2.0' }, reason: 'mixed major range' },
      { version: '1.5', range: { min: '1.0', max: 1.9 }, reason: 'numeric advertised version' },
      { version: '1.5', range: undefined, reason: 'missing range' },
    ])('rejects protocol version before posting for $reason', async ({ version, range }) => {
      await store.store(makeCredentials());
      client = new OhppRequesterClient({ ...client.config, protocolVersion: version });
      advertisedMetadataJson = JSON.stringify({ ...metadata, protocolVersion: range });
      mockFetchResponses({ status: 200, body: JSON.stringify({ requestId: '__echo__' }) });

      const result = await client.sendRequest({ userId: 'user-1', type: 'text', action: { summary: 'Choose a label' } });

      expect(result.success).toBe(false);
      expect(result.error).toMatch(/version/i);
      expect(mockFetch.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false);
    });

    it('sendRequest_returnedDifferentRequestId_returnsFailure', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ requestId: '22222222-2222-4222-8222-222222222222' }) },
      );
      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Confirm order' },
        options: [{ key: 'yes', label: 'Yes' }, { key: 'no', label: 'No' }],
      });
      expect(result.success).toBe(false);
      expect(result.requestId).toBeUndefined();
      expect(result.error).toContain('requestId');
    });

    it('sendRequest_noCredentials_returnsError', async () => {
      const result = await client.sendRequest({
        userId: 'unknown-user',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toContain('No registration');
    });

    it('sendRequest_resolverUnreachable_returnsError', async () => {
      await store.store(makeCredentials());
      mockFetchResponses({ status: 0, body: 'Network error' });

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toContain('Resolver unreachable');
    });

    it('sendRequest_resolverReturns4xx_extractsErrorMessage', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 403, body: JSON.stringify({ error: 'App not registered' }) },
      );

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toBe('App not registered');
      expect(result.httpStatus).toBe(403);
    });

    it('sendRequest_resolverReturns5xx_returnsGenericError', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 500, body: 'Internal Server Error' },
      );

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toContain('HTTP 500');
    });

    it('sendRequest_malformedResponse_returnsParseError', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: 'not json' },
      );

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toContain('parse');
    });

    it('sendRequest_missingRequestIdInResponse_returnsError', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'ok' }) },
      );

      const result = await client.sendRequest({
        userId: 'user-1',
        type: 'select',
        action: { summary: 'Test' },
        options: [
          { key: 'a', label: 'A' },
          { key: 'b', label: 'B' },
        ],
      });

      expect(result.success).toBe(false);
      expect(result.error).toContain('requestId');
    });
  });

  describe('getStatus', () => {
    it('returns only the status for a non-resolved poll with unverified result fields', async () => {
      await store.store(makeCredentials());
      mockFetchResponses({
        status: 200,
        body: JSON.stringify({
          status: 'pending',
          attestation: makeSignedEnvelope(),
          selectedOption: 'blue',
          selectedOptions: ['blue'],
          value: 'blue',
        }),
      });

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result).toStrictEqual({ success: true, status: 'pending' });
    });

    it('rejects an unknown status', async () => {
      await store.store(makeCredentials());
      mockFetchResponses({ status: 200, body: JSON.stringify({ status: 'unknown' }) });

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
    });

    it('getStatus_resolvedValidSignedEnvelope_returnsDecisionFromAttestation', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        decision: { selectedOption: 'confirm', selectedOptions: ['a', 'b'], value: '42' },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        {
          status: 200,
          body: JSON.stringify({
            status: 'resolved',
            // Differing unsigned projections must be ignored.
            selectedOption: 'cancel',
            selectedOptions: ['x'],
            value: '999',
            attestation: envelope,
          }),
        },
        { status: 200, body: jwksJson },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
      expect(result.status).toBe('resolved');
      expect(result.attestation).toEqual(envelope);
      expect(result.selectedOption).toBe('confirm');
      expect(result.selectedOptions).toEqual(['a', 'b']);
      expect(result.value).toBe('42');
      expect(result.error).toBeUndefined();
    });

    it('getStatus_resolvedMismatchedRequestId_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      // Validly signed, but for a different request than the one polled.
      const envelope = makeSignedEnvelope({ requestId: '22222222-2222-4222-8222-222222222222' });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        {
          status: 200,
          body: JSON.stringify({
            status: 'resolved',
            selectedOption: 'confirm',
            attestation: envelope,
          }),
        },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_resolvedWithoutAttestation_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        {
          status: 200,
          body: JSON.stringify({ status: 'resolved', selectedOption: 'confirm', attestation: null }),
        },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_resolvedInvalidSignature_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({ requestId: '11111111-1111-4111-8111-111111111111' });
      // Tamper with the decision after signing: signature no longer verifies.
      envelope.innerAttestation.decision.selectedOption = 'cancel';
      mockFetchResponses(
        { status: 200, body: metadataJson },
        {
          status: 200,
          body: JSON.stringify({
            status: 'resolved',
            selectedOption: 'confirm',
            attestation: envelope,
          }),
        },
        { status: 200, body: jwksJson },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_resolvedMalformedEnvelope_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        {
          status: 200,
          body: JSON.stringify({
            status: 'resolved',
            selectedOption: 'confirm',
            // Present but structurally invalid: no decision / signature fields.
            attestation: { innerAttestation: { requestId: '11111111-1111-4111-8111-111111111111' } },
          }),
        },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('verifyDeviceAttestation_sharedVector_returnsValid', async () => {
      await store.store(makeCredentials());
      const vector = JSON.parse(
        readFileSync(
          resolve(
            dirname(fileURLToPath(import.meta.url)),
            '../../../../docs/04-specification/examples/device-attestation.json',
          ),
          'utf-8',
        ),
      ) as { jwks: JwkSet; attestation: AttestationEnvelope };
      mockMetadataAndJwks(JSON.stringify(vector.jwks));
      const result = await client.verifyDeviceAttestation(
        vector.attestation,
        '22222222-2222-4222-8222-222222222222',
      );
      expect(result.valid).toBe(true);
    });

    it('verifyDeviceAttestation_outerOnlyEnvelope_returnsInvalid', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({ requestId: '11111111-1111-4111-8111-111111111111' });
      mockMetadataAndJwks(jwksJson);
      const result = await client.verifyDeviceAttestation(envelope, '11111111-1111-4111-8111-111111111111');
      expect(result.valid).toBe(false);
    });

    it('verifyAttestation_expectedRequestIdMismatch_returnsInvalid', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({ requestId: '11111111-1111-4111-8111-111111111111' });
      mockMetadataAndJwks(jwksJson);
      const result = await client.verifyAttestation(envelope, {
        expectedRequestId: '22222222-2222-4222-8222-222222222222',
      });
      expect(result.valid).toBe(false);
    });

    it('verifyAttestation_requireDirectAutoApproved_returnsInvalid', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'auto-approved',
          endpoint: { type: 'web', id: 'dev-1' },
          autoApproveRule: 'pizza-night-rule',
        },
      });
      mockMetadataAndJwks(jwksJson);
      const result = await client.verifyAttestation(envelope, { requireDirect: true });
      expect(result.valid).toBe(false);
    });

    it('getStatus_autoApprovedRequireDirect_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'auto-approved',
          endpoint: { type: 'web', id: 'dev-1' },
          autoApproveRule: 'pizza-night-rule',
        },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1', {
        requireDirect: true,
      });
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_autoApprovedWithoutRequireDirect_returnsDecision', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'auto-approved',
          endpoint: { type: 'web', id: 'dev-1' },
          autoApproveRule: 'pizza-night-rule',
        },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
      expect(result.selectedOption).toBe('confirm');
    });

    it('getStatus_delegatedWithoutRequireDirect_returnsDecision', async () => {
      await store.store(makeCredentials());
      const nested: ParticipationAttestation = {
        id: 'att-nested',
        requestId: '11111111-1111-4111-8111-111111111111',
        version: '1.0',
        decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
        resolution: { method: 'direct', endpoint: { type: 'browser', id: 'web:delegate-1' } },
        signature: { algorithm: 'ES256', value: 'nested-sig', keyId: 'web:delegate-1' },
        issuedAt: '2026-01-01T00:00:00Z',
      };
      const nestedSigner = createSign('SHA256');
      nestedSigner.update(JSON.stringify(nested));
      const delegatedSignature = base64urlEncode(
        nestedSigner.sign({ key: resolverPriv, dsaEncoding: 'ieee-p1363' }),
      );
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'delegated',
          endpoint: { type: 'web', id: 'dev-1' },
          delegatedTo: 'delegate-1',
          delegatedAttestation: nested,
          delegatedSignature: { algorithm: 'ES256', value: delegatedSignature, keyId: 'resolver-key-1' },
        },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
      expect(result.selectedOption).toBe('confirm');
    });

    it('getStatus_delegatedRequireDirect_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      const nested: ParticipationAttestation = {
        id: 'att-nested',
        requestId: '11111111-1111-4111-8111-111111111111',
        version: '1.0',
        decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
        resolution: { method: 'direct', endpoint: { type: 'browser', id: 'web:delegate-1' } },
        signature: { algorithm: 'ES256', value: 'nested-sig', keyId: 'web:delegate-1' },
        issuedAt: '2026-01-01T00:00:00Z',
      };
      const nestedSigner = createSign('SHA256');
      nestedSigner.update(JSON.stringify(nested));
      const delegatedSignature = base64urlEncode(
        nestedSigner.sign({ key: resolverPriv, dsaEncoding: 'ieee-p1363' }),
      );
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'delegated',
          endpoint: { type: 'web', id: 'dev-1' },
          delegatedTo: 'delegate-1',
          delegatedAttestation: nested,
          delegatedSignature: { algorithm: 'ES256', value: delegatedSignature, keyId: 'resolver-key-1' },
        },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1', {
        requireDirect: true,
      });
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_delegatedMissingDelegatedSignature_returnsFailureWithNoActionableFields', async () => {
      await store.store(makeCredentials());
      const nested: ParticipationAttestation = {
        id: 'att-nested',
        requestId: '11111111-1111-4111-8111-111111111111',
        version: '1.0',
        decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
        resolution: { method: 'direct', endpoint: { type: 'browser', id: 'web:delegate-1' } },
        signature: { algorithm: 'ES256', value: 'nested-sig', keyId: 'web:delegate-1' },
        issuedAt: '2026-01-01T00:00:00Z',
      };
      const envelope = makeSignedEnvelope({
        requestId: '11111111-1111-4111-8111-111111111111',
        resolution: {
          method: 'delegated',
          endpoint: { type: 'web', id: 'dev-1' },
          delegatedTo: 'delegate-1',
          delegatedAttestation: nested,
        },
      });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expectNoActionableFields(result);
      expect(result.error).toBeDefined();
    });

    it('getStatus_nFormatRequestId_normalizesToCanonicalForPolling', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({ requestId: '11111111-1111-4111-8111-111111111111' });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const nForm = '11111111111141118111111111111111';
      const result = await client.getStatus(nForm, 'user-1');
      expect(result.success).toBe(true);
      expect(capturedUrls.some((u) => u.includes('/api/participate/11111111-1111-4111-8111-111111111111/status'))).toBe(true);
    });

    it('getStatus_signedCompactRequestId_matchesHyphenPoll', async () => {
      await store.store(makeCredentials());
      const envelope = makeSignedEnvelope({ requestId: '11111111111141118111111111111111' });
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'resolved', attestation: envelope }) },
        { status: 200, body: jwksJson },
      );
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
      expect(result.selectedOption).toBe('confirm');
    });


    it('getStatus_expiredRequest_returnsExpiredStatus', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: JSON.stringify({ status: 'expired' }) },
      );

      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
      expect(result.status).toBe('expired');
    });

    it('getStatus_noCredentials_returnsError', async () => {
      const result = await client.getStatus('11111111-1111-4111-8111-111111111111', 'unknown-user');
      expect(result.success).toBe(false);
      expect(result.error).toContain('No registration');
    });
  });

  describe('cancelRequest', () => {
    it('cancelRequest_pendingRequest_returnsSuccess', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 200, body: '' },
      );

      const result = await client.cancelRequest('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(true);
    });

    it('replaces only the final status path segment when cancelling', async () => {
      await store.store(makeCredentials());
      advertisedMetadataJson = JSON.stringify({
        ...metadata,
        endpoints: {
          ...metadata.endpoints,
          participate_status: 'https://resolver.example/api/status/{requestId}/status?view=/status',
        },
      });
      mockFetchResponses({ status: 200, body: '' });

      const result = await client.cancelRequest('11111111-1111-4111-8111-111111111111', 'user-1');

      expect(result.success).toBe(true);
      expect(capturedUrls.at(-1)).toBe('http://localhost:5050/api/status/11111111-1111-4111-8111-111111111111/cancel?view=/status');
    });

    it('declines cancellation when the template has no final status path segment', async () => {
      await store.store(makeCredentials());
      advertisedMetadataJson = JSON.stringify({
        ...metadata,
        endpoints: { ...metadata.endpoints, participate_status: '/api/status/{requestId}?view=/status' },
      });
      mockFetchResponses({ status: 200, body: '' });

      const result = await client.cancelRequest('11111111-1111-4111-8111-111111111111', 'user-1');

      expect(result.success).toBe(false);
      expect(mockFetch.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false);
    });

    it('cancelRequest_alreadyResolved_returnsError', async () => {
      await store.store(makeCredentials());
      mockFetchResponses(
        { status: 200, body: metadataJson },
        { status: 409, body: JSON.stringify({ error: 'Request already resolved' }) },
      );

      const result = await client.cancelRequest('11111111-1111-4111-8111-111111111111', 'user-1');
      expect(result.success).toBe(false);
      expect(result.error).toContain('already resolved');
    });

    it('cancelRequest_noCredentials_returnsError', async () => {
      const result = await client.cancelRequest('11111111-1111-4111-8111-111111111111', 'unknown-user');
      expect(result.success).toBe(false);
      expect(result.error).toContain('No registration');
    });
  });
});
