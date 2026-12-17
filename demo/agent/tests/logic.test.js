import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  FETCH_TIMEOUT_MS,
  FIXED_DELIVERY_ADDRESS,
  MAX_WAIT_MS,
  MAX_WAIT_POLLS,
  boundedTimeoutMs,
  buildOidcSettings,
  buildOrderPayload,
  chooseFirstAvailablePizza,
  classifyOrderStatus,
  createInitialState,
  formatMoney,
  pollDelayMs,
  reduceAgentEvent,
  serviceSelection,
} from '../src/logic.js';

const MENU = [
  { id: 'garlic-bread', name: 'Garlic Bread', category: 'side', basePrice: 350, available: true },
  { id: 'anchovy', name: 'Anchovy Special', category: 'pizza', basePrice: 1500, available: false },
  { id: 'margherita', name: 'Margherita', category: 'pizza', basePrice: 999, available: true },
  { id: 'pepperoni', name: 'Pepperoni', category: 'pizza', basePrice: 1199, available: true },
];

describe('chooseFirstAvailablePizza', () => {
  it('picks the first available pizza in menu order', () => {
    assert.equal(chooseFirstAvailablePizza(MENU)?.id, 'margherita');
  });
  it('returns null when no pizza is available', () => {
    assert.equal(chooseFirstAvailablePizza(MENU.map((m) => ({ ...m, available: false }))), null);
    assert.equal(chooseFirstAvailablePizza([]), null);
    assert.equal(chooseFirstAvailablePizza(undefined), null);
    assert.equal(chooseFirstAvailablePizza('nope'), null);
  });
});

describe('buildOrderPayload', () => {
  it('builds the fixed synthetic order shape Pizza accepts', () => {
    const payload = buildOrderPayload(MENU[2]);
    assert.deepEqual(payload, {
      items: [{ id: 'agent-item-1', menuItemId: 'margherita', name: 'Margherita', quantity: 1, unitPrice: 999, totalPrice: 999 }],
      deliveryAddress: FIXED_DELIVERY_ADDRESS,
      specialInstructions: 'OHPP agent demo order (synthetic).',
    });
  });
  it('returns null for an unusable menu item', () => {
    assert.equal(buildOrderPayload(null), null);
    assert.equal(buildOrderPayload({ id: 'x', name: 'X' }), null);
    assert.equal(buildOrderPayload({ id: 'x', name: 'X', basePrice: 0 }), null);
  });
});

describe('classifyOrderStatus', () => {
  it('maps Pizza statuses to agent outcomes', () => {
    assert.equal(classifyOrderStatus({ status: 'confirmed' }), 'confirmed');
    assert.equal(classifyOrderStatus({ status: 'preparing' }), 'confirmed');
    assert.equal(classifyOrderStatus({ status: 'pending_confirmation' }), 'pending');
    assert.equal(classifyOrderStatus({ status: 'cancelled' }), 'cancelled');
    assert.equal(classifyOrderStatus({ status: 'cart' }), 'problem');
    assert.equal(classifyOrderStatus({}), 'problem');
    assert.equal(classifyOrderStatus(null), 'problem');
  });
});

describe('serviceSelection', () => {
  it('offers only Pizza and ignores saved World tasks without an explicit opt-in', () => {
    for (const flag of [undefined, '', '0', 'true', '8180']) {
      for (const saved of [null, 'pizza', 'bank', 'marketplace', 'insurance']) {
        assert.deepEqual(serviceSelection(flag, saved), { services: ['pizza'], initial: 'pizza' });
      }
    }
  });

  it('offers all four World tasks and restores only a supported company', () => {
    const services = ['pizza', 'bank', 'marketplace', 'insurance'];
    for (const saved of services) {
      assert.deepEqual(serviceSelection('1', saved), { services, initial: saved });
    }
    assert.equal(serviceSelection('1', 'unknown').initial, 'pizza');
  });
});

