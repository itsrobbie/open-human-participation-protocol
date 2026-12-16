/**
 * Pizza App — API Route Tests
 * Tests Express routes with real HTTP requests against mocked service dependencies.
 * Proves: correct status codes, response shapes, auth enforcement, error handling.
 */
import { describe, it, expect, beforeAll, afterAll, vi } from 'vitest';
import express from 'express';
import request from 'supertest';
import { createApiRoutes } from '../../src/presentation/routes.js';
import type { OrderService } from '../../src/services/order-service.js';
import type { StandardOrderService } from '../../src/services/standard-order-service.js';
import type { OhppPizzaFlowController } from '../../src/services/ohpp-pizza-flow-controller.js';
import type { IMenuStore } from '../../src/domain/interfaces.js';
import type { MenuItem, Topping } from '../../src/domain/types.js';
import { ChallengeGenerator } from '@ohpp/sdk';

// --- Mock auth middleware (bypasses Keycloak JWT validation) ---
function mockAuthMiddleware(userId: string) {
  return (req: express.Request, _res: express.Response, next: express.NextFunction) => {
    (req as any).userId = userId;
    (req as any).tokenPayload = { ohpp_user_id: userId };
    next();
  };
}

// --- Mock services ---
const menuItems: MenuItem[] = [
  { id: 'margherita', name: 'Margherita', description: 'Classic', category: 'pizza', basePrice: 999, available: true },
  { id: 'pepperoni', name: 'Pepperoni', description: 'Spicy', category: 'pizza', basePrice: 1199, available: true },
  { id: 'cola', name: 'Cola', description: '330ml', category: 'drink', basePrice: 179, available: true },
  { id: 'unavailable', name: 'Seasonal Special', description: 'Gone', category: 'pizza', basePrice: 1499, available: false },
];

const toppings: Topping[] = [
  { id: 'mushrooms', name: 'Mushrooms', price: 150, category: 'vegetable' },
  { id: 'bacon', name: 'Bacon', price: 150, category: 'meat' },
];

function createMockMenuStore(): IMenuStore {
  return {
    getAll: vi.fn(async () => menuItems),
    getById: vi.fn(async (id: string) => menuItems.find((m) => m.id === id) ?? null),
    getByCategory: vi.fn(async (cat: string) => menuItems.filter((m) => m.category === cat)),
    getToppings: vi.fn(async () => toppings),
  };
}

function createMockOrderService() {
  return {
    create: vi.fn(async () => ({ success: true, order: { id: 'ord-1', status: 'confirmed', items: [], total: 999 } })),
    cancel: vi.fn(async (id: string, _userId: string) => {
      if (id === 'changed') return { success: false, conflict: true, error: 'Order changed' };
      if (id === 'not-found') return { success: false, error: 'Order not found' };
      return { success: true, order: { id, status: 'cancelled' } };
    }),
    updateStatus: vi.fn(async () => ({ success: true })),
    getHistory: vi.fn(async () => [
      { id: 'ord-1', items: [{ name: 'Margherita' }], total: 1298, status: 'confirmed', createdAt: '2026-08-01T12:00:00Z' },
      { id: 'ord-2', items: [{ name: 'Cola' }], total: 179, status: 'delivered', createdAt: '2026-07-30T10:00:00Z' },
    ]),
    getById: vi.fn(async (id: string, _userId: string) => {
      if (id === 'not-found') return null;
      return { id, items: [{ name: 'Margherita' }], total: 1298, status: 'confirmed', deliveryAddress: { line1: '1 Test', city: 'London', postcode: 'E1 1AA' } };
    }),
  } as unknown as OrderService;
}

function createMockStandardOrderService() {
  return {
    cancel: createMockOrderService().cancel,
    checkout: vi.fn(async (params: any) => {
      if (!params.items || params.items.length === 0) return { success: false, error: 'Cart must have at least 1 item' };
      return { success: true, order: { id: 'ord-new', status: 'confirmed', challengeId: 'ch', registrationId: 'r1', items: params.items, total: 1298 } };
    }),
    resolveOrder: vi.fn(async () => ({ success: true, order: { id: 'ord-1', status: 'confirmed' } })),
    reconcilePendingOhppOrders: vi.fn(async () => [
      { id: 'ord-1', items: [{ name: 'Margherita' }], total: 1298, status: 'confirmed', createdAt: '2026-08-01T12:00:00Z' },
      { id: 'ord-2', items: [{ name: 'Cola' }], total: 179, status: 'delivered', createdAt: '2026-07-30T10:00:00Z' },
    ]),
  } as unknown as StandardOrderService;
}

