import type { Pool, PoolClient } from 'pg';
import type { CredentialStore, RegistrationCredentials } from '@ohpp/sdk';
import type { IRegistrationChecker } from '../domain/interfaces.js';

export function configuredOrigins(value: string | undefined, single: string): string[] {
  const origins = value === undefined ? [single] : value.split(',').map(origin => origin.trim());
  for (const origin of origins) {
    const url = new URL(origin);
    if (url.origin !== origin || (url.protocol !== 'https:' && !(value === undefined && url.protocol === 'http:'))) {
      throw new Error('Expected exact Marketplace resolver origins');
    }
  }
  if (new Set(origins).size !== origins.length) throw new Error('Duplicate Marketplace resolver origin');
  return origins;
}

// All link changes, purchase decisions and stock writes for a buyer share
// one lock, including concurrent UI and agent polls in different processes.
async function lockBuyer(db: Pick<PoolClient, 'query'>, buyer: string) {
  await db.query("SELECT pg_advisory_xact_lock(hashtext('marketplace'), hashtext($1))", [buyer]);
}

export async function transaction<T>(pool: Pool, buyer: string | null, run: (db: PoolClient) => Promise<T>): Promise<T> {
  const db = await pool.connect();
  try {
    await db.query('BEGIN');
    if (buyer !== null) await lockBuyer(db, buyer);
    const result = await run(db);
    await db.query('COMMIT');
    return result;
  } catch (error) {
    await db.query('ROLLBACK');
    throw error;
  } finally {
    db.release();
  }
}

export class PostgresRegistrationStore implements CredentialStore, IRegistrationChecker {
  constructor(
    private readonly db: Pick<PoolClient, 'query'>,
    readonly origins: string[],
    private readonly buyer?: string,
    private readonly legacy = false,
  ) {}

  async recordPendingChallenge(challengeId: string, buyer: string, expiresAt: string, origin: string): Promise<boolean> {
    if (!this.origins.includes(origin) || await this.hasRegistration(buyer)) return false;
    await this.clearChallenges(buyer);
    await this.db.query(
      `INSERT INTO marketplace.pending_challenges (challenge_id, app_user_id, created_at, expires_at, resolver_base_url)
       VALUES ($1, $2, $3, $4, $5)`,
      [challengeId, buyer, new Date().toISOString(), expiresAt, origin],
    );
    return true;
  }

  private async clearChallenges(buyer: string) {
    await this.db.query('DELETE FROM marketplace.pending_challenges WHERE app_user_id = $1', [buyer]);
  }

  async store(credentials: RegistrationCredentials): Promise<void> {
    let origin = credentials.resolverBaseUrl;
    // The original single-provider Compose stack advertises its mapped
    // browser port. Never use that alias as a network destination in the SDK.
    if (this.legacy && this.origins[0] === 'https://resolver:8443' && /^http:\/\/localhost:\d{1,5}$/.test(origin)) {
      origin = this.origins[0];
    }
    if (!this.origins.includes(origin)) throw new Error('Unknown resolver');
    const pending = await this.db.query(
      'SELECT app_user_id FROM marketplace.pending_challenges WHERE challenge_id = $1',
      [credentials.challengeId],
    );
    const buyer = pending.rows[0]?.app_user_id;
    if (!buyer) throw new Error('Unknown challenge');
    await lockBuyer(this.db, buyer);
    const consumed = await this.db.query(
      `DELETE FROM marketplace.pending_challenges
       WHERE challenge_id = $1 AND app_user_id = $2 AND resolver_base_url = $3 AND expires_at > clock_timestamp()`,
      [credentials.challengeId, buyer, origin],
    );
    if (consumed.rowCount !== 1 || await this.hasRegistration(buyer)) throw new Error('Inactive challenge');
    await this.db.query(
      `INSERT INTO marketplace.registrations
       (registration_id, challenge_id, resolver_base_url, user_id, app_user_id, access_token, created_at)
       VALUES ($1, $2, $3, $4, $5, $6, $7)`,
      [credentials.registrationId, credentials.challengeId, origin, credentials.userId, buyer,
        credentials.accessToken, new Date().toISOString()],
    );
  }

  async get(userId: string, resolverBaseUrl: string): Promise<RegistrationCredentials | null> {
    const result = await this.db.query(
      'SELECT * FROM marketplace.registrations WHERE user_id = $1 AND resolver_base_url = $2 AND app_user_id = $3',
      [userId, resolverBaseUrl, this.buyer],
    );
    return result.rows.length === 1 ? this.mapRow(result.rows[0]) : null;
  }

  async getAll(): Promise<RegistrationCredentials[]> {
    const result = await this.db.query('SELECT * FROM marketplace.registrations WHERE app_user_id = $1', [this.buyer]);
    return result.rows.map(this.mapRow);
  }

  async delete(): Promise<void> {
    throw new Error('Disconnect through the buyer account');
  }

  async getForAppUser(appUserId: string): Promise<RegistrationCredentials | null> {
    const result = await this.db.query(
      'SELECT * FROM marketplace.registrations WHERE app_user_id = $1 ORDER BY created_at DESC LIMIT 1',
      [appUserId],
    );
    return result.rows.length ? this.mapRow(result.rows[0]) : null;
  }

  async hasRegistration(appUserId: string): Promise<boolean> {
    return !!await this.getForAppUser(appUserId);
  }

  async deleteForAppUser(appUserId: string): Promise<boolean> {
    const pending = await this.db.query(
      `SELECT 1 FROM marketplace.purchases WHERE buyer_id = $1 AND participation_status = 'pending'
       UNION ALL SELECT 1 FROM marketplace.refund_requests
       WHERE buyer_id = $1 AND status = 'pending_confirmation' AND participation_request_id IS NOT NULL LIMIT 1`,
      [appUserId],
    );
    if (pending.rows.length) return false;
    await this.clearChallenges(appUserId);
    await this.db.query('DELETE FROM marketplace.registrations WHERE app_user_id = $1', [appUserId]);
    return true;
  }

  private mapRow(row: Record<string, unknown>): RegistrationCredentials {
    return {
      challengeId: row.challenge_id as string,
      resolverBaseUrl: row.resolver_base_url as string,
      userId: row.user_id as string,
      accessToken: row.access_token as string,
      registrationId: row.registration_id as string,
      createdAt: row.created_at as string,
    };
  }
}