describe('buildOidcSettings', () => {
  it('uses the Pizza realm public client callback for the current origin', () => {
    const s = buildOidcSettings('http://localhost:5173');
    assert.equal(s.authority, 'http://localhost:8080/realms/ohpp-pizza');
    assert.equal(s.client_id, 'ohpp-order-agent');
    assert.equal(s.redirect_uri, 'http://localhost:5173/callback');
    assert.equal(s.post_logout_redirect_uri, 'http://localhost:5173/');
    assert.equal(s.response_type, 'code');
    assert.equal('client_secret' in s, false);
    assert.equal(s.metadata.authorization_endpoint, 'http://localhost:8080/realms/ohpp-pizza/protocol/openid-connect/auth');
  });
});

describe('formatMoney', () => {
  it('formats pence as pounds', () => {
    assert.equal(formatMoney(999), '£9.99');
    assert.equal(formatMoney(1298), '£12.98');
  });
});

describe('agent run reducer', () => {
  const runToPending = (connected) => {
    let s = reduceAgentEvent(createInitialState(), { type: 'RUN_STARTED' });
    s = reduceAgentEvent(s, { type: 'CONNECTION_KNOWN', connected });
    s = reduceAgentEvent(s, { type: 'MENU_CHOSEN', item: MENU[2] });
    return reduceAgentEvent(s, { type: 'ORDER_PLACED', order: { id: 'ord-1', status: 'pending_confirmation' } });
  };

  it('direct run: confirmed response finishes immediately', () => {
    let s = reduceAgentEvent(createInitialState(), { type: 'RUN_STARTED' });
    s = reduceAgentEvent(s, { type: 'CONNECTION_KNOWN', connected: false });
    s = reduceAgentEvent(s, { type: 'MENU_CHOSEN', item: MENU[2] });
    s = reduceAgentEvent(s, { type: 'ORDER_PLACED', order: { id: 'ord-2', status: 'confirmed' } });
    assert.equal(s.outcome, 'confirmed');
    assert.equal(s.orderId, 'ord-2');
    assert.equal(s.stepIndex, 4);
    assert.match(s.message, /directly/);
  });

  it('OHPP run: pending waits, confirmed poll finishes', () => {
    let s = runToPending(true);
    assert.equal(s.outcome, null);
    assert.equal(s.stepIndex, 3);
    s = reduceAgentEvent(s, { type: 'POLL_RESULT', order: { id: 'ord-1', status: 'pending_confirmation' } });
    assert.equal(s.outcome, null);
    assert.equal(s.pollCount, 1);
    s = reduceAgentEvent(s, { type: 'POLL_RESULT', order: { id: 'ord-1', status: 'confirmed', participationStatus: 'confirmed' } });
    assert.equal(s.outcome, 'confirmed');
    assert.match(s.message, /Resolver reported a direct reply/);
  });

  it('cancelled poll is terminal and stops the agent', () => {
    let s = runToPending(true);
    s = reduceAgentEvent(s, { type: 'POLL_RESULT', order: { id: 'ord-1', status: 'cancelled', participationStatus: 'denied' } });
    assert.equal(s.outcome, 'cancelled');
    const after = reduceAgentEvent(s, { type: 'POLL_RESULT', order: { id: 'ord-1', status: 'confirmed' } });
    assert.equal(after.outcome, 'cancelled');
  });

  it('never submits twice in one run', () => {
    const s = runToPending(false);
    const again = reduceAgentEvent(s, { type: 'ORDER_PLACED', order: { id: 'ord-9', status: 'confirmed' } });
    assert.equal(again, s);
    assert.equal(again.orderId, 'ord-1');
  });

  it('polls before submission are ignored', () => {
    const s = reduceAgentEvent(createInitialState(), { type: 'RUN_STARTED' });
    assert.equal(reduceAgentEvent(s, { type: 'POLL_RESULT', order: { status: 'confirmed' } }), s);
  });

  it('failure is a terminal problem with no resubmission', () => {
    let s = runToPending(true);
    s = reduceAgentEvent(s, { type: 'FAILED', message: 'Network error' });
    assert.equal(s.outcome, 'problem');
    assert.match(s.message, /stopped/);
  });

  it('times out waiting after the poll budget', () => {
    let s = runToPending(true);
    for (let i = 0; i <= MAX_WAIT_POLLS; i += 1) {
      s = reduceAgentEvent(s, { type: 'POLL_RESULT', order: { id: 'ord-1', status: 'pending_confirmation' } });
    }
    assert.equal(s.outcome, 'problem');
  });

  it('reset returns to idle and a new run can start', () => {
    let s = runToPending(true);
    s = reduceAgentEvent(s, { type: 'RUN_RESET' });
    assert.deepEqual(s, createInitialState());
    const restarted = reduceAgentEvent(s, { type: 'RUN_STARTED' });
    assert.equal(restarted.phase, 'running');
  });
});

