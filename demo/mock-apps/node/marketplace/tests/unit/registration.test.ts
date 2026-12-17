import { it, expect, vi } from 'vitest';
import { configuredOrigins, PostgresRegistrationStore, transaction } from '../../src/infrastructure/postgres-registration-store.js';
import { providerClient } from '../../src/infrastructure/provider-client.js';


const reference = 'https://resolver:8443';
const alternate = 'https://alternate:8443';
const credentials = {
  challengeId: 'abc', resolverBaseUrl: alternate, userId: 'same', registrationId: 'r', accessToken: 'test', createdAt: '2026-12-17',
};

it('rejects unknown origins and unmatched callbacks without inventing a buyer', async () => {
  const query = vi.fn(async () => ({ rows: [], rowCount: 0 }));
  const store = new PostgresRegistrationStore({ query } as any, [reference, alternate]);
  await expect(store.store({ ...credentials, resolverBaseUrl: alternate + '/extra' })).rejects.toThrow();
  expect(query).not.toHaveBeenCalled();
  await expect(store.store(credentials)).rejects.toThrow();
  expect(query.mock.calls.flat().join()).not.toContain('INSERT INTO marketplace.registrations');
});

it('scopes equal user IDs by exact origin and authenticated customer', async () => {
  const query = vi.fn(async () => ({ rows: [] }));
  const store = new PostgresRegistrationStore({ query } as any, [reference, alternate], 'buyer');
  for (const origin of [reference, alternate]) {
    await store.get('same', origin);
    expect(query).toHaveBeenLastCalledWith(expect.stringMatching(/user_id = \$1 AND resolver_base_url = \$2 AND app_user_id = \$3/), ['same', origin, 'buyer']);
  }
});

it('uses the registered SDK origin for every operation, and refuses an origin removed from configuration', async () => {
  const requester = { appId: 'shop.test', appName: 'Shop', baseUrl: 'https://shop.test', callbackPath: '/callback' };
  const origins = configuredOrigins(reference + ',' + alternate, 'http://unused');
  expect(() => configuredOrigins(reference + ',http://alternate', reference)).toThrow();
  const store = new PostgresRegistrationStore({ query: vi.fn() } as any, origins, 'buyer');
  const calls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    calls.push(url);
    expect(init.redirect).toBe('error');
    if (url.includes('.well-known')) {
      return Response.json({
        protocolVersion: { min: '1.0', max: '1.0' },
        endpoints: { participate: '/send', participate_status: '/requests/{requestId}/status', keys: '/keys' },
      });
    }
    if (url.endsWith('/send')) return Response.json({ requestId: JSON.parse(String(init.body)).id });
    return Response.json({ status: 'pending' });
  }));
  try {
    for (const origin of origins) {
      const link = { ...credentials, resolverBaseUrl: origin };
      vi.spyOn(store, 'get').mockResolvedValue(link);
      const sdk = providerClient(requester, store, link)!;
      const sent = await sdk.sendRequest({ type: 'text', userId: link.userId, action: { summary: 'Name?' } });
      expect(sent.success).toBe(true);
      expect((await sdk.getStatus(sent.requestId!, link.userId)).status).toBe('pending');
      expect((await sdk.cancelRequest(sent.requestId!, link.userId)).success).toBe(true);
      expect(calls.splice(0)).toEqual([
        origin + '/.well-known/ohpp/metadata', origin + '/send',
        origin + '/requests/' + sent.requestId + '/status', origin + '/requests/' + sent.requestId + '/cancel',
      ]);
    }
    expect(providerClient(requester, store, { ...credentials, resolverBaseUrl: 'https://removed.test' })).toBeNull();
  } finally {
    vi.unstubAllGlobals();
  }
});

it('keeps a pending link intact and rolls back a failed buyer operation before release', async () => {
  const query = vi.fn(async () => ({ rows: [{ pending: 1 }] }));
  const store = new PostgresRegistrationStore({ query } as any, [reference], 'buyer');
  expect(await store.deleteForAppUser('buyer')).toBe(false);
  expect(query).toHaveBeenCalledTimes(1);
  expect(query).toHaveBeenCalledWith(expect.stringContaining("participation_status = 'pending'"), ['buyer']);
  const db = { query: vi.fn(), release: vi.fn() };
  await expect(transaction({ connect: async () => db } as any, 'buyer', async () => {
    throw new Error('write failed');
  })).rejects.toThrow('write failed');
  expect(db.query.mock.calls).toEqual([['BEGIN'], [expect.stringContaining('pg_advisory_xact_lock'), ['buyer']], ['ROLLBACK']]);
  expect(db.release).toHaveBeenCalledOnce();
});

it('checks the live challenge, provider and expiry again after acquiring the buyer lock', async () => {
  const query = vi.fn().mockResolvedValueOnce({ rows: [{ app_user_id: 'buyer' }] })
    .mockResolvedValueOnce({}).mockResolvedValueOnce({ rowCount: 0 });
  const store = new PostgresRegistrationStore({ query } as any, [reference, alternate]);
  await expect(store.store(credentials)).rejects.toThrow('Inactive challenge');
  expect(query).toHaveBeenLastCalledWith(
    expect.stringMatching(/DELETE FROM marketplace.pending_challenges[\s\S]*resolver_base_url = \$3 AND expires_at > clock_timestamp/),
    ['abc', 'buyer', alternate],
  );
});
