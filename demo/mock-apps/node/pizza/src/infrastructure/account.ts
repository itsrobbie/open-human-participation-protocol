import type { Pool, PoolClient } from 'pg';

export async function transaction<T>(pool: Pool | PoolClient, work: (db: PoolClient) => Promise<T>): Promise<T> {
  // A flow completion inside an account transaction shares its commit.
  if ('release' in pool) {
    // The controller catches completion failures to offer a retry. Revert
    // the flow claim even when the failure occurred before the insert ran.
    await pool.query('SAVEPOINT pizza_completion');
    try {
      const result = await work(pool);
      await pool.query('RELEASE SAVEPOINT pizza_completion');
      return result;
    } catch (err) {
      await pool.query('ROLLBACK TO SAVEPOINT pizza_completion');
      throw err;
    }
  }
  const db = await pool.connect();
  try {
    await db.query('BEGIN');
    const result = await work(db);
    await db.query('COMMIT');
    return result;
  } catch (err) {
    await db.query('ROLLBACK').catch(() => undefined);
    throw err;
  } finally {
    db.release();
  }
}

// Serialize link changes with the entire send/poll/cancel and its local write.
// A row lock alone cannot protect the interval when an account has no link.
export function withAccount<T>(pool: Pool, userId: string, work: (db: PoolClient) => Promise<T>): Promise<T> {
  return transaction(pool, async db => {
    await db.query("SELECT pg_advisory_xact_lock(hashtext('pizza'), hashtext($1))", [userId]);
    return work(db);
  });
}
