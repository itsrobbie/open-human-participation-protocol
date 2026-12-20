import { binding, matchesLink, type ClientFor } from '../infrastructure/provider.js';
import type { CartItem, DeliveryAddress, Order } from '../domain/types.js';
import { DELIVERY_FEE } from '../domain/types.js';
import { OrderService, type OrderResult } from './order-service.js';
import type { PostgresRegistrationStore } from '../infrastructure/postgres-registration-store.js';

export interface CheckoutParams {
  userId: string;
  items: CartItem[];
  deliveryAddress: DeliveryAddress;
  specialInstructions?: string;
}

export interface CheckoutResult {
  success: boolean;
  order?: Order;
  error?: string;
}

/**
 * Handles standard checkout with optional single OHPP select confirmation.
 *
 * A linked (OHPP-connected) order starts pending. The SDK's getStatus only
 * succeeds for a resolved request with a verified, request-bound
 * attestation, so Pizza confirms only when that verified attestation has a
 * direct resolution and a signed "confirm" selection. Any other resolved
 * outcome denies (cancels) the order; transient errors leave it pending.
 */
export class StandardOrderService {
  constructor(
    private readonly orderService: OrderService,
    private readonly clientFor: ClientFor,
    private readonly registrationStore: Pick<PostgresRegistrationStore, 'getForAppUser'>,
  ) {}

  async checkout(params: CheckoutParams): Promise<CheckoutResult> {
    if (!params.items || params.items.length === 0) {
      return { success: false, error: 'Cart must have at least 1 item' };
    }

    if (!params.deliveryAddress?.line1 || !params.deliveryAddress?.city || !params.deliveryAddress?.postcode) {
      return { success: false, error: 'Delivery address is incomplete' };
    }

    const registration = await this.registrationStore.getForAppUser(params.userId);
    if (!registration) {
      // No OHPP - confirm directly
      const result = await this.orderService.create({
        userId: params.userId,
        items: params.items,
        deliveryAddress: params.deliveryAddress,
        specialInstructions: params.specialInstructions,
        orderMode: 'standard',
      });
      return result;
    }

    const client = await this.clientFor(registration);
    if (!client) return { success: false, error: 'OHPP provider unavailable' };

    // OHPP connected - send select confirmation request
    const subtotal = params.items.reduce((sum, item) => sum + item.totalPrice, 0);
    const total = subtotal + DELIVERY_FEE;
    const totalFormatted = `£${(total / 100).toFixed(2)}`;

    const itemList = params.items
      .map((item) => `- ${item.name} x${item.quantity}: £${(item.totalPrice / 100).toFixed(2)}`)
      .join('\n');

    const sendResult = await client.sendRequest({
      userId: registration.userId,
      type: 'select',
      action: {
        summary: `Confirm pizza order for ${totalFormatted}`,
        description: `**Your Order**\n\n${itemList}\n\nDelivery fee: £${(DELIVERY_FEE / 100).toFixed(2)}\n\nTotal: ${totalFormatted}\n\n**Delivery to**: ${params.deliveryAddress.line1}, ${params.deliveryAddress.city}\n\nAnswer yourself. Automatic or delegated answers cancel this order.`,
        category: 'orders',
      },
      options: [
        { key: 'confirm', label: `Confirm Order (${totalFormatted})` },
        { key: 'cancel', label: 'Cancel this order' },
      ],
      expiresInMs: 10 * 60 * 1000, // 10 minutes
    });

    if (!sendResult.success || !sendResult.requestId) {
      return { success: false, error: sendResult.error ?? 'Failed to send OHPP request' };
    }

    // Create order in pending state
    const result = await this.orderService.create({
      userId: params.userId,
      items: params.items,
      deliveryAddress: params.deliveryAddress,
      specialInstructions: params.specialInstructions,
      orderMode: 'standard',
      ...binding(registration),
      participationRequestId: sendResult.requestId,
    });

    return result;
  }

  async cancel(orderId: string, userId: string): Promise<OrderResult> {
    const order = await this.orderService.getById(orderId, userId);
    if (order?.status !== 'pending_confirmation' || !order.participationRequestId) {
      return this.orderService.cancel(orderId, userId);
    }

    // Cancellation stays available locally if the old provider is unavailable.
    // Never send a cancellation for a previous link to a replacement.
    const registration = await this.registrationStore.getForAppUser(userId);
    const result = await this.orderService.cancel(orderId, userId);
    if (result.success && matchesLink(order, registration)) {
      const client = await this.clientFor(registration);
      await client?.cancelRequest(order.participationRequestId, registration.userId);
    }
    return result;
  }

  /**
   * Reconcile every pending OHPP order for a user against the resolver.
   *
   * There is no push channel back to a requester app: the resolver only pushes
   * resolution events to DEVICES. So when the user answers a request on their
   * phone (or any surface other than the order-status screen), the order only
   * catches up the next time the app reads it. Call this on order-list and
   * order-detail reads so those views reflect answers made elsewhere.
   *
   * Returns the user's orders after reconciliation.
   */
  async reconcilePendingOhppOrders(userId: string): Promise<Order[]> {
    const orders = await this.orderService.getHistory(userId);
    for (const order of orders) {
      if (order.status === 'pending_confirmation' && order.participationRequestId) {
        // resolveOrder is a no-op when still pending, and settles the order
        // (confirmed/cancelled) once the request has been answered.
        await this.resolveOrder(order.id, userId);
      }
    }
    return this.orderService.getHistory(userId);
  }

  /**
   * Resolves an order based on OHPP status poll result.
   */
  async resolveOrder(orderId: string, userId: string): Promise<CheckoutResult> {
    const order = await this.orderService.getById(orderId, userId);
    if (!order || !order.participationRequestId) {
      return { success: false, error: 'Order not found or has no pending request' };
    }

    if (order.status !== 'pending_confirmation') {
      return { success: true, order }; // Already resolved; a stale poll never changes a terminal order.
    }

    // Get the Resolver's userId for status polling
    const registration = await this.registrationStore.getForAppUser(userId);
    if (!matchesLink(order, registration)) return { success: false, error: 'OHPP registration changed' };
    const client = await this.clientFor(registration);
    if (!client) return { success: false, error: 'OHPP provider unavailable' };

    const status = await client.getStatus(order.participationRequestId, registration.userId);
    if (!status.success) {
      return { success: false, error: status.error };
    }

    if (status.status === 'pending') {
      return { success: true, order }; // Still waiting
    }

    if (status.status === 'expired') {
      return this.orderService.settlePending(order.id, userId, 'cancelled', 'expired');
    }

    if (status.status === 'cancelled') {
      return this.orderService.settlePending(order.id, userId, 'cancelled', 'denied');
    }

    if (status.status === 'resolved') {
      // The SDK only returns a successful resolved result with a verified,
      // request-bound attestation. Confirm only a direct resolution whose
      // signed selection is "confirm"; every other resolved outcome (any
      // other method or selection, or no attestation) is a denial.
      const inner = status.attestation?.innerAttestation;
      const confirmed =
        inner?.resolution?.method === 'direct' && inner?.decision?.selectedOption === 'confirm';
      return this.orderService.settlePending(
        order.id, order.userId, confirmed ? 'confirmed' : 'cancelled',
        confirmed ? 'confirmed' : 'denied', inner?.resolution?.method,
      );
    }

    return { success: true, order };
  }
}
