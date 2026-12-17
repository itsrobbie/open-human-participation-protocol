import { v4 as uuid } from 'uuid';
import type { OhppRequesterClient, RegistrationCredentials, CrossProviderVerification } from '@ohpp/sdk';
import type { IPurchaseStore, IProductStore, IClock, IRegistrationChecker } from '../domain/interfaces.js';
import type { LinkBinding, Purchase, PurchaseItem, ShippingAddress } from '../domain/types.js';
import {
  HIGH_VALUE_THRESHOLD,
  SHIPPING_COST,
  MAX_DELIVERY_DAYS,
  BUSINESS_HOURS,
} from '../domain/types.js';

function binding(link: RegistrationCredentials, requestId: string): LinkBinding {
  return { resolverBaseUrl: link.resolverBaseUrl, challengeId: link.challengeId, requestId };
}

function matches(link: RegistrationCredentials | null, purchase: Purchase, expected?: LinkBinding): link is RegistrationCredentials {
  return !!link && !!expected && expected.requestId === purchase.participationRequestId &&
    expected.resolverBaseUrl === link.resolverBaseUrl && expected.challengeId === link.challengeId;
}

export interface CreatePurchaseParams {
  agent?: boolean;
  buyerId: string;
  items: { productId: string; quantity: number }[];
  shippingAddress: ShippingAddress;
}

export interface ResolveBundleParams {
  buyerId: string;
  selectedProductIds: string[];
  minItems: number;
  maxItems: number;
  shippingAddress: ShippingAddress;
}

export interface PurchaseResult {
  success: boolean;
  purchase?: Purchase;
  error?: string;
}

export class PurchaseService {
  constructor(
    private readonly purchaseStore: IPurchaseStore,
    private readonly productStore: IProductStore,
    private readonly ohppClient: OhppRequesterClient | null,
    private readonly registrationChecker: IRegistrationChecker,
    private readonly clock: IClock,
    private readonly forwardTo?: string,
  ) {}

  private async takeStock(items: { productId: string; quantity: number }[]) {
    for (const item of items) {
      if (!await this.productStore.decrementStock(item.productId, item.quantity)) {
        // Roll back the entire purchase, including earlier items.
        throw new Error('Insufficient stock');
      }
    }
  }