function createMockFlowController() {
  return {
    startFlow: vi.fn(async () => ({ success: true, flow: { id: 'flow-1', currentStep: 1, status: 'in_progress' } })),
    getFlowStatus: vi.fn(async (user: string, id?: string) => ({ success: user === 'test-user', flow: { id: id ?? 'flow-1', currentStep: 2, status: 'in_progress' } })),
    advanceFlow: vi.fn(async () => ({ success: true, flow: { id: 'flow-1', currentStep: 3, status: 'in_progress' } })),
    cancelFlow: vi.fn(async () => ({ success: true, flow: { id: 'flow-1', status: 'cancelled' } })),
  } as unknown as OhppPizzaFlowController;
}

function createMockRegistrationStore() {
  return {
    getForAppUser: vi.fn(async () => ({
      challengeId: 'ch', resolverBaseUrl: 'https://resolver:8443', userId: 'resolver-user-id',
      accessToken: 'tok', registrationId: 'r1', createdAt: '2026-07-01T10:00:00Z',
    })),
    recordPendingChallenge: vi.fn(async () => false),
    deleteForAppUser: vi.fn(async () => true),
  } as any;
}

// --- App setup ---
let app: express.Express;

beforeAll(() => {
  app = express();
  app.use(express.json());

  const apiRouter = createApiRoutes({
    menuStore: createMockMenuStore(),
    orderService: createMockOrderService(),
    standardOrderService: createMockStandardOrderService(),
    flowController: createMockFlowController(),
    registrationStore: createMockRegistrationStore(),
    challengeGenerator: new ChallengeGenerator({ appId: 'pizza.demo.test' }),
  });

  app.use('/api', mockAuthMiddleware('test-user'), apiRouter);
});

