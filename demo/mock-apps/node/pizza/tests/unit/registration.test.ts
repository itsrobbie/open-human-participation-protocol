import { expect, it, vi } from 'vitest';
import type { Pool } from 'pg';
import { InvalidRegistration, PostgresRegistrationStore } from '../../src/infrastructure/postgres-registration-store.js';

const link = {
  resolverBaseUrl: 'https://resolver:8443', userId: 'same', registrationId: 'id', challengeId: 'one',
  accessToken: 'fixture', createdAt: '2026-12-17T00:00:00Z',
};

it('refuses origin mismatches before touching challenges and never falls back to the provider user', async () => {
  const query = vi.fn().mockResolvedValue({ rows: [] });
  const store = new PostgresRegistrationStore({ query } as unknown as Pool, new Set([link.resolverBaseUrl]));
  await expect(store.store({ ...link, resolverBaseUrl: link.resolverBaseUrl + '/extra' })).rejects.toThrow(InvalidRegistration);
  expect(query).not.toHaveBeenCalled();
  await expect(store.store(link)).rejects.toThrow(InvalidRegistration);
  expect(query).toHaveBeenCalledTimes(1);
});

it('rolls back if the challenge went stale while waiting for the account lock', async () => {
  const db = { query: vi.fn().mockResolvedValue({ rowCount: 0, rows: [] }), release: vi.fn() };
  const pool = {
    query: vi.fn().mockResolvedValue({ rows: [{ app_user_id: 'customer' }] }),
    connect: vi.fn().mockResolvedValue(db),
  };
  const store = new PostgresRegistrationStore(pool as unknown as Pool, new Set([link.resolverBaseUrl]));
  await expect(store.store(link)).rejects.toThrow(InvalidRegistration);
  expect(db.query).toHaveBeenCalledWith(expect.stringContaining('pg_advisory_xact_lock'), ['customer']);
  expect(db.query).toHaveBeenCalledWith(expect.stringContaining('expires_at > clock_timestamp()'), ['customer', 'one']);
  expect(db.query).not.toHaveBeenCalledWith(expect.stringContaining('INSERT'), expect.anything());
  expect(db.query).toHaveBeenLastCalledWith('ROLLBACK');
  expect(db.release).toHaveBeenCalledOnce();
});
