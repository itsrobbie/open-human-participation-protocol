import type { Order } from '../../../src/domain/types.ts';

// Reading orders reconciles outstanding requests with the selected provider.
export function orderRefreshInterval(orders?: ReadonlyArray<Pick<Order, 'status'>>) {
  return orders?.some(order => order.status === 'pending_confirmation') ? 5000 : false;
}
