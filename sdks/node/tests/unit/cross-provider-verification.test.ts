import { generateKeyPairSync, sign } from 'node:crypto';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  InMemoryCredentialStore,
  OhppRequesterClient,
  type AttestationEnvelope,
  type ParticipationAttestation,
} from '../../src/index.js';

const home = 'https://home.example.test';
const remote = 'https://delegate.example.test';
const parentId = '10000000-0000-4000-8000-000000000001';
const childId = '20000000-0000-4000-8000-000000000002';
const otherId = '30000000-0000-4000-8000-000000000003';
const delegatedTo = 'delegate-1';
const browserId = 'web:delegate-1';
const time = '2026-01-01T00:00:00.1234567+00:00';
const crossProvider = { resolverUrl: remote, requestId: childId, delegatedTo };
const verifyOptions = { expectedRequestId: parentId, crossProvider };

const homeKey = generateKeyPairSync('ec', { namedCurve: 'P-256' });
const remoteKey = generateKeyPairSync('ec', { namedCurve: 'P-256' });

function signed(
  innerAttestation: ParticipationAttestation,
  keys = homeKey,
  keyId = 'signing-key',
): AttestationEnvelope {
  const bytes = Buffer.from(JSON.stringify(innerAttestation));
  const value = sign('SHA256', bytes, {
    key: keys.privateKey, dsaEncoding: 'ieee-p1363',
  }).toString('base64url');
  return {
    innerAttestation,
    outerSignature: { algorithm: 'ES256', keyId, value },
    issuedAt: time,
  };
}

function browserAnswer(requestId = childId): ParticipationAttestation {
  return {
    id: 'synthetic-browser-answer',
    requestId,
    version: '1.0',
    decision: { selectedOption: 'friday😀', selectedOptions: null, value: null, timestamp: time },
    resolution: {
      method: 'direct',
      endpoint: { type: 'browser', id: browserId },
      autoApproveRule: null,
      delegatedTo: null,
      delegatedAttestation: null,
      delegatedSignature: null,
    },
    signature: { algorithm: 'ES256', value: 'identity-provider-authenticated', keyId: browserId },
    issuedAt: time,
  } as unknown as ParticipationAttestation;
}

function childReceipt(
  edit: (inner: ParticipationAttestation) => void = () => {},
  key = remoteKey,
  keyId = 'signing-key',
): AttestationEnvelope {
  const inner = browserAnswer();
  edit(inner);
  return { ...signed(inner, key, keyId), deviceAttestation: null } as unknown as AttestationEnvelope;
}

function parentReceipt(
  child = childReceipt(),
  edit: (inner: ParticipationAttestation) => void = () => {},
): AttestationEnvelope {
  const inner: ParticipationAttestation = {
    ...browserAnswer(parentId),
    id: 'synthetic-forwarded-answer',
    decision: { selectedOption: 'friday😀', timestamp: time },
    resolution: {
      ...browserAnswer().resolution,
      method: 'delegated',
      delegatedTo,
      forwarded: { profile: 'ohpp-cross-provider-1', resolver: remote, requestId: childId, attestation: child },
    },
  };
  edit(inner);
  return signed(inner);
}

