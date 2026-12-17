import type { Pool } from 'pg';
import type { CredentialStore, RegistrationCredentials } from '@ohpp/sdk';
import { withAccount } from './account.js';

export class InvalidRegistration extends Error {}

function mapRow(row: Record<string, string>): RegistrationCredentials {
  return {
    challengeId: row.challenge_id, resolverBaseUrl: row.resolver_base_url, userId: row.user_id,
    accessToken: row.access_token, registrationId: row.resolver_registration_id ?? row.registration_id,
    createdAt: row.created_at,
  };
}

export function accountLinks(db: Pick<Pool, 'query'>) {
  return {
    async getForAppUser(appUserId: string): Promise<RegistrationCredentials | null> {
      const { rows } = await db.query(
        'SELECT * FROM pizza.registrations WHERE app_user_id = $1 ORDER BY created_at DESC LIMIT 1', [appUserId],
      );
      return rows.length ? mapRow(rows[0]) : null;
    },
  };
}

export class PostgresRegistrationStore implements CredentialStore {
  constructor(private readonly pool: Pool, private readonly origins: ReadonlySet<string>) {}

  getForAppUser(appUserId: string) {
    return accountLinks(this.pool).getForAppUser(appUserId);
  }

  async recordPendingChallenge(challengeId: string, appUserId: string, expiresAt: string): Promise<boolean> {
    return withAccount(this.pool, appUserId, async db => {
      if (await accountLinks(db).getForAppUser(appUserId)) return false;
      await db.query('DELETE FROM pizza.pending_challenges WHERE app_user_id = $1', [appUserId]);
      await db.query(
        `INSERT INTO pizza.pending_challenges (challenge_id, app_user_id, created_at, expires_at)
         VALUES ($1, $2, $3, $4)`, [challengeId, appUserId, new Date().toISOString(), expiresAt],
      );
      return true;
    });
  }

  async store(link: RegistrationCredentials): Promise<void> {
    if (!this.origins.has(link.resolverBaseUrl)) throw new InvalidRegistration();
    const { rows } = await this.pool.query(
      'SELECT app_user_id FROM pizza.pending_challenges WHERE challenge_id = $1', [link.challengeId],
    );
    const owner = rows[0]?.app_user_id;
    if (!owner) throw new InvalidRegistration();

    await withAccount(this.pool, owner, async db => {
      const consumed = await db.query(
        `DELETE FROM pizza.pending_challenges
           WHERE app_user_id = $1 AND challenge_id = $2 AND expires_at > clock_timestamp()`,
        [owner, link.challengeId],
      );
      if (consumed.rowCount !== 1 || await accountLinks(db).getForAppUser(owner)) throw new InvalidRegistration();
      // Keep the existing primary key local. Providers may issue equal IDs.
      await db.query(
        `INSERT INTO pizza.registrations (registration_id, resolver_registration_id, challenge_id,
           resolver_base_url, user_id, app_user_id, access_token, created_at)
         VALUES ($1, $2, $3, $4, $5, $6, $7, $8)`,
        [link.challengeId, link.registrationId, link.challengeId, link.resolverBaseUrl,
          link.userId, owner, link.accessToken, new Date().toISOString()],
      );
    });
  }

  async deleteForAppUser(appUserId: string): Promise<boolean> {
    return withAccount(this.pool, appUserId, async db => {
      const pending = await db.query(
        `SELECT 1 FROM pizza.orders WHERE user_id = $1 AND status = 'pending_confirmation'
         UNION ALL SELECT 1 FROM pizza.ohpp_pizza_flows WHERE user_id = $1 AND status = 'in_progress'
         LIMIT 1`, [appUserId],
      );
      if (pending.rows.length) return false;
      await db.query('DELETE FROM pizza.pending_challenges WHERE app_user_id = $1', [appUserId]);
      await db.query('DELETE FROM pizza.registrations WHERE app_user_id = $1', [appUserId]);
      return true;
    });
  }

  // Only the SDK callback uses this store. An outbound client cannot select
  // a Pizza registration by a provider user ID shared among accounts.
  async get(userId: string, origin: string): Promise<RegistrationCredentials | null> {
    if (!this.origins.has(origin)) return null;
    const { rows } = await this.pool.query(
      'SELECT * FROM pizza.registrations WHERE user_id = $1 AND resolver_base_url = $2 LIMIT 2', [userId, origin],
    );
    return rows.length === 1 ? mapRow(rows[0]) : null;
  }

  async getAll(): Promise<RegistrationCredentials[]> {
    const { rows } = await this.pool.query('SELECT * FROM pizza.registrations ORDER BY created_at DESC');
    return rows.map(mapRow);
  }

  async delete(): Promise<void> {
    throw new Error('Disconnect requires the Pizza account');
  }
}
