import { describe, it, expect, vi, beforeEach } from 'vitest';
import { StandardOrderService } from '../../src/services/standard-order-service.js';
import { OrderService } from '../../src/services/order-service.js';
import type { IOrderStore, IClock } from '../../src/domain/interfaces.js';
import type { Order } from '../../src/domain/types.js';
import type { OhppRequesterClient, AttestationEnvelope } from '@ohpp/sdk';

function mockOrderStore(): IOrderStore {
  const orders = new Map<string, Order>();
  const copy = (o: Order): Order => ({ ...o, items: o.items.map((i) => ({ ...i })) });
  return {
    save: vi.fn(async (order: Order) => { orders.set(order.id, copy(order)); }),
    getById: vi.fn(async (id: string, userId: string) => {
      const o = orders.get(id); return o && o.userId === userId ? copy(o) : null;
    }),
    getByUserId: vi.fn(async (userId: string) =>
      [...orders.values()].filter((o) => o.userId === userId).map(copy)),
    getByParticipationRequestId: vi.fn(async () => null),
    updateStatus: vi.fn(async (id: string, status: Order['status'], updatedAt: string) => {
      const o = orders.get(id);
      if (o) { o.status = status; o.updatedAt = updatedAt; }
    }),
    // Faithful to the Postgres predicate: status check and write are one
    // synchronous step, so a transition that landed first always wins.
    transitionIfStatus: vi.fn(async (
      id: string, userId: string, expectedStatus: Order['status'], newStatus: Order['status'],
      participationStatus: Order['participationStatus'], updatedAt: string, resolutionMethod?: string,
    ) => {
      const o = orders.get(id);
      if (!o || o.userId !== userId || o.status !== expectedStatus) return null;
      o.status = newStatus;
      o.resolutionMethod = resolutionMethod;
      if (participationStatus !== undefined) o.participationStatus = participationStatus;
      o.updatedAt = updatedAt;
      return copy(o);
    }),
  };
}

function mockClock(): IClock {
  return { now: () => new Date('2026-08-05T12:00:00Z'), isoNow: () => '2026-08-05T12:00:00.000Z' };
}

const LINKED_REQUEST_ID = '11111111-2222-3333-4444-555555555555';

/**
 * Policy tests only: the SDK's getStatus owns shape, signature, request
 * binding and evidence checks before returning a successful resolved
 * result. These mocks stand in for that verified result, so each test
 * varies only Pizza's policy inputs — resolution method and signed
 * selection. Signature/UUID/binding regressions belong in SDK tests.
 */

interface AttestationOptions {
  requestId?: string;
  method?: string;
  selectedOption?: string;
  endpoint?: { type: string; id: string };
  extraResolution?: Record<string, unknown>;
}

/** A signed-shaped envelope as the SDK returns after successful verification. */
function makeAttestation(options: AttestationOptions = {}): AttestationEnvelope {
  return {
    innerAttestation: {
      id: 'att-1',
      requestId: options.requestId ?? LINKED_REQUEST_ID,
      version: '1.0',
      decision: {
        selectedOption: options.selectedOption ?? 'confirm',
        timestamp: '2026-08-05T12:00:00.000Z',
      },
      resolution: {
        method: (options.method ?? 'direct') as AttestationEnvelope['innerAttestation']['resolution']['method'],
        endpoint: options.endpoint ?? { type: 'browser', id: 'web:user-1' },
        ...(options.extraResolution ?? {}),
      } as AttestationEnvelope['innerAttestation']['resolution'],
      signature: { algorithm: 'ES256', value: 'c2ln', keyId: 'key-1' },
      issuedAt: '2026-08-05T12:00:00.000Z',
    },
    outerSignature: { algorithm: 'ES256', value: 'b3V0ZXI', keyId: 'key-1' },
    issuedAt: '2026-08-05T12:00:00.000Z',
  };
}

/** SDK-shaped resolved result: decision fields are projected from the verified attestation. */
function resolvedWith(attestation: AttestationEnvelope) {
  return {
    success: true,
    status: 'resolved' as const,
    attestation,
    selectedOption: attestation.innerAttestation.decision.selectedOption,
  };
}