function fixture(
  envelope?: AttestationEnvelope,
  remoteKeys = remoteKey,
  remoteKeyId = 'signing-key',
  redirect?: string,
  pinResolverOrigin = false,
) {
  const credentialStore = new InMemoryCredentialStore();
  const caller = new OhppRequesterClient({
    appId: 'booking.example.test',
    appName: 'Booking',
    baseUrl: 'https://booking.example.test',
    callbackPath: '/ohpp/callback',
    resolverUrl: home,
    credentialStore,
  });
  const delegateRequester = new OhppRequesterClient({ ...caller.config, resolverUrl: remote, pinResolverOrigin });
  const jwk = (keys: typeof homeKey, kid: string) => ({
    ...keys.publicKey.export({ format: 'jwk' }), kid,
  });

  const fetchMock = vi.fn(async (url: string, init: RequestInit) => {
    const { origin, pathname } = new URL(url);
    if (origin !== home && origin !== remote) throw new Error('Unexpected Resolver origin');
    if (url === redirect) {
      if (init.redirect === 'error') throw new TypeError('Redirect refused');
      // A permissive client would be sent to an unadmitted third origin.
    }
    if (pathname === '/.well-known/ohpp/metadata') {
      return Response.json({
        name: 'Test Resolver',
        protocolVersion: { min: '1.0', max: '1.0' },
        endpoints: { participate: '/requests', participate_status: '/requests/{requestId}/status', keys: '/keys' },
      });
    }
    if (pathname === '/keys') {
      return Response.json({ keys: [origin === home ? jwk(homeKey, 'signing-key') : jwk(remoteKeys, remoteKeyId)] });
    }
    if (pathname === `/requests/${parentId}/status` || pathname === `/requests/${childId}/status`) {
      return Response.json({ status: 'resolved', attestation: envelope, selectedOption: 'unsigned' });
    }
    if (pathname === '/requests' && init.method === 'POST') {
      const { id } = JSON.parse(init.body as string);
      return Response.json({ requestId: id });
    }
    if (pathname === `/requests/${childId}/cancel` && init.method === 'POST') {
      return Response.json({});
    }
    throw new Error('Unexpected request');
  });
  vi.stubGlobal('fetch', fetchMock);
  const register = (resolverBaseUrl: string) => credentialStore.store({
    resolverBaseUrl,
    userId: 'requesting-user',
    accessToken: 'synthetic-token',
    challengeId: 'challenge',
    registrationId: 'registration',
    createdAt: time,
  });
  return { caller, delegateRequester, fetchMock, register };
}

afterEach(() => vi.unstubAllGlobals());

