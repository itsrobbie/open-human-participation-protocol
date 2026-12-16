// Run inside a running test Pizza container with make test-pizza-postgres.
// This check owns database rollback and conditional settlement. Controller retry policy is tested in isolation.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import pg from 'pg';
import { PostgresOrderStore } from './dist/infrastructure/postgres-order-store.js';
import { PostgresFlowStore } from './dist/infrastructure/postgres-flow-store.js';

const connectionString = process.env.WORLD_DATABASE_CONNECTION_STRING;
assert.ok(connectionString, 'Run against the Pizza test stack');
const pool = new pg.Pool({ connectionString });
const store = new PostgresFlowStore(pool);
const now = new Date().toISOString();
const userId = randomUUID();
const transactionId = randomUUID();
const flow = {
  id: randomUUID(), userId, transactionId, status: 'in_progress',
  currentStep: 7, totalSteps: 7, activeRequestId: randomUUID(),
  selections: {}, createdAt: now, updatedAt: now,
};
const order = {
  id: randomUUID(), userId, transactionId, items: [], status: 'confirmed',
  orderMode: 'ohpp-pizza', subtotal: 100, deliveryFee: 0, tip: 0, total: 100,
  createdAt: now, updatedAt: now,
};

async function observe() {
  const { rows } = await pool.query(
    `SELECT f.status, count(o.id)::int AS orders
       FROM pizza.ohpp_pizza_flows f
       LEFT JOIN pizza.orders o ON o.transaction_id = f.transaction_id AND o.user_id = f.user_id
      WHERE f.id = $1 AND f.user_id = $2 GROUP BY f.status`,
    [flow.id, userId],
  );
  return rows[0];
}

const orders = new PostgresOrderStore(pool);
const firstId = randomUUID();
const secondId = randomUUID();
function pendingOrder(id) {
  return {
    id, userId, items: [], subtotal: 100, deliveryFee: 0, tip: 0, total: 100,
    status: 'pending_confirmation', orderMode: 'standard',
    participationRequestId: randomUUID(), participationStatus: 'pending',
    createdAt: now, updatedAt: now,
  };
}

async function observeOrder(id) {
  const { rows } = await pool.query(
    'SELECT status, participation_status AS "participationStatus" FROM pizza.orders WHERE id = $1',
    [id],
  );
  return rows[0];
}

try {
  await store.save(flow);
  // A NOT NULL violation proves the insert ran after the guarded flow update.
  await assert.rejects(store.completeWithOrder(flow, { ...order, total: null }), {
    code: '23502', table: 'orders', column: 'total',
  });
  assert.deepEqual(await observe(), { status: 'in_progress', orders: 0 });
  assert.equal(await store.completeWithOrder(flow, order), true);
  assert.deepEqual(await observe(), { status: 'completed', orders: 1 });
  console.log('Pizza completion rolled back on insert failure and committed once on retry.');

  await orders.save(pendingOrder(firstId));
  await orders.save(pendingOrder(secondId));

  // Cancellation lands first; a late decision confirmation must lose and
  // must not overwrite either the status or the participation outcome.
  const cancelled = await orders.transitionIfStatus(firstId, userId, 'pending_confirmation', 'cancelled', undefined, now);
  assert.equal(cancelled?.status, 'cancelled');
  assert.equal(cancelled?.participationStatus, 'pending');
  assert.equal(
    await orders.transitionIfStatus(firstId, userId, 'pending_confirmation', 'confirmed', 'confirmed', now),
    null,
  );
  assert.deepEqual(await observeOrder(firstId), { status: 'cancelled', participationStatus: 'pending' });

  // Decision lands first with its outcome persisted atomically; a second
  // settle (either direction) cannot move the order again.
  const confirmed = await orders.transitionIfStatus(secondId, userId, 'pending_confirmation', 'confirmed', 'confirmed', now);
  assert.equal(confirmed?.status, 'confirmed');
  assert.equal(confirmed?.participationStatus, 'confirmed');
  assert.equal(
    await orders.transitionIfStatus(secondId, userId, 'pending_confirmation', 'cancelled', 'denied', now),
    null,
  );
  assert.deepEqual(await observeOrder(secondId), { status: 'confirmed', participationStatus: 'confirmed' });

  console.log('Pizza pending settlement applied once from pending_confirmation with participation status.');
} finally {
  try {
    await pool.query('DELETE FROM pizza.orders WHERE id = ANY($1) AND user_id = $2', [[firstId, secondId], userId]);
    await pool.query('DELETE FROM pizza.orders WHERE id = $1 AND user_id = $2', [order.id, userId]);
    await pool.query('DELETE FROM pizza.ohpp_pizza_flows WHERE id = $1 AND user_id = $2', [flow.id, userId]);
  } finally {
    await pool.end();
  }
}
