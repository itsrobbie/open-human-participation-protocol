import { afterEach, describe, expect, it, vi } from 'vitest';
import { clientFactory, resolverOrigins } from '../../src/infrastructure/provider.js';

const reference = 'https://resolver:8443';
const alternate = 'https://alternate:8443';
const origins = resolverOrigins(reference + ', ' + alternate);
const clientFor = clientFactory({
  appId: 'pizza.demo.test', appName: 'Pizza', baseUrl: 'http://localhost:5030', callbackPath: '/ohpp/callback',
}, origins);
const first = {
  resolverBaseUrl: reference, userId: 'same', registrationId: 'id', challengeId: 'one',
  accessToken: 'first', createdAt: '2026-12-17T00:00:00Z',
};

describe('Pizza provider selection', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('uses only the selected registration on every SDK operation, even with colliding IDs', async () => {
    const calls: string[] = [];
    vi.stubGlobal('fetch', async (url: string, options: RequestInit) => {
      const { origin, pathname } = new URL(url);
      const auth = new Headers(options.headers).get('Authorization');
      calls.push([origin, pathname, auth, options.redirect].join(' '));
      if (!auth) return Response.json({
        protocolVersion: { min: '1.0', max: '1.0' },
        endpoints: { participate: '/send', participate_status: '/{requestId}/status', keys: '/keys' },
      });
      if (pathname === '/send') return Response.json({ requestId: JSON.parse(String(options.body)).id });
      return Response.json({ status: 'pending' });
    });
    const links = [
      first, { ...first, resolverBaseUrl: alternate, challengeId: 'two', accessToken: 'second' },
      { ...first, challengeId: 'three', accessToken: 'third' },
    ];
    const clients = await Promise.all(links.map(clientFor));
    for (const client of clients) {
      const result = await client!.sendRequest({ type: 'text', userId: 'same', action: { summary: 'Instructions?' } });
      expect(result.success).toBe(true);
      expect((await client!.getStatus('req', 'same')).status).toBe('pending');
      expect((await client!.cancelRequest('req', 'same')).success).toBe(true);
    }
    expect(calls).toEqual(links.flatMap(({ resolverBaseUrl: origin, accessToken }) => [
      origin + ' /.well-known/ohpp/metadata  error',
      ...['/send', '/req/status', '/req/cancel'].map(path => origin + ' ' + path + ' Bearer ' + accessToken + ' error'),
    ]));
    expect(await clientFor({ ...first, resolverBaseUrl: reference + '/other' })).toBeNull();
  });

  it.each(['', 'http://resolver:8443', reference + '/', reference + '?a', 'https://user@resolver:8443'])(
    'rejects an invalid configured origin %s', value => expect(() => resolverOrigins(value)).toThrow(),
  );
});