describe('cross-provider select evidence', () => {
  it('polls and verifies both issuers with independent keys even when their key IDs coincide', async () => {
    const envelope = parentReceipt();
    const { caller, fetchMock, register } = fixture(envelope);
    await register(home);
    const status = await caller.getStatus(parentId, 'requesting-user', { crossProvider });
    expect(status).toEqual({
      success: true, status: 'resolved', selectedOption: 'friday😀',
      attestation: envelope, selectedOptions: undefined, value: undefined,
    });
    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
      `${home}/.well-known/ohpp/metadata`, `${home}/requests/${parentId}/status`, `${home}/keys`,
      `${remote}/.well-known/ohpp/metadata`, `${remote}/keys`,
    ]);
    for (const [, init] of fetchMock.mock.calls.slice(-2)) {
      expect(new Headers(init.headers).get('Authorization')).toBeNull();
    }
  });

  it('polls the standalone Reference browser answer under its normal direct policy', async () => {
    const envelope = childReceipt();
    const { delegateRequester, register } = fixture(envelope);
    await register(remote);
    const result = await delegateRequester.getStatus(childId, 'requesting-user', { requireDirect: true });
    expect(result).toMatchObject({ success: true, status: 'resolved', selectedOption: 'friday😀', attestation: envelope });
    expect(result.value).toBeUndefined();
    expect(result.selectedOptions).toBeUndefined();
  });

  it('refuses cross-provider evidence under default, direct-only, and device-required policies without remote discovery', async () => {
    const { caller, fetchMock } = fixture();
    const envelope = parentReceipt();
    expect((await caller.verifyAttestation(envelope)).valid).toBe(false);
    expect((await caller.verifyAttestation(envelope, { ...verifyOptions, requireDirect: true })).valid).toBe(false);
    expect((await caller.verifyDeviceAttestation(envelope, parentId)).valid).toBe(false);
    expect(fetchMock.mock.calls.some(([url]) => url.startsWith(remote))).toBe(false);
  });

  it('requires this profile exclusively when opted in', async () => {
    const { caller } = fixture();
    const standalone = signed(browserAnswer(parentId));
    expect((await caller.verifyAttestation(standalone, verifyOptions)).valid).toBe(false);
  });

  it.each([
    ['missing expected parent ID', { crossProvider }],
    ['wrong expected parent ID', { ...verifyOptions, expectedRequestId: otherId }],
    ['wrong child pin', { ...verifyOptions, crossProvider: { ...crossProvider, requestId: otherId } }],
    ['identical parent and child IDs', { ...verifyOptions, crossProvider: { ...crossProvider, requestId: parentId } }],
    ['wrong delegate pin', { ...verifyOptions, crossProvider: { ...crossProvider, delegatedTo: 'other' } }],
    ['unadmitted origin', { ...verifyOptions, crossProvider: { ...crossProvider, resolverUrl: 'https://other.example.test' } }],
    ['same origin', { ...verifyOptions, crossProvider: { ...crossProvider, resolverUrl: home } }],
    ['insecure origin', { ...verifyOptions, crossProvider: { ...crossProvider, resolverUrl: remote.replace('https:', 'http:') } }],
    ['null opt-in', { ...verifyOptions, crossProvider: null }],
  ])('rejects %s before any remote discovery', async (_name, options) => {
    const { caller, fetchMock } = fixture();
    expect((await caller.verifyAttestation(parentReceipt(), options as typeof verifyOptions)).valid).toBe(false);
    expect(fetchMock.mock.calls.every(([url]) => new URL(url).origin === home)).toBe(true);
  });

  it.each([
    ['wrong request', (inner) => { inner.requestId = otherId; }],
    ['wrong version', (inner) => { inner.version = '1.1'; }],
    ['another choice', (inner) => { inner.decision.selectedOption = 'saturday'; }],
    ['an equivalent instant with a different timestamp spelling', (inner) => {
      inner.decision.timestamp = time.replace('+00:00', 'Z');
    }],
    ['a different decision instant', (inner) => { inner.decision.timestamp = time.replace('4567', '4568'); }],
    ['a multiselect payload', (inner) => { inner.decision.selectedOptions = ['friday']; }],
    ['a value alongside the choice', (inner) => { inner.decision.value = 'friday'; }],
    ['an empty choice', (inner) => { inner.decision.selectedOption = ''; }],
    ['another account endpoint', (inner) => { inner.resolution.endpoint.id = 'web:someone-else'; }],
    ['a non-browser endpoint', (inner) => { inner.resolution.endpoint.type = 'device'; }],
    ['a non-direct method', (inner) => { inner.resolution.method = 'delegated'; }],
    ['a recursive profile', (inner) => { inner.resolution.forwarded = { profile: 'ohpp-cross-provider-1' }; }],
    ['a spurious local delegate', (inner) => { inner.resolution.delegatedTo = delegatedTo; }],
  ] satisfies [string, (inner: ParticipationAttestation) => void][])('rejects a genuinely signed child with %s', async (_name, edit) => {
    const { caller } = fixture();
    expect((await caller.verifyAttestation(parentReceipt(childReceipt(edit)), verifyOptions)).valid).toBe(false);
  });

  it.each([
    ['another endpoint', (inner) => { inner.resolution.endpoint = { type: 'browser', id: 'web:other' }; }],
    ['an unknown profile', (inner) => { Object.assign(inner.resolution.forwarded!, { profile: 'other' }); }],
    ['an unadmitted receipt origin', (inner) => { inner.resolution.forwarded!.resolver = 'https://other.example.test'; }],
    ['a rule', (inner) => { inner.resolution.autoApproveRule = 'rule'; }],
    ['local delegation evidence', (inner) => { inner.resolution.delegatedSignature = inner.signature; }],
    ['a second choice representation', (inner) => { inner.decision.selectedOptions = []; }],
  ] satisfies [string, (inner: ParticipationAttestation) => void][])('rejects a genuinely signed parent with %s', async (_name, edit) => {
    const { caller, fetchMock } = fixture();
    expect((await caller.verifyAttestation(parentReceipt(childReceipt(), edit), verifyOptions)).valid).toBe(false);
    expect(fetchMock.mock.calls.every(([url]) => new URL(url).origin === home)).toBe(true);
  });

  it('refuses a spurious forwarding profile on an otherwise valid direct receipt', async () => {
    const { caller } = fixture();
    const inner = browserAnswer(parentId);
    inner.resolution.forwarded = parentReceipt().innerAttestation.resolution.forwarded;
    expect((await caller.verifyAttestation(signed(inner), { requireDirect: true })).valid).toBe(false);
  });

  it('refuses a spurious forwarding profile within otherwise valid same-Resolver nested evidence', async () => {
    const { caller } = fixture();
    const nested = browserAnswer(parentId);
    nested.resolution.forwarded = parentReceipt().innerAttestation.resolution.forwarded;
    const inner = browserAnswer(parentId);
    inner.resolution = {
      ...inner.resolution, method: 'delegated', delegatedTo, delegatedAttestation: nested,
      delegatedSignature: signed(nested).outerSignature,
    };
    expect((await caller.verifyAttestation(signed(inner))).valid).toBe(false);
  });

  it('rejects device evidence on either layer of a forwarded receipt', async () => {
    const { caller } = fixture();
    const deviceProof = { signedInner: 'synthetic', outerSignature: signed(browserAnswer()).outerSignature };
    const parentWithDevice = { ...parentReceipt(), deviceAttestation: deviceProof };
    const childWithDevice = { ...childReceipt(), deviceAttestation: deviceProof };
    expect((await caller.verifyAttestation(parentWithDevice, verifyOptions)).valid).toBe(false);
    expect((await caller.verifyAttestation(parentReceipt(childWithDevice), verifyOptions)).valid).toBe(false);
  });

  it('independently verifies the signatures on both layers', async () => {
    const { caller, fetchMock } = fixture();
    const badParent = parentReceipt();
    badParent.outerSignature = signed(browserAnswer()).outerSignature;
    expect((await caller.verifyAttestation(badParent, verifyOptions)).valid).toBe(false);
    expect(fetchMock.mock.calls.every(([url]) => new URL(url).origin === home)).toBe(true);
    const wrongChildSigner = childReceipt(() => {}, homeKey);
    expect((await caller.verifyAttestation(parentReceipt(wrongChildSigner), verifyOptions)).valid).toBe(false);
  });

  it('rejects reused signing material even under different key IDs', async () => {
    const alias = 'remote-key-alias';
    const { caller } = fixture(undefined, homeKey, alias);
    const envelope = parentReceipt(childReceipt(() => {}, homeKey, alias));
    expect((await caller.verifyAttestation(envelope, verifyOptions)).valid).toBe(false);
  });

  it.each(['/.well-known/ohpp/metadata', '/keys'])('refuses a remote redirect from %s', async (path) => {
    const { caller } = fixture(undefined, remoteKey, 'signing-key', remote + path);
    expect((await caller.verifyAttestation(parentReceipt(), verifyOptions)).valid).toBe(false);
  });
});