// --- Tests ---
describe('Pizza API Routes', () => {
  describe('GET /api/menu', () => {
    it('returns all menu items as JSON array', async () => {
      const res = await request(app).get('/api/menu');
      expect(res.status).toBe(200);
      expect(res.body).toHaveLength(4);
      expect(res.body[0]).toHaveProperty('id');
      expect(res.body[0]).toHaveProperty('name');
      expect(res.body[0]).toHaveProperty('basePrice');
      expect(res.body[0]).toHaveProperty('category');
    });
  });

  describe('GET /api/menu/toppings', () => {
    it('returns toppings array', async () => {
      const res = await request(app).get('/api/menu/toppings');
      expect(res.status).toBe(200);
      expect(res.body).toHaveLength(2);
      expect(res.body[0]).toHaveProperty('id');
      expect(res.body[0]).toHaveProperty('price');
    });
  });

  describe('GET /api/menu/:id', () => {
    it('returns item by id', async () => {
      const res = await request(app).get('/api/menu/margherita');
      expect(res.status).toBe(200);
      expect(res.body.id).toBe('margherita');
      expect(res.body.name).toBe('Margherita');
    });

    it('returns 404 for unknown id', async () => {
      const res = await request(app).get('/api/menu/nonexistent');
      expect(res.status).toBe(404);
      expect(res.body).toHaveProperty('error');
    });
  });

  describe('POST /api/orders', () => {
    it('creates order with valid items', async () => {
      const res = await request(app).post('/api/orders').send({
        items: [{ id: 'ci-1', menuItemId: 'margherita', name: 'Margherita', quantity: 1, unitPrice: 999, totalPrice: 999 }],
        deliveryAddress: { line1: '1 Test St', city: 'London', postcode: 'E1 1AA' },
      });
      expect(res.status).toBe(200);
      expect(res.body).toHaveProperty('id');
      expect(res.body).toHaveProperty('status');
    });

    it('returns 400 for empty cart', async () => {
      const res = await request(app).post('/api/orders').send({
        items: [],
        deliveryAddress: { line1: '1 Test St', city: 'London', postcode: 'E1 1AA' },
      });
      expect(res.status).toBe(400);
      expect(res.body.error).toContain('at least 1');
    });
  });

  describe('GET /api/orders', () => {
    it('returns order history array', async () => {
      const res = await request(app).get('/api/orders');
      expect(res.status).toBe(200);
      expect(Array.isArray(res.body)).toBe(true);
      expect(res.body.length).toBeGreaterThan(0);
      expect(res.body[0]).toHaveProperty('id');
      expect(res.body[0]).toHaveProperty('total');
      expect(res.body[0]).toHaveProperty('status');
    });
  });

  describe('GET /api/orders/:id', () => {
    it('returns order by id', async () => {
      const res = await request(app).get('/api/orders/ord-1');
      expect(res.status).toBe(200);
      expect(res.body.id).toBe('ord-1');
    });

    it('returns 404 for unknown order', async () => {
      const res = await request(app).get('/api/orders/not-found');
      expect(res.status).toBe(404);
      expect(res.body.error).toContain('not found');
    });
  });

  describe('POST /api/orders/:id/cancel', () => {
    it('maps a cancellation conflict to HTTP 409', async () => {
      const res = await request(app).post('/api/orders/changed/cancel');
      expect(res.status).toBe(409);
    });

    it('cancels existing order', async () => {
      const res = await request(app).post('/api/orders/ord-1/cancel');
      expect(res.status).toBe(200);
      expect(res.body.status).toBe('cancelled');
    });

    it('returns 400 for unfound order', async () => {
      const res = await request(app).post('/api/orders/not-found/cancel');
      expect(res.status).toBe(400);
      expect(res.body.error).toContain('not found');
    });
  });

  describe('OHPP Pizza Flow routes', () => {
    it('POST /api/orders/ohpp-pizza starts flow', async () => {
      const res = await request(app).post('/api/orders/ohpp-pizza');
      expect(res.status).toBe(200);
      expect(res.body.flow).toHaveProperty('id');
      expect(res.body.flow).toHaveProperty('currentStep');
    });

    it('GET /api/orders/ohpp-pizza/status returns flow or order status', async () => {
      // Note: this route conflicts with GET /orders/:id/status (Express matches :id first)
      // The frontend uses a dedicated polling mechanism that calls the correct endpoint
      const res = await request(app).get('/api/orders/ohpp-pizza/status');
      expect(res.status).toBe(200);
    });

    it('POST /api/orders/ohpp-pizza/:id/advance advances flow', async () => {
      const res = await request(app).post('/api/orders/ohpp-pizza/flow-1/advance');
      expect(res.status).toBe(200);
      expect(res.body.flow.currentStep).toBe(3);
    });

    it('POST /api/orders/ohpp-pizza/:id/cancel cancels flow', async () => {
      const res = await request(app).post('/api/orders/ohpp-pizza/flow-1/cancel');
      expect(res.status).toBe(200);
      expect(res.body.flow.status).toBe('cancelled');
    });
  });

  describe('OHPP Connection routes', () => {
    it('POST /api/ohpp/generate-challenge returns 409 when already connected', async () => {
      // The default mock is connected; re-connecting is guarded to avoid
      // spawning redundant registration ceremonies.
      const res = await request(app).post('/api/ohpp/generate-challenge');
      expect(res.status).toBe(409);
      expect(res.body.connected).toBe(true);
    });

    it('POST /api/ohpp/generate-challenge returns a URI when NOT connected', async () => {
      // Build an app whose registration store reports "not connected".
      const notConnectedStore = createMockRegistrationStore();
      (notConnectedStore.recordPendingChallenge as ReturnType<typeof vi.fn>).mockResolvedValue(true);
      const freshApp = express();
      freshApp.use(express.json());
      freshApp.use(
        '/api',
        mockAuthMiddleware('test-user'),
        createApiRoutes({
          menuStore: createMockMenuStore(),
          orderService: createMockOrderService(),
          standardOrderService: createMockStandardOrderService(),
          flowController: createMockFlowController(),
          registrationStore: notConnectedStore,
          challengeGenerator: new ChallengeGenerator({ appId: 'pizza.demo.test' }),
        }),
      );

      const res = await request(freshApp).post('/api/ohpp/generate-challenge');
      expect(res.status).toBe(200);
      expect(res.body.uri).toContain('ohpp://register?challenge=');
      expect(res.body).toHaveProperty('challengeId');
      expect(res.body).toHaveProperty('expiresAt');
    });

    it('GET /api/ohpp/status returns connection status', async () => {
      const res = await request(app).get('/api/ohpp/status');
      expect(res.status).toBe(200);
      expect(res.body).toHaveProperty('connected');
      expect(typeof res.body.connected).toBe('boolean');
      expect(res.body).toEqual({ connected: true, resolverBaseUrl: 'https://resolver:8443' });
    });
  });

  describe('OHPP Pizza flow route resolution (no shadowing)', () => {
    // Regression: the generic `/orders/:id/status` + `/orders/:id/cancel`
    // routes were registered BEFORE the specific `/orders/ohpp-pizza/*` routes,
    // so `:id` captured the literal "ohpp-pizza" and Express dispatched the
    // flow requests to the ORDER handler. GET .../ohpp-pizza/status then
    // returned the order-service "not found" shape instead of the active flow,
    // leaving a stuck flow undiscoverable and uncancellable via the API (the
    // dead-flow bug). The specific routes must win.

    it('GET /api/orders/ohpp-pizza/status returns the FLOW, not a shadowed order', async () => {
      const res = await request(app).get('/api/orders/ohpp-pizza/status');
      expect(res.status).toBe(200);
      // Flow shape has currentStep; an order does not.
      expect(res.body).toHaveProperty('flow');
      expect(res.body.flow).toHaveProperty('currentStep');
      expect(res.body.flow.id).toBe('flow-1');
    });

    it('POST /api/orders/ohpp-pizza/:flowId/cancel reaches the flow cancel handler', async () => {
      const res = await request(app).post('/api/orders/ohpp-pizza/flow-1/cancel');
      expect(res.status).toBe(200);
      expect(res.body.flow.status).toBe('cancelled');
    });

    it('forwards the tracked flow ID with the signed-in user', async () => {
      const res = await request(app).get('/api/orders/ohpp-pizza/status?flowId=flow-done');
      expect(res.body.flow.id).toBe('flow-done');
    });
  });
});

