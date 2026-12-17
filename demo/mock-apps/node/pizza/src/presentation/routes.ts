import { Router } from 'express';
import type { Request, Response } from 'express';
import type { AuthenticatedRequest } from '../infrastructure/auth-middleware.js';
import type { OrderService } from '../services/order-service.js';
import type { StandardOrderService } from '../services/standard-order-service.js';
import type { OhppPizzaFlowController } from '../services/ohpp-pizza-flow-controller.js';
import type { IMenuStore } from '../domain/interfaces.js';
import type { PostgresRegistrationStore } from '../infrastructure/postgres-registration-store.js';
import type { OhppStatus, ParticipationRecord } from '../domain/types.js';
import { ChallengeGenerator } from '@ohpp/sdk';

export interface RoutesDeps {
  menuStore: IMenuStore;
  orderService: OrderService;
  standardOrderService: Pick<StandardOrderService, 'checkout' | 'resolveOrder' | 'cancel' | 'reconcilePendingOhppOrders'>;
  flowController: Pick<OhppPizzaFlowController, 'startFlow' | 'advanceFlow' | 'cancelFlow' | 'getFlowStatus'>;
  registrationStore: PostgresRegistrationStore;
  challengeGenerator: ChallengeGenerator;
}

function publicRecord(record?: ParticipationRecord) {
  if (!record) return undefined;
  const { challengeId, registrationId, ...visible } = record;
  return visible;
}