describe('configured Resolver origin pinning', () => {
  const user = 'requesting-user';
  const params = { userId: user, type: 'text', action: { summary: 'Provide an answer' } } as const;

  it.each([
    ['metadata', '/.well-known/ohpp/metadata', (client) => client.getStatus(childId, user, { requireDirect: true })],
    ['submission', '/requests', (client) => client.sendRequest(params)],
    ['cancellation', `/requests/${childId}/cancel`, (client) => client.cancelRequest(childId, user)],
    ['status', `/requests/${childId}/status`, (client) => client.getStatus(childId, user, { requireDirect: true })],
    ['direct status verification keys', '/keys', (client) => client.getStatus(childId, user, { requireDirect: true })],
  ] satisfies [string, string, (client: OhppRequesterClient) => Promise<{ success: boolean }>][])(
    'refuses a redirect during %s', async (_name, path, run) => {
      const redirect = remote + path;
      const { delegateRequester, fetchMock, register } = fixture(childReceipt(), remoteKey, 'signing-key', redirect, true);
      await register(remote);
      expect((await run(delegateRequester)).success).toBe(false);
      expect(fetchMock.mock.calls.at(-1)).toEqual([redirect, expect.objectContaining({ redirect: 'error' })]);
    },
  );

  it('submits an assigned UUID and rejects a malformed ID before dispatch', async () => {
    const { delegateRequester, fetchMock, register } = fixture();
    await register(remote);
    expect(await delegateRequester.sendRequest({ ...params, requestId: 'invalid' })).toMatchObject({ success: false });
    expect(fetchMock).not.toHaveBeenCalled();
    expect(await delegateRequester.sendRequest({ ...params, requestId: childId })).toEqual({
      success: true, requestId: childId,
    });
    expect(JSON.parse(fetchMock.mock.calls.at(-1)![1].body as string).id).toBe(childId);
  });
});