function mockOhppClient(sendSuccess = true): OhppRequesterClient {
  return {
    sendRequest: vi.fn().mockResolvedValue(
      sendSuccess ? { success: true, requestId: LINKED_REQUEST_ID } : { success: false, error: 'Resolver error' },
    ),
    getStatus: vi.fn().mockResolvedValue({ success: true, status: 'pending' }),
    cancelRequest: vi.fn().mockResolvedValue({ success: true }),
  } as unknown as OhppRequesterClient;
}

function mockRegistrationStore(connected = true) {
  const link = {
    challengeId: 'ch', resolverBaseUrl: 'https://resolver:8443', userId: 'resolver-user-id',
    accessToken: 'tok', registrationId: 'r1', createdAt: '2026-07-01T10:00:00Z',
  };
  return { getForAppUser: vi.fn(async (_user: string) => connected ? link : null) };
}

const validItems = [{ id: 'i1', menuItemId: 'margherita', name: 'Margherita', quantity: 1, unitPrice: 999, totalPrice: 999 }];
const validAddress = { line1: '42 Smith St', city: 'London', postcode: 'SW1A 1AA' };

function setupWithStatus(statusResult: unknown) {
  const client = mockOhppClient();
  (client.getStatus as ReturnType<typeof vi.fn>).mockResolvedValue(statusResult);
  const store = mockOrderStore();
  const orderService = new OrderService(store, mockClock());
  const service = new StandardOrderService(orderService, async () => client, mockRegistrationStore());
  return { client, orderService, service };
}