export function createApiRoutes(deps: RoutesDeps): Router {
  const router = Router();

  function getUserId(req: Request): string {
    return (req as unknown as AuthenticatedRequest).userId;
  }

  function isOrderAgentClient(req: Request): boolean {
    return (req as unknown as AuthenticatedRequest).tokenPayload?.azp === 'ohpp-order-agent';
  }

  // The dedicated order-agent client may list the menu, read its OHPP link
  // status, POST standard orders and poll an order's status. It may not use
  // history/detail/cancel, the OHPP-pizza flow, link registration or
  // disconnect. Other clients are unaffected.
  function agentAllowed(req: Request, res: Response): boolean {
    if (isOrderAgentClient(req) && !allowedForOrderAgent(req)) {
      res.status(403).json({ error: 'Order agent client is not permitted to use this endpoint' });
      return false;
    }
    return true;
  }

  function allowedForOrderAgent(req: Request): boolean {
    const method = req.method;
    const path = req.path;
    if (method === 'GET' && path === '/ohpp/status') return true;
    if (method === 'GET' && (path === '/menu' || path === '/menu/toppings' || /^\/menu\/[^/]+$/.test(path))) return true;
    if (method === 'POST' && path === '/orders') return true;
    if (method === 'GET' && /^\/orders\/[^/]+\/status$/.test(path) && !path.startsWith('/orders/ohpp-pizza')) return true;
    return false;
  }

  router.use((req, res, next) => {
    if (agentAllowed(req, res)) next();
  });

  // --- Menu ---
  router.get('/menu', async (_req, res: Response) => {
    const items = await deps.menuStore.getAll();
    res.json(items);
  });

  router.get('/menu/toppings', async (_req, res: Response) => {
    const toppings = await deps.menuStore.getToppings();
    res.json(toppings);
  });

  router.get('/menu/:id', async (req, res: Response) => {
    const item = await deps.menuStore.getById(req.params.id);
    if (!item) {
      res.status(404).json({ error: 'Menu item not found' });
      return;
    }
    res.json(item);
  });

  // --- Orders (Standard) ---
  router.post('/orders', async (req, res: Response) => {
    const result = await deps.standardOrderService.checkout({
      userId: getUserId(req),
      items: req.body.items,
      deliveryAddress: req.body.deliveryAddress,
      specialInstructions: req.body.specialInstructions,
    });
    if (!result.success) {
      res.status(400).json({ error: result.error });
      return;
    }
    res.json(publicRecord(result.order));
  });

  router.get('/orders', async (req, res: Response) => {
    // Reconcile any pending OHPP orders first, so answers made on the device
    // (or any surface other than the status screen) are reflected here.
    const orders = await deps.standardOrderService.reconcilePendingOhppOrders(getUserId(req));
    res.json(orders.map(publicRecord));
  });

  // NOTE: the generic `/orders/:id*` routes are registered AFTER the specific
  // `/orders/ohpp-pizza*` routes below, so `:id` never captures the literal
  // "ohpp-pizza" and shadows the flow routes (the dead-flow discoverability
  // bug). Express matches in registration order; specific must precede generic.

  // --- OHPP Pizza Flow ---
  router.post('/orders/ohpp-pizza', async (req, res: Response) => {
    const result = await deps.flowController.startFlow(getUserId(req));
    if (!result.success) {
      res.status(400).json({ error: result.error });
      return;
    }
    res.json({ flow: publicRecord(result.flow) });
  });

  router.get('/orders/ohpp-pizza/status', async (req, res: Response) => {
    const flowId = typeof req.query.flowId === 'string' ? req.query.flowId : undefined;
    const result = await deps.flowController.getFlowStatus(getUserId(req), flowId);
    if (!result.success) {
      res.status(404).json({ error: result.error });
      return;
    }
    res.json({ flow: publicRecord(result.flow) });
  });

  router.post('/orders/ohpp-pizza/:flowId/advance', async (req, res: Response) => {
    const result = await deps.flowController.advanceFlow(req.params.flowId, getUserId(req));
    if (!result.success) {
      res.status(400).json({ error: result.error });
      return;
    }
    res.json({ flow: publicRecord(result.flow), order: publicRecord(result.order) });
  });

  router.post('/orders/ohpp-pizza/:flowId/cancel', async (req, res: Response) => {
    const result = await deps.flowController.cancelFlow(req.params.flowId, getUserId(req));
    if (!result.success) {
      res.status(400).json({ error: result.error });
      return;
    }
    res.json({ flow: publicRecord(result.flow) });
  });

  // --- Generic order routes (registered AFTER the specific ohpp-pizza routes
  // above, so `:id` cannot shadow "ohpp-pizza"). ---
  router.get('/orders/:id', async (req, res: Response) => {
    // Settle this order against the resolver if it's still awaiting an answer,
    // so opening an order reflects a decision made elsewhere.
    await deps.standardOrderService.resolveOrder(req.params.id, getUserId(req));
    const order = await deps.orderService.getById(req.params.id, getUserId(req));
    if (!order) {
      res.status(404).json({ error: 'Order not found' });
      return;
    }
    res.json(publicRecord(order));
  });

  router.get('/orders/:id/status', async (req, res: Response) => {
    const result = await deps.standardOrderService.resolveOrder(req.params.id, getUserId(req));
    if (!result.success) {
      res.status(400).json({ error: result.error });
      return;
    }
    res.json(publicRecord(result.order));
  });

  router.post('/orders/:id/cancel', async (req, res: Response) => {
    const result = await deps.standardOrderService.cancel(req.params.id, getUserId(req));
    if (!result.success) {
      res.status(result.conflict ? 409 : 400).json({ error: result.error });
      return;
    }
    res.json(publicRecord(result.order));
  });

  // --- OHPP Connection ---
  router.post('/ohpp/generate-challenge', async (req, res: Response) => {
    const challenge = deps.challengeGenerator.createChallenge(10 * 60 * 1000);
    const recorded = await deps.registrationStore.recordPendingChallenge(
      challenge.challengeId, getUserId(req), challenge.expiresAt,
    );
    if (!recorded) {
      res.status(409).json({ error: 'Already connected to OHPP', connected: true });
      return;
    }
    const uri = ChallengeGenerator.buildChallengeUri(challenge);
    res.json({ uri, challengeId: challenge.challengeId, expiresAt: challenge.expiresAt });
  });

  router.get('/ohpp/status', async (req, res: Response<OhppStatus>) => {
    const link = await deps.registrationStore.getForAppUser(getUserId(req));
    res.json({ connected: !!link, resolverBaseUrl: link?.resolverBaseUrl });
  });

  router.delete('/ohpp/disconnect', async (req, res: Response) => {
    if (!await deps.registrationStore.deleteForAppUser(getUserId(req))) {
      res.status(409).json({ error: 'Finish or cancel pending orders and OHPP Pizza steps before disconnecting.' });
      return;
    }
    res.json({ connected: false });
  });

  return router;
}