describe('bounded polling', () => {
  it('has a finite fetch timeout and an absolute five-minute wait bound', () => {
    assert.equal(MAX_WAIT_MS, 5 * 60 * 1000);
    assert.ok(Number.isFinite(FETCH_TIMEOUT_MS) && FETCH_TIMEOUT_MS > 0);
    assert.ok(FETCH_TIMEOUT_MS < MAX_WAIT_MS);
    assert.equal(pollDelayMs(100000), 2500);
    assert.equal(pollDelayMs(1000), 1000);
    assert.equal(pollDelayMs(0), null);
    assert.equal(pollDelayMs(-1), null);
  });

  it('bounds a fetch by both the fetch timeout and remaining wait', () => {
    assert.equal(boundedTimeoutMs(60000), FETCH_TIMEOUT_MS);
    assert.equal(boundedTimeoutMs(3000), 3000);
    assert.equal(boundedTimeoutMs(0), null);
    assert.equal(boundedTimeoutMs(Number.NaN), null);
  });
});

describe('World sign-in', () => {
  it('isolates each company issuer while keeping the agent callback and public code flow', () => {
    for (const service of ['bank', 'marketplace', 'insurance']) {
      const origin = 'http://localhost:5070';
      const settings = buildOidcSettings(origin, service);
      const issuer = 'http://localhost:8080/realms/ohpp-' + service;
      assert.equal(settings.authority, issuer);
      assert.equal(settings.client_id, 'ohpp-world-agent');
      assert.equal(settings.redirect_uri, origin + '/callback');
      assert.equal(settings.post_logout_redirect_uri, origin + '/');
      assert.equal(settings.response_type, 'code');
      assert.equal('client_secret' in settings, false);
      assert.equal(settings.metadata.issuer, issuer);
      assert.equal(settings.metadata.token_endpoint, issuer + '/protocol/openid-connect/token');
    }
    assert.throws(() => buildOidcSettings('http://localhost:5070', 'resolver'));
  });
});

it('pins every World login to the isolated local port and rejects arbitrary authorities', () => {
  for (const service of ['pizza', 'bank', 'marketplace', 'insurance']) {
    const isolated = buildOidcSettings('http://localhost:5070', service, '8180');
    assert.equal(isolated.authority, 'http://localhost:8180/realms/ohpp-' + service);
    for (const endpoint of Object.values(isolated.metadata)) {
      assert.ok(endpoint.startsWith(isolated.authority));
    }
    assert.equal(buildOidcSettings('http://localhost:5070', service, '8080').authority,
      buildOidcSettings('http://localhost:5070', service).authority);
  }
  for (const bad of ['8123', '8180@other', 'https://other', '8080/else']) {
    assert.throws(() => buildOidcSettings('http://localhost:5070', 'bank', bad));
  }
});

it('distinguishes the skipped Pizza wait from a completed response step', () => {
  const started = reduceAgentEvent(createInitialState(), { type: 'RUN_STARTED' });
  const unchecked = reduceAgentEvent(started, { type: 'ORDER_PLACED', order: { id: 'one', status: 'confirmed' } });
  assert.equal(unchecked.skippedWait, true);
  const pending = reduceAgentEvent(started, { type: 'ORDER_PLACED', order: { id: 'two', status: 'pending_confirmation' } });
  const checked = reduceAgentEvent(pending, { type: 'POLL_RESULT', order: { id: 'two', status: 'confirmed' } });
  assert.equal(checked.skippedWait, false);
});
