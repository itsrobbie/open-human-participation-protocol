import { Router } from 'express';
import type { Request, RequestHandler } from 'express';
import type { AuthenticatedRequest } from '../infrastructure/auth-middleware.js';
import type { PurchaseService, PurchaseResult } from '../services/purchase-service.js';
import type { ProductService } from '../services/product-service.js';
import type { RefundService } from '../services/refund-service.js';
import type { PostgresRegistrationStore } from '../infrastructure/postgres-registration-store.js';
import type { ProductCategory } from '../domain/types.js';
import { ChallengeGenerator } from '@ohpp/sdk';

export interface RoutesDeps {
  productService: ProductService;
  purchaseService: PurchaseService;
  refundService: RefundService;
  registrationStore: PostgresRegistrationStore;
  challengeGenerator: ChallengeGenerator;
}

type Reply = { body: unknown; status?: number };
type BuyerOperation = (deps: RoutesDeps) => Promise<Reply>;
type WithBuyer = (buyer: string, action: BuyerOperation) => Promise<Reply>;

function error(message: string | undefined, status = 400): Reply {
  return { status, body: { error: message ?? 'Request failed' } };
}

function checkout(result: PurchaseResult, agent = false): Reply {
  const p = result.purchase;
  if (!result.success || !p) return error(result.error);
  if (!agent) return { body: p };
  return { body: {
    id: p.id, status: p.status, total: p.total,
    participationRequestId: p.evidence?.requestId ?? p.participationRequestId,
    participationStatus: p.followUp ? 'confirmed' : p.participationStatus,
    resolverBaseUrl: p.evidence?.resolverBaseUrl, resolutionMethod: p.evidence?.resolutionMethod,
  } };
}

export function createApiRoutes(withBuyer: WithBuyer): Router {
  const router = Router();

  function handle(
    action: (deps: RoutesDeps, req: Request, buyer: string, agent: boolean) => Promise<Reply>,
    agentMethod?: 'GET' | 'POST',
  ): RequestHandler {
    return async (req, res) => {
      const { userId, tokenPayload } = req as AuthenticatedRequest;
      const agent = tokenPayload.azp === 'ohpp-world-agent';
      if (agent && req.method !== agentMethod) {
        res.status(403).json({ error: 'Customer action unavailable to agent' });
        return;
      }
      try {
        const reply = await withBuyer(userId, deps => action(deps, req, userId, agent));
        res.status(reply.status ?? 200).json(reply.body);
      } catch {
        res.status(503).json({ error: 'Marketplace could not complete this operation' });
      }
    };
  }

  router.get('/products', handle(async ({ productService }, req) => ({
    body: await productService.listProducts({
      category: req.query.category as ProductCategory | undefined,
      sortBy: req.query.sortBy as 'price' | 'rating' | 'newest' | undefined,
      page: req.query.page ? parseInt(req.query.page as string, 10) : undefined,
      pageSize: req.query.pageSize ? parseInt(req.query.pageSize as string, 10) : undefined,
    }),
  }), 'GET'));

  router.get('/products/:id', handle(async ({ productService }, req) => {
    const product = await productService.getProduct(req.params.id);
    return product ? { body: product } : error('Product not found', 404);
  }));

  router.post('/purchases', handle(async ({ purchaseService }, req, buyerId, agent) =>
    checkout(await purchaseService.createPurchase({
      buyerId, items: req.body?.items, shippingAddress: req.body?.shippingAddress, agent,
    }), agent), 'POST'));

  router.get('/purchases', handle(async ({ purchaseService }, _req, buyer) => ({
    body: await purchaseService.getHistory(buyer),
  })));

  router.get('/purchases/:id', handle(async ({ purchaseService }, req, buyer) => {
    // The owner's detail page polls this route. Keep the pending receipt
    // editable even if the provider cannot return a verifiable answer.
    const result = await purchaseService.resolvePurchase(req.params.id, buyer);
    const purchase = await purchaseService.getById(req.params.id, buyer);
    if (!purchase) return error('Purchase not found', 404);
    return { body: result.success ? purchase : { ...purchase, verificationPending: true } };
  }));

  router.get('/purchases/:id/status', handle(async ({ purchaseService }, req, buyer, agent) =>
    checkout(await purchaseService.resolvePurchase(req.params.id, buyer, agent), agent), 'GET'));

  router.post('/purchases/:id/grant', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.setGrant(req.params.id, buyer, req.body?.parent, req.body?.receipt))));

  router.delete('/purchases/:id/grant', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.withdrawGrant(req.params.id, buyer, req.query.child as string))));

  router.post('/purchases/:id/cancel', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.cancelPurchase(req.params.id, buyer))));

  router.post('/purchases/bundle', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.startBundlePurchase(buyer, req.body.shippingAddress))));

  router.post('/purchases/:id/delivery-slot', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.requestDeliverySlot(req.params.id, buyer))));

  router.get('/purchases/:id/delivery-slot/status', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.resolveDeliverySlotFromOhpp(req.params.id, buyer))));

  router.post('/purchases/:id/verify-total', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.requestTotalVerification(req.params.id, buyer))));

  router.get('/purchases/:id/verify-total/status', handle(async ({ purchaseService }, req, buyer) =>
    checkout(await purchaseService.resolveTotalVerification(req.params.id, buyer))));

  router.post('/refunds', handle(async ({ refundService }, req, buyer) => {
    const result = await refundService.requestRefund(req.body.purchaseId, buyer);
    if (!result.success) return error(result.error, result.error?.includes('active refund') ? 409 : 400);
    return { body: result.refund };
  }));

  router.post('/refunds/:id/reason', handle(async ({ refundService }, req, buyer) => {
    const result = await refundService.resolveRefund(req.params.id, buyer, req.body.reason);
    return result.success ? { body: result.refund } : error(result.error);
  }));

  router.get('/refunds', handle(async ({ refundService }, _req, buyer) => ({
    body: await refundService.getByBuyerId(buyer),
  })));

  router.post('/ohpp/generate-challenge', handle(async ({ registrationStore, challengeGenerator }, req, buyer) => {
    const origins = registrationStore.origins;
    const origin = req.body?.resolverBaseUrl ?? (origins.length === 1 ? origins[0] : undefined);
    if (!origins.includes(origin)) return error('Choose a configured provider');
    const challenge = challengeGenerator.createChallenge(10 * 60 * 1000);
    const { challengeId, expiresAt } = challenge;
    if (!await registrationStore.recordPendingChallenge(challengeId, buyer, expiresAt, origin)) {
      return error('Disconnect before changing provider', 409);
    }
    return { body: { uri: ChallengeGenerator.buildChallengeUri(challenge), challengeId, expiresAt, resolverBaseUrl: origin } };
  }));

  router.get('/ohpp/status', handle(async ({ registrationStore }, _req, buyer) => {
    const link = await registrationStore.getForAppUser(buyer);
    return { body: { connected: !!link, resolverBaseUrl: link?.resolverBaseUrl, origins: registrationStore.origins } };
  }));

  router.delete('/ohpp/disconnect', handle(async ({ registrationStore }, _req, buyer) => {
    if (!await registrationStore.deleteForAppUser(buyer)) return error('Finish or cancel pending requests first', 409);
    return { body: { connected: false } };
  }));

  return router;
}
