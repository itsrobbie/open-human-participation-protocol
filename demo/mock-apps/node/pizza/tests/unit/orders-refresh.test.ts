import { expect, it } from 'vitest';
import { orderRefreshInterval } from '../../client/src/lib/order-refresh';

it('keeps the order list current only while waiting for an answer', () => {
  expect(orderRefreshInterval(undefined)).toBe(false);
  expect(orderRefreshInterval([{ status: 'confirmed' }, { status: 'pending_confirmation' }])).toBe(5000);
  expect(orderRefreshInterval([{ status: 'confirmed' }, { status: 'cancelled' }])).toBe(false);
});