describe('Order-agent client scope (azp=ohpp-order-agent)', () => {
  function appWithPrincipal(azp?: string, registrationStore = createMockRegistrationStore()) {
    const agentApp = express();
    agentApp.use(express.json());
    const auth = (req: express.Request, _res: express.Response, next: express.NextFunction) => {
      (req as any).userId = 'test-user';
      (req as any).tokenPayload = { ohpp_user_id: 'test-user', ...(azp ? { azp } : {}) };
      next();
    };
    agentApp.use('/api', auth, createApiRoutes({
      menuStore: createMockMenuStore(),
      orderService: createMockOrderService(),
      standardOrderService: createMockStandardOrderService(),
      flowController: createMockFlowController(),
      registrationStore,
      challengeGenerator: new ChallengeGenerator({ appId: 'pizza.demo.test' }),
    }));
    return agentApp;
  }

  it('allows menu list, link status, order creation and order status polling', async () => {
    const agentApp = appWithPrincipal('ohpp-order-agent');

    expect((await request(agentApp).get('/api/menu')).status).toBe(200);
    expect((await request(agentApp).get('/api/ohpp/status')).status).toBe(200);
    const created = await request(agentApp).post('/api/orders').send({
      items: [{ id: 'ci-1', menuItemId: 'margherita', name: 'Margherita', quantity: 1, unitPrice: 999, totalPrice: 999 }],
      deliveryAddress: { line1: '1 Test St', city: 'London', postcode: 'E1 1AA' },
    });
    expect(created.status).toBe(200);
    expect(created.body).not.toHaveProperty('challengeId');
    expect(created.body).not.toHaveProperty('registrationId');
    expect((await request(agentApp).get('/api/orders/ord-1/status')).status).toBe(200);
  });

  it('forbids history, detail, cancel, flow, registration and disconnect', async () => {
    const agentApp = appWithPrincipal('ohpp-order-agent');

    expect((await request(agentApp).get('/api/orders')).status).toBe(403);
    expect((await request(agentApp).get('/api/orders/ord-1')).status).toBe(403);
    expect((await request(agentApp).post('/api/orders/ord-1/cancel')).status).toBe(403);
    expect((await request(agentApp).post('/api/orders/ohpp-pizza')).status).toBe(403);
    expect((await request(agentApp).get('/api/orders/ohpp-pizza/status')).status).toBe(403);
    expect((await request(agentApp).post('/api/orders/ohpp-pizza/flow-1/advance')).status).toBe(403);
    expect((await request(agentApp).post('/api/orders/ohpp-pizza/flow-1/cancel')).status).toBe(403);
    expect((await request(agentApp).post('/api/ohpp/generate-challenge')).status).toBe(403);
    expect((await request(agentApp).delete('/api/ohpp/disconnect')).status).toBe(403);
  });

  it('reports an account with pending work as a disconnect conflict', async () => {
    const store = createMockRegistrationStore();
    store.deleteForAppUser.mockResolvedValue(false);
    const response = await request(appWithPrincipal(undefined, store)).delete('/api/ohpp/disconnect');
    expect(response.status).toBe(409);
    expect(response.body.error).toMatch(/pending/);
  });

  it('leaves normal clients unrestricted', async () => {
    const userApp = appWithPrincipal(undefined);

    expect((await request(userApp).get('/api/orders')).status).toBe(200);
    expect((await request(userApp).delete('/api/ohpp/disconnect')).status).toBe(200);
    expect((await request(userApp).post('/api/orders/ohpp-pizza')).status).toBe(200);
  });
});
