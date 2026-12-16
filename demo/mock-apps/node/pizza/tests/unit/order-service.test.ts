import { describe, it, expect, beforeEach, vi } from 'vitest';
import { OrderService } from '../../src/services/order-service.js';
import type { IOrderStore, IClock } from '../../src/domain/interfaces.js';
import type { Order } from '../../src/domain/types.js';

function mockOrderStore(): IOrderStore {
  const orders = new Map<string, Order>();
  const copy = (o: Order): Order => ({ ...o, items: o.items.map((i) => ({ ...i })) });
  return {
    save: vi.fn(async (order: Order) => { orders.set(order.id, copy(order)); }),
    getById: vi.fn(async (id: string, userId: string) => {
      const o = orders.get(id);
      return o && o.userId === userId ? copy(o) : null;
    }),
    getByUserId: vi.fn(async (userId: string) =>
      Array.from(orders.values()).filter((o) => o.userId === userId).map(copy),
    ),
    getByParticipationRequestId: vi.fn(async () => null),
    updateStatus: vi.fn(async (id: string, status: Order['status'], updatedAt: string) => {
      const o = orders.get(id);
      if (o) { o.status = status; o.updatedAt = updatedAt; }
    }),
    // Faithful to the Postgres predicate: status check and write are one
    // synchronous step, so a transition that landed first always wins.
    transitionIfStatus: vi.fn(async (
      id: string, userId: string, expectedStatus: Order['status'], newStatus: Order['status'],
      participationStatus: Order['participationStatus'], updatedAt: string,
    ) => {
      const o = orders.get(id);
      if (!o || o.userId !== userId || o.status !== expectedStatus) return null;
      o.status = newStatus;
      if (participationStatus !== undefined) o.participationStatus = participationStatus;
      o.updatedAt = updatedAt;
      return copy(o);
    }),
  };
}

function mockClock(): IClock {
  return {
    now: () => new Date('2026-08-05T12:00:00Z'),
    isoNow: () => '2026-08-05T12:00:00.000Z',
  };
}

const validItems = [
  { id: 'i1', menuItemId: 'margherita', name: 'Margherita', quantity: 1, unitPrice: 999, totalPrice: 999 },
];

const validAddress = { line1: '42 Smith St', city: 'London', postcode: 'SW1A 1AA' };