describe('StandardOrderService', () => {
  let service: StandardOrderService;
  let ohppClient: OhppRequesterClient;

  beforeEach(() => {
    ohppClient = mockOhppClient();
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    service = new StandardOrderService(orderService, async () => ohppClient, mockRegistrationStore());
  });

  it('keeps the verified origin and method in history across an explicit relink', async () => {
    const links = mockRegistrationStore();
    const first = (await links.getForAppUser('user-1'))!;
    const second = { ...first, resolverBaseUrl: 'https://alternate:8443', challengeId: 'new' };
    const orders = new OrderService(mockOrderStore(), mockClock());
    const reference = mockOhppClient();
    const alternate = mockOhppClient();
    vi.mocked(reference.getStatus).mockResolvedValue(resolvedWith(makeAttestation()));
    const clientFor = vi.fn(async (link) => link.challengeId === first.challengeId ? reference : alternate);
    const svc = new StandardOrderService(orders, clientFor, links);
    const input = { userId: 'user-1', items: validItems, deliveryAddress: validAddress };
    const checkout = await svc.checkout(input);
    await svc.resolveOrder(checkout.order!.id, input.userId);
    vi.mocked(links.getForAppUser).mockResolvedValue(second);
    await svc.checkout(input);
    expect(alternate.sendRequest).toHaveBeenCalledOnce();
    expect(await orders.getHistory(input.userId)).toMatchObject([
      { resolverBaseUrl: first.resolverBaseUrl, resolutionMethod: 'direct', status: 'confirmed' },
      { resolverBaseUrl: second.resolverBaseUrl, status: 'pending_confirmation' },
    ]);
  });

  it.each([
    { resolverBaseUrl: 'https://alternate:8443' }, { challengeId: 'other' }, { registrationId: 'other' },
  ])('refuses to poll an order after changing %o', async change => {
    const links = mockRegistrationStore();
    const orders = new OrderService(mockOrderStore(), mockClock());
    const svc = new StandardOrderService(orders, async () => ohppClient, links);
    const { order } = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const original = (await links.getForAppUser('user-1'))!;
    vi.mocked(links.getForAppUser).mockResolvedValue({ ...original, ...change });
    expect((await svc.resolveOrder(order!.id, 'user-1')).success).toBe(false);
    expect(ohppClient.getStatus).not.toHaveBeenCalled();
    expect((await svc.cancel(order!.id, 'user-1')).order?.status).toBe('cancelled');
    expect(ohppClient.cancelRequest).not.toHaveBeenCalled();
  });

  it('cancels a pending standard request with the linked provider user', async () => {
    const { order } = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    await service.cancel(order!.id, 'user-1');
    expect(ohppClient.cancelRequest).toHaveBeenCalledWith(LINKED_REQUEST_ID, 'resolver-user-id');
  });

  it('fails closed when a stored link is no longer configured', async () => {
    const orders = new OrderService(mockOrderStore(), mockClock());
    const svc = new StandardOrderService(orders, async () => null, mockRegistrationStore());
    expect((await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress })).success).toBe(false);
    expect(await orders.getHistory('user-1')).toEqual([]);
  });

  it('checkout_ohppConnected_sendsSelectRequest', async () => {
    const result = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    expect(result.success).toBe(true);
    expect(ohppClient.sendRequest).toHaveBeenCalledTimes(1);
    const { action, options } = vi.mocked(ohppClient.sendRequest).mock.calls[0][0];
    expect(action.description).toContain('\n\nDelivery fee: £2.99\n\nTotal: £12.98');
    expect(action.description).toContain('Answer yourself. Automatic or delegated answers cancel this order.');
    expect(options).toContainEqual({ key: 'cancel', label: 'Cancel this order' });
    expect(result.order?.status).toBe('pending_confirmation');
    expect(result.order?.participationRequestId).toBe(LINKED_REQUEST_ID);
    expect(result.order).toMatchObject({ resolverBaseUrl: 'https://resolver:8443', challengeId: 'ch', registrationId: 'r1' });
  });

  it('checkout_ohppNotConnected_confirmsDirectly', async () => {
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    service = new StandardOrderService(orderService, async () => mockOhppClient(), mockRegistrationStore(false));

    const result = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('confirmed');
  });

  it('checkout_invalidAddress_returnsError', async () => {
    const result = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: { line1: '', city: '', postcode: '' } });
    expect(result.success).toBe(false);
    expect(result.error).toContain('address');
  });

  it('resolveOrder_directSignedConfirm_advancesToConfirmed', async () => {
    const { service: svc } = setupWithStatus(resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'confirm' })));

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('confirmed');
    expect(result.order?.participationStatus).toBe('confirmed');
  });


  it('resolveOrder_directSignedCancel_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus(resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'cancel' })));

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('cancelled');
    expect(result.order?.participationStatus).toBe('denied');
  });

  it('resolveOrder_autoApprovedSignedConfirm_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus(resolvedWith(makeAttestation({
      method: 'auto-approved',
      selectedOption: 'confirm',
      endpoint: { type: 'rule', id: 'rule-1' },
      extraResolution: { autoApproveRule: 'Always confirm lunch' },
    })));

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
    expect(result.order?.participationStatus).toBe('denied');
  });

  it('resolveOrder_delegatedSignedConfirm_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus(resolvedWith(makeAttestation({
      method: 'delegated',
      selectedOption: 'confirm',
      extraResolution: { delegatedTo: 'delegate-1' },
    })));

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
  });

  it('resolveOrder_unknownMethodSignedConfirm_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus(resolvedWith(makeAttestation({ method: 'something-else', selectedOption: 'confirm' })));

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
  });


  it('resolveOrder_missingAttestation_cancelsOrder', async () => {
    // An unsigned top-level projection alone is never sufficient evidence.
    const { service: svc } = setupWithStatus({ success: true, status: 'resolved', selectedOption: 'confirm' });

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
    expect(result.order?.participationStatus).toBe('denied');
  });


  it('resolveOrder_signedCancelBeatsUnsignedConfirmProjection_cancelsOrder', async () => {
    const attestation = makeAttestation({ method: 'direct', selectedOption: 'cancel' });
    const { service: svc } = setupWithStatus({ success: true, status: 'resolved', attestation, selectedOption: 'confirm' });

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
  });

  it('resolveOrder_transientError_leavesOrderPending', async () => {
    const { service: svc } = setupWithStatus({ success: false, error: 'Resolver unreachable' });

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.success).toBe(false);
    expect(result.error).toContain('unreachable');
    expect(checkout.order!.status).toBe('pending_confirmation');
  });

  it('resolveOrder_expired_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus({ success: true, status: 'expired' });

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.success).toBe(true);
    expect(result.order?.status).toBe('cancelled');
    expect(result.order?.participationStatus).toBe('expired');
  });

  it('resolveOrder_cancelled_cancelsOrder', async () => {
    const { service: svc } = setupWithStatus({ success: true, status: 'cancelled' });

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const result = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
  });

  it('resolveOrder_stalePoll_doesNotChangeTerminalOrder', async () => {
    const client = mockOhppClient();
    const getStatus = client.getStatus as ReturnType<typeof vi.fn>;
    getStatus.mockResolvedValue(resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'confirm' })));
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    const svc = new StandardOrderService(orderService, async () => client, mockRegistrationStore());

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const first = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(first.order?.status).toBe('confirmed');

    // A later stale poll reporting a denial must not move the terminal order.
    getStatus.mockResolvedValue(resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'cancel' })));
    const second = await svc.resolveOrder(checkout.order!.id, 'user-1');
    expect(second.order?.status).toBe('confirmed');
    expect(await orderService.getById(checkout.order!.id, 'user-1')).toMatchObject({ status: 'confirmed' });
  });


  it('resolveOrder_cancelLandsAtStoreWrite_lateConfirmDoesNotOverwrite', async () => {
    const client = mockOhppClient();
    (client.getStatus as ReturnType<typeof vi.fn>).mockResolvedValue(
      resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'confirm' })),
    );
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    const svc = new StandardOrderService(orderService, async () => client, mockRegistrationStore());

    const checkout = await svc.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const id = checkout.order!.id;

    // Land an ordinary cancellation at the exact moment settlement reaches
    // the store: after any snapshot read/validation, before the write. The
    // first writer must win; the late confirmation must not overwrite it.
    let fired = false;
    const landCancelFirst = async () => {
      if (fired) return;
      fired = true;
      await orderService.cancel(id, 'user-1');
    };
    const realSave = store.save;
    store.save = vi.fn(async (...args: Parameters<typeof realSave>) => {
      await landCancelFirst();
      return realSave(...args);
    });
    const realTransition = store.transitionIfStatus;
    store.transitionIfStatus = vi.fn(async (...args: Parameters<typeof realTransition>) => {
      await landCancelFirst();
      return realTransition(...args);
    });

    const result = await svc.resolveOrder(id, 'user-1');
    expect(result.order?.status).toBe('cancelled');
    expect(result.order?.participationStatus).not.toBe('confirmed');
    expect(await orderService.getById(id, 'user-1')).toMatchObject({ status: 'cancelled' });
    expect((await orderService.getById(id, 'user-1'))?.participationStatus).not.toBe('confirmed');
  });

  // Reconcile-on-read: a request answered on another surface (e.g. the phone)
  // must settle the order the next time the app reads it, without the user
  // sitting on the order-status polling screen.
  it('reconcilePendingOhppOrders_settlesAnsweredOrder', async () => {
    const client = mockOhppClient();
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    service = new StandardOrderService(orderService, async () => client, mockRegistrationStore());

    // Order created pending; the user then answered "cancel" on their device.
    const checkout = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    expect(checkout.order?.status).toBe('pending_confirmation');
    (client.getStatus as ReturnType<typeof vi.fn>).mockResolvedValue(
      resolvedWith(makeAttestation({ method: 'direct', selectedOption: 'cancel' })),
    );

    const settled = await service.reconcilePendingOhppOrders('user-1');

    expect(settled.map((o) => o.status)).toContain('cancelled');
    // And re-reading history returns the settled state.
    const history = await orderService.getHistory('user-1');
    expect(history.find((o) => o.id === checkout.order!.id)?.status).toBe('cancelled');
  });

  it('reconcilePendingOhppOrders_leavesStillPendingUntouched', async () => {
    const client = mockOhppClient(); // getStatus defaults to pending
    const store = mockOrderStore();
    const orderService = new OrderService(store, mockClock());
    service = new StandardOrderService(orderService, async () => client, mockRegistrationStore());

    const checkout = await service.checkout({ userId: 'user-1', items: validItems, deliveryAddress: validAddress });
    const settled = await service.reconcilePendingOhppOrders('user-1');

    // Still pending: unchanged, not errored.
    expect(settled.find((o) => o.id === checkout.order!.id)?.status).toBe('pending_confirmation');
  });
});