  async createPurchase(params: CreatePurchaseParams): Promise<PurchaseResult> {
    if (!Array.isArray(params.items) || !params.items.length || !params.shippingAddress ||
        params.items.some(item => !item || typeof item.productId !== 'string' ||
          !Number.isSafeInteger(item.quantity) || item.quantity <= 0)) {
      return { success: false, error: 'Valid items and shipping address required' };
    }
    const purchaseItems: PurchaseItem[] = [];
    for (const item of params.items) {
      const product = await this.productStore.getById(item.productId);
      if (!product) {
        return { success: false, error: `Product ${item.productId} not found` };
      }
      if (product.stock === 0) {
        return { success: false, error: `Product "${product.name}" is out of stock` };
      }
      if (product.stock < item.quantity) {
        return { success: false, error: `Insufficient stock for "${product.name}" (available: ${product.stock})` };
      }
      purchaseItems.push({
        productId: product.id,
        productName: product.name,
        quantity: item.quantity,
        unitPrice: product.price,
        totalPrice: product.price * item.quantity,
      });
    }

    const subtotal = purchaseItems.reduce((sum, i) => sum + i.totalPrice, 0);
    const total = subtotal + SHIPPING_COST;
    const isHighValue = total >= HIGH_VALUE_THRESHOLD;

    const registration = await this.registrationChecker.getForAppUser(params.buyerId);
    if (params.agent && (!registration || isHighValue || params.items.length !== 1 || params.items[0].quantity !== 1)) {
      return { success: false, error: 'Agent requires a linked account and one low-value item' };
    }

    if (!registration) {
      // No OHPP - confirm directly and decrement stock
      await this.takeStock(params.items);

      const purchase: Purchase = {
        id: uuid().replace(/-/g, ''),
        buyerId: params.buyerId,
        items: purchaseItems,
        subtotal,
        shippingCost: SHIPPING_COST,
        total,
        status: 'confirmed',
        shippingAddress: params.shippingAddress,
        createdAt: this.clock.isoNow(),
        updatedAt: this.clock.isoNow(),
      };

      await this.purchaseStore.save(purchase);
      return { success: true, purchase };
    }

    if (!this.ohppClient) return { success: false, error: 'Provider no longer configured' };
    const expiresAt = new Date(this.clock.now().getTime() + (isHighValue ? 15 : 10) * 60_000);
    // Send request using the Resolver's userId (not the app's internal userId)
    const totalFormatted = `£${(total / 100).toFixed(2)}`;
    const itemList = purchaseItems
      .map((i) => `- ${i.productName} x${i.quantity}: £${(i.totalPrice / 100).toFixed(2)}`)
      .join('\n');

    const sendParams = isHighValue
      ? {
          userId: registration.userId,
          type: 'signature' as const,
          action: {
            summary: `Sign for high-value purchase of ${totalFormatted}`,
            description: `**Your Purchase**\n\n${itemList}\n\n**Total**: ${totalFormatted}\n\nThis purchase requires your signature due to its value.`,
            category: 'purchases',
          },
          expiresAt,
        }
      : {
          userId: registration.userId,
          type: 'select' as const,
          action: {
            summary: `Confirm purchase of ${totalFormatted}`,
            description: `**Your Purchase**\n\n${itemList}\n\n**Shipping to**: ${params.shippingAddress.line1}, ${params.shippingAddress.city}`,
            category: 'purchases',
          },
          options: [
            { key: 'confirm', label: `Confirm Purchase (${totalFormatted})` },
            { key: 'cancel', label: 'Cancel' },
          ],
          expiresAt,
        };

    const sendResult = await this.ohppClient.sendRequest(sendParams);

    if (!sendResult.success || !sendResult.requestId) {
      return { success: false, error: sendResult.error ?? 'Failed to send OHPP request' };
    }

    const purchase: Purchase = {
      id: uuid().replace(/-/g, ''),
      buyerId: params.buyerId,
      items: purchaseItems,
      subtotal,
      shippingCost: SHIPPING_COST,
      total,
      status: 'pending_confirmation',
      shippingAddress: params.shippingAddress,
      evidence: {
        ...binding(registration, sendResult.requestId), type: sendParams.type, agent: params.agent,
        expiresAt: expiresAt.toISOString(),
        forwardTo: isHighValue ? undefined : this.forwardTo,
      },
      participationRequestId: sendResult.requestId,
      participationStatus: 'pending',
      createdAt: this.clock.isoNow(),
      updatedAt: this.clock.isoNow(),
    };

    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  /**
   * Starts a bundle purchase by sending a multiselect OHPP request
   * with all bundle-eligible products as options.
   */
  async startBundlePurchase(buyerId: string, shippingAddress: ShippingAddress): Promise<PurchaseResult> {
    const registration = await this.registrationChecker.getForAppUser(buyerId);
    if (!registration || !this.ohppClient) {
      return { success: false, error: 'OHPP connection required for bundle purchases' };
    }

    const allProducts = await this.productStore.getAll();
    const bundleProducts = allProducts.filter((p) => p.bundleEligible && p.stock > 0);

    if (bundleProducts.length < 2) {
      return { success: false, error: 'Not enough bundle-eligible products available' };
    }

    const options = bundleProducts.map((p) => ({
      key: p.id,
      label: `${p.name} (£${(p.price / 100).toFixed(2)})`,
    }));

    const expiresAt = new Date(this.clock.now().getTime() + 10 * 60_000);
    const sendResult = await this.ohppClient.sendRequest({
      userId: registration.userId,
      type: 'multiselect',
      action: {
        summary: 'Choose items for your bundle deal',
        description: 'Select 2-5 items to include in your bundle. Shipping is included.',
        category: 'purchases',
      },
      options,
      inputValidation: { min: 2, max: 5 },
      expiresAt,
    });

    if (!sendResult.success || !sendResult.requestId) {
      return { success: false, error: sendResult.error ?? 'Failed to send bundle OHPP request' };
    }

    // Create a placeholder purchase in pending state
    const purchase: Purchase = {
      id: uuid().replace(/-/g, ''),
      buyerId,
      items: [], // populated on resolution
      subtotal: 0,
      shippingCost: SHIPPING_COST,
      total: SHIPPING_COST,
      status: 'pending_confirmation',
      shippingAddress,
      evidence: { ...binding(registration, sendResult.requestId), type: 'multiselect', expiresAt: expiresAt.toISOString() },
      participationRequestId: sendResult.requestId,
      participationStatus: 'pending',
      createdAt: this.clock.isoNow(),
      updatedAt: this.clock.isoNow(),
    };

    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  /**
   * Validates and finalises a bundle selection (called internally during resolution).
   */
  async resolveBundle(params: ResolveBundleParams): Promise<PurchaseResult> {
    if (params.selectedProductIds.length < params.minItems) {
      return { success: false, error: `Bundle requires at least ${params.minItems} items` };
    }
    if (params.selectedProductIds.length > params.maxItems) {
      return { success: false, error: `Bundle allows at most ${params.maxItems} items` };
    }

    const purchaseItems: PurchaseItem[] = [];
    for (const productId of params.selectedProductIds) {
      const product = await this.productStore.getById(productId);
      if (!product) {
        return { success: false, error: `Product "${productId}" not found` };
      }
      purchaseItems.push({
        productId: product.id,
        productName: product.name,
        quantity: 1,
        unitPrice: product.price,
        totalPrice: product.price,
      });
    }

    const subtotal = purchaseItems.reduce((sum, i) => sum + i.totalPrice, 0);
    const total = subtotal + SHIPPING_COST;

    const purchase: Purchase = {
      id: uuid().replace(/-/g, ''),
      buyerId: params.buyerId,
      items: purchaseItems,
      subtotal,
      shippingCost: SHIPPING_COST,
      total,
      status: 'pending_confirmation',
      shippingAddress: params.shippingAddress,
      createdAt: this.clock.isoNow(),
      updatedAt: this.clock.isoNow(),
    };

    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  async resolveDeliverySlot(
    purchaseId: string,
    buyerId: string,
    deliverySlot: string,
  ): Promise<PurchaseResult> {
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase) {
      return { success: false, error: 'Purchase not found' };
    }

    const slotDate = new Date(deliverySlot);
    const now = this.clock.now();

    if (slotDate.getTime() <= now.getTime()) {
      return { success: false, error: 'Delivery slot cannot be in the past' };
    }

    const hour = slotDate.getUTCHours();
    if (hour < BUSINESS_HOURS.start || hour >= BUSINESS_HOURS.end) {
      return { success: false, error: `Delivery slot must be within business hours (${BUSINESS_HOURS.start}:00-${BUSINESS_HOURS.end}:00)` };
    }

    const maxDate = new Date(now.getTime() + MAX_DELIVERY_DAYS * 24 * 60 * 60 * 1000);
    if (slotDate.getTime() > maxDate.getTime()) {
      return { success: false, error: `Delivery slot must be within 14 days` };
    }

    purchase.deliverySlot = deliverySlot;
    if (purchase.followUp?.type === 'datetime') purchase.participationStatus = 'confirmed';
    purchase.updatedAt = this.clock.isoNow();
    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  /**
   * Sends a datetime OHPP request for the user to choose a delivery slot.
   */
  async requestDeliverySlot(purchaseId: string, buyerId: string): Promise<PurchaseResult> {
    const registration = await this.registrationChecker.getForAppUser(buyerId);
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase) {
      return { success: false, error: 'Purchase not found' };
    }

    if (purchase.status !== 'confirmed' || purchase.participationStatus === 'pending') {
      return { success: false, error: 'Delivery slot can only be requested for confirmed purchases' };
    }

    if (!registration || !this.ohppClient) {
      return { success: false, error: 'OHPP connection required for delivery slot selection' };
    }

    const sendResult = await this.ohppClient.sendRequest({
      userId: registration.userId,
      type: 'datetime',
      action: {
        summary: 'Choose your delivery slot',
        description: `Select a preferred delivery date and time for your order.\n\n**Constraints**: Business hours (${BUSINESS_HOURS.start}:00-${BUSINESS_HOURS.end}:00), within the next ${MAX_DELIVERY_DAYS} days.`,
        category: 'purchases',
      },
      inputValidation: { required: true },
      expiresInMs: 10 * 60 * 1000,
    });

    if (!sendResult.success || !sendResult.requestId) {
      return { success: false, error: sendResult.error ?? 'Failed to send delivery slot OHPP request' };
    }

    purchase.followUp = { ...binding(registration, sendResult.requestId), type: 'datetime' };
    purchase.participationRequestId = sendResult.requestId;
    purchase.participationStatus = 'pending';
    purchase.updatedAt = this.clock.isoNow();
    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  /**
   * Sends a number OHPP request for the user to confirm the purchase total.
   */
  async requestTotalVerification(purchaseId: string, buyerId: string): Promise<PurchaseResult> {
    const registration = await this.registrationChecker.getForAppUser(buyerId);
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase) {
      return { success: false, error: 'Purchase not found' };
    }

    if (purchase.status !== 'confirmed' || purchase.participationStatus === 'pending') {
      return { success: false, error: 'Total verification can only be requested for confirmed purchases' };
    }

    if (!registration || !this.ohppClient) {
      return { success: false, error: 'OHPP connection required for total verification' };
    }

    const totalFormatted = (purchase.total / 100).toFixed(2);
    const itemList = purchase.items
      .map((i) => `- ${i.productName} x${i.quantity}: £${(i.totalPrice / 100).toFixed(2)}`)
      .join('\n');

    const sendResult = await this.ohppClient.sendRequest({
      userId: registration.userId,
      type: 'number',
      action: {
        summary: `Confirm your purchase total: £${totalFormatted}`,
        description: `**Order breakdown**\n\n${itemList}\n\nShipping: £${(purchase.shippingCost / 100).toFixed(2)}\n\n**Enter the total amount to confirm.**`,
        category: 'purchases',
      },
      placeholder: totalFormatted,
      keyboard: 'decimal',
      inputValidation: { required: true, min: 0 },
      expiresInMs: 10 * 60 * 1000,
    });

    if (!sendResult.success || !sendResult.requestId) {
      return { success: false, error: sendResult.error ?? 'Failed to send verification OHPP request' };
    }

    purchase.followUp = { ...binding(registration, sendResult.requestId), type: 'number' };
    purchase.participationRequestId = sendResult.requestId;
    purchase.participationStatus = 'pending';
    purchase.updatedAt = this.clock.isoNow();
    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  private async pending(id: string, buyer: string) {
    const purchase = await this.purchaseStore.getById(id, buyer);
    if (purchase?.status !== 'pending_confirmation' || !purchase.evidence) return null;
    const link = await this.registrationChecker.getForAppUser(buyer);
    if (!matches(link, purchase, purchase.evidence) ||
        this.clock.now().getTime() >= Date.parse(purchase.evidence.expiresAt)) return null;
    return { purchase, link, evidence: purchase.evidence };
  }

  async setGrant(id: string, buyer: string, parent: string, receipt: CrossProviderVerification): Promise<PurchaseResult> {
    const current = await this.pending(id, buyer);
    const child = receipt?.requestId;
    const delegate = receipt?.delegatedTo;
    if (!current || !this.forwardTo || current.evidence.forwardTo !== this.forwardTo ||
        current.evidence.type !== 'select' || current.evidence.grant ||
        current.evidence.requestId !== parent || receipt?.resolverUrl !== this.forwardTo ||
        typeof child !== 'string' || !/^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/i.test(child) ||
        child.toLowerCase() === parent.toLowerCase() || current.evidence.withdrawn?.includes(child.toLowerCase()) ||
        typeof delegate !== 'string' || !delegate.trim() || delegate !== delegate.trim()) {
      return { success: false, error: 'Expected a fresh forwarding receipt for this pending purchase' };
    }
    current.evidence.grant = { resolverUrl: this.forwardTo, requestId: child.toLowerCase(), delegatedTo: delegate };
    return this.save(current.purchase);
  }

  async withdrawGrant(id: string, buyer: string, child: string): Promise<PurchaseResult> {
    const current = await this.pending(id, buyer);
    if (!current?.evidence.grant || current.evidence.grant.requestId !== child) {
      return { success: false, error: 'No matching active forwarding grant' };
    }
    (current.evidence.withdrawn ??= []).push(child);
    delete current.evidence.grant;
    return this.save(current.purchase);
  }

  private async save(purchase: Purchase): Promise<PurchaseResult> {
    purchase.updatedAt = this.clock.isoNow();
    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  async cancelPurchase(id: string, buyer: string): Promise<PurchaseResult> {
    const current = await this.pending(id, buyer);
    if (!current || !this.ohppClient) return { success: false, error: 'No matching pending purchase' };
    const { purchase, link, evidence } = current;
    const cancelled = await this.ohppClient.cancelRequest(evidence.requestId, link.userId);
    if (!cancelled.success) return { success: false, error: 'Provider did not confirm cancellation' };
    purchase.status = 'cancelled';
    purchase.participationStatus = 'denied';
    return this.save(purchase);
  }

  async resolvePurchase(purchaseId: string, buyerId: string, agent = false): Promise<PurchaseResult> {
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase || (agent && !purchase.evidence?.agent)) {
      return { success: false, error: 'Purchase not found' };
    }
    // Pre-binding requests cannot be attributed to the current link. Retire
    // them locally, keeping the old request ID and any completed purchase.
    if (purchase.participationStatus === 'pending' && !purchase.evidence && !purchase.followUp) {
      if (purchase.status === 'pending_confirmation') purchase.status = 'cancelled';
      purchase.participationStatus = 'denied';
      return this.save(purchase);
    }
    if (purchase.status !== 'pending_confirmation') return { success: true, purchase };

    const link = await this.registrationChecker.getForAppUser(buyerId);
    const evidence = purchase.evidence;
    if (evidence && this.clock.now().getTime() >= Date.parse(evidence.expiresAt)) {
      purchase.status = 'cancelled';
      purchase.participationStatus = 'expired';
      return this.save(purchase);
    }
    if (!this.ohppClient || !evidence || !matches(link, purchase, evidence)) {
      return { success: false, error: 'Original purchase connection required' };
    }
    const grant = evidence.grant;
    if (grant && (grant.resolverUrl !== this.forwardTo || evidence.forwardTo !== this.forwardTo ||
        evidence.withdrawn?.includes(grant.requestId))) {
      return { success: false, error: 'Forwarding grant no longer valid' };
    }
    // Withdrawal suspends this checkout. Never fall back to an ordinary
    // status poll, even when a stale child has already been answered.
    if (!grant && evidence.withdrawn?.length) return { success: true, purchase };

    const status = await this.ohppClient.getStatus(evidence.requestId, link.userId, grant ? { crossProvider: grant } : {});
    if (!status.success) return { success: false, error: status.error };
    if (status.status === 'pending') return { success: true, purchase };
    if (status.status === 'resolved') {
      // The public SDK has verified the signed decision against the poll ID.
      const resolution = status.attestation?.innerAttestation.resolution;
      if (!resolution || !!resolution.forwarded !== !!grant || (grant && resolution.method !== 'delegated')) {
        return { success: false, error: 'Missing or unexpected resolution evidence' };
      }
      evidence.resolutionMethod = resolution.method;
      evidence.delegatedTo = resolution.delegatedTo;
      evidence.autoApproveRule = resolution.autoApproveRule;
      evidence.signerKeyId = status.attestation?.outerSignature?.keyId;

      if (evidence.type === 'multiselect' && status.selectedOptions?.length &&
          status.selectedOption === undefined && status.value === undefined) {
        return this.resolveBundleFromOhpp(purchase, status.selectedOptions);
      }
      const confirmed = evidence.type === 'select' && status.selectedOption === 'confirm' &&
        status.value === undefined && status.selectedOptions === undefined;
      const signed = evidence.type === 'signature' && status.value?.trim() &&
        status.selectedOption === undefined && status.selectedOptions === undefined;
      if (confirmed || signed) {
        await this.takeStock(purchase.items);
        purchase.status = 'confirmed';
        purchase.participationStatus = 'confirmed';
        if (signed) purchase.signatureAttestationId = evidence.requestId;
        return this.save(purchase);
      }
    }
    purchase.status = 'cancelled';
    purchase.participationStatus = status.status === 'expired' ? 'expired' : 'denied';
    return this.save(purchase);
  }

  /**
   * Resolves delivery slot from an OHPP datetime response.
   */
  async resolveDeliverySlotFromOhpp(purchaseId: string, buyerId: string): Promise<PurchaseResult> {
    const registration = await this.registrationChecker.getForAppUser(buyerId);
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase || !purchase.participationRequestId) {
      return { success: false, error: 'Purchase not found or has no pending request' };
    }

    if (!this.ohppClient || purchase.followUp?.type !== 'datetime' || !matches(registration, purchase, purchase.followUp)) {
      return { success: false, error: 'Original connection and request required' };
    }
    const status = await this.ohppClient.getStatus(purchase.participationRequestId, registration.userId);
    if (!status.success) {
      return { success: false, error: status.error };
    }

    if (status.status === 'pending') {
      return { success: true, purchase };
    }

    if (status.status === 'expired' || status.status === 'cancelled') {
      purchase.participationStatus = 'expired';
      purchase.participationRequestId = undefined;
      purchase.updatedAt = this.clock.isoNow();
      await this.purchaseStore.save(purchase);
      return { success: true, purchase };
    }

    if (status.status === 'resolved' && status.value) {
      return this.resolveDeliverySlot(purchaseId, buyerId, status.value);
    }

    return { success: true, purchase };
  }

  /**
   * Resolves total verification from an OHPP number response.
   */
  async resolveTotalVerification(purchaseId: string, buyerId: string): Promise<PurchaseResult> {
    const registration = await this.registrationChecker.getForAppUser(buyerId);
    const purchase = await this.purchaseStore.getById(purchaseId, buyerId);
    if (!purchase || !purchase.participationRequestId) {
      return { success: false, error: 'Purchase not found or has no pending request' };
    }

    if (!this.ohppClient || purchase.followUp?.type !== 'number' || !matches(registration, purchase, purchase.followUp)) {
      return { success: false, error: 'Original connection and request required' };
    }
    const status = await this.ohppClient.getStatus(purchase.participationRequestId, registration.userId);
    if (!status.success) {
      return { success: false, error: status.error };
    }

    if (status.status === 'pending') {
      return { success: true, purchase };
    }

    if (status.status === 'expired' || status.status === 'cancelled') {
      purchase.participationStatus = 'expired';
      purchase.participationRequestId = undefined;
      purchase.updatedAt = this.clock.isoNow();
      await this.purchaseStore.save(purchase);
      return { success: true, purchase };
    }

    if (status.status === 'resolved' && status.value) {
      const submittedAmount = parseFloat(status.value);
      if (isNaN(submittedAmount)) {
        return { success: false, error: 'Non-numeric value received for total verification' };
      }

      const expectedPounds = purchase.total / 100;
      const tolerance = 0.01;

      const matched = Math.abs(submittedAmount - expectedPounds) <= tolerance;
      purchase.participationStatus = matched ? 'confirmed' : 'denied';
      purchase.participationRequestId = undefined;
      const result = await this.save(purchase);
      if (matched) return result;
      return { success: false, error: `Total mismatch: expected £${expectedPounds.toFixed(2)}, received £${submittedAmount.toFixed(2)}` };
    }

    return { success: true, purchase };
  }

  /**
   * Resolves a bundle purchase from the OHPP multiselect response.
   */
  private async resolveBundleFromOhpp(purchase: Purchase, selectedProductIds: string[]): Promise<PurchaseResult> {
    if (selectedProductIds.length < 2) {
      purchase.status = 'cancelled';
      purchase.participationStatus = 'denied';
      purchase.updatedAt = this.clock.isoNow();
      await this.purchaseStore.save(purchase);
      return { success: false, error: 'Bundle requires at least 2 items' };
    }
    if (selectedProductIds.length > 5) {
      purchase.status = 'cancelled';
      purchase.participationStatus = 'denied';
      purchase.updatedAt = this.clock.isoNow();
      await this.purchaseStore.save(purchase);
      return { success: false, error: 'Bundle allows at most 5 items' };
    }

    const purchaseItems: PurchaseItem[] = [];
    for (const productId of selectedProductIds) {
      const product = await this.productStore.getById(productId);
      if (!product) {
        purchase.status = 'cancelled';
        purchase.participationStatus = 'denied';
        purchase.updatedAt = this.clock.isoNow();
        await this.purchaseStore.save(purchase);
        return { success: false, error: `Product "${productId}" not found in bundle options` };
      }
      purchaseItems.push({
        productId: product.id,
        productName: product.name,
        quantity: 1,
        unitPrice: product.price,
        totalPrice: product.price,
      });
    }

    const subtotal = purchaseItems.reduce((sum, i) => sum + i.totalPrice, 0);
    const total = subtotal + SHIPPING_COST;

    purchase.items = purchaseItems;
    purchase.subtotal = subtotal;
    purchase.total = total;
    purchase.status = 'confirmed';
    purchase.participationStatus = 'confirmed';
    purchase.updatedAt = this.clock.isoNow();

    await this.takeStock(purchaseItems);

    await this.purchaseStore.save(purchase);
    return { success: true, purchase };
  }

  async getHistory(buyerId: string): Promise<Purchase[]> {
    return this.purchaseStore.getByBuyerId(buyerId);
  }

  async getById(purchaseId: string, buyerId: string): Promise<Purchase | null> {
    return this.purchaseStore.getById(purchaseId, buyerId);
  }
}