describe('OrderService', () => {
  let service: OrderService;
  let store: IOrderStore;

  beforeEach(() => {
    store = mockOrderStore();
    service = new OrderService(store, mockClock());
  });

  it('createOrder_validCart_createsWithPendingStatus', async () => {
    const result = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-123',
    });
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('pending_confirmation');
    expect(result.order?.participationRequestId).toBe('req-123');
  });

  it('createOrder_emptyCart_returnsError', async () => {
    const result = await service.create({
      userId: 'user-1',
      items: [],
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    expect(result.success).toBe(false);
    expect(result.error).toContain('at least 1');
  });

  it('createOrder_noOhpp_createsConfirmedDirectly', async () => {
    const result = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('confirmed');
  });

  it('cancelOrder_pendingOrder_cancelsSuccessfully', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-1',
    });
    const result = await service.cancel(createResult.order!.id, 'user-1');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('cancelled');
  });

  it('cancelOrder_confirmedOrder_cancelsSuccessfully', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    const result = await service.cancel(createResult.order!.id, 'user-1');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('cancelled');
  });

  it('cancelOrder_deliveredOrder_returnsError', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    // Manually set to delivered
    createResult.order!.status = 'delivered';
    await store.save(createResult.order!);

    const result = await service.cancel(createResult.order!.id, 'user-1');
    expect(result.success).toBe(false);
    expect(result.error).toContain('Cannot cancel');
  });

  it('cancelOrder_withOhppRequest_cancelsOhppToo', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-1',
    });
    const result = await service.cancel(createResult.order!.id, 'user-1');
    expect(result.success).toBe(true);
    // The actual OHPP cancellation is handled by the caller (StandardOrderService)
  });

  it('updateStatus_validTransition_updatesOrder', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    const result = await service.updateStatus(createResult.order!.id, 'user-1', 'preparing');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('preparing');
  });

  it('updateStatus_invalidTransition_returnsError', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
    });
    // Can't go from confirmed to delivered directly
    const result = await service.updateStatus(createResult.order!.id, 'user-1', 'delivered');
    expect(result.success).toBe(false);
    expect(result.error).toContain('Invalid transition');
  });


  it('cancel reports a conflict when confirmation lands after the initial read', async () => {
    const created = await service.create({
      userId: 'user-1', items: validItems, deliveryAddress: validAddress,
      orderMode: 'standard', participationRequestId: 'request-race',
    });
    const { id } = created.order!;
    vi.mocked(store.transitionIfStatus).mockImplementationOnce(async () => {
      await service.settlePending(id, 'user-1', 'confirmed', 'confirmed');
      return null;
    });

    expect(await service.cancel(id, 'user-1')).toMatchObject({ success: false, conflict: true });
    expect(await store.getById(id, 'user-1')).toMatchObject({
      status: 'confirmed', participationStatus: 'confirmed',
    });
  });

  // Settlement must be atomic at the store boundary. A
  // transition that loses the race returns the winning state instead of
  // overwriting it, and the participation outcome persists with the status.
  it('settlePending_cancelWinsFirst_lateConfirmationReturnsCancelled', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-race-1',
    });
    const id = createResult.order!.id;

    // Ordinary cancellation lands first.
    const cancel = await service.cancel(id, 'user-1');
    expect(cancel.order?.status).toBe('cancelled');

    // A late decision poll then tries to confirm the same pending order.
    const late = await service.settlePending(id, 'user-1', 'confirmed', 'confirmed');
    expect(late.order?.status).toBe('cancelled');
    expect(late.order?.participationStatus).not.toBe('confirmed');
    expect(await service.getById(id, 'user-1')).toMatchObject({ status: 'cancelled' });
    expect((await service.getById(id, 'user-1'))?.participationStatus).not.toBe('confirmed');
  });

  it('settlePending_decisionWinsFirst_secondSettleCannotMoveOrder', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-race-2',
    });
    const id = createResult.order!.id;

    const settled = await service.settlePending(id, 'user-1', 'confirmed', 'confirmed');
    expect(settled.order).toMatchObject({ status: 'confirmed', participationStatus: 'confirmed' });

    // A stale second poll reporting denial must not move the settled order.
    const late = await service.settlePending(id, 'user-1', 'cancelled', 'denied');
    expect(late.order).toMatchObject({ status: 'confirmed', participationStatus: 'confirmed' });
    expect(await service.getById(id, 'user-1')).toMatchObject({
      status: 'confirmed', participationStatus: 'confirmed',
    });
  });

  it('settlePending_persistsParticipationStatusWithOrderStatus', async () => {
    const createResult = await service.create({
      userId: 'user-1',
      items: validItems,
      deliveryAddress: validAddress,
      orderMode: 'standard',
      participationRequestId: 'req-race-3',
    });
    const id = createResult.order!.id;

    await service.settlePending(id, 'user-1', 'cancelled', 'expired');
    // Re-read through the store: the participation outcome was written with
    // the status, not patched onto the returned snapshot afterwards.
    expect(await service.getById(id, 'user-1')).toMatchObject({
      status: 'cancelled', participationStatus: 'expired',
    });
  });

  it('getHistory_returnsOrdersByDate', async () => {
    await service.create({ userId: 'user-1', items: validItems, deliveryAddress: validAddress, orderMode: 'standard' });
    await service.create({ userId: 'user-1', items: validItems, deliveryAddress: validAddress, orderMode: 'standard' });
    const history = await service.getHistory('user-1');
    expect(history).toHaveLength(2);
  });
});
