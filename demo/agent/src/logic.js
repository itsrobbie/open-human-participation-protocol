// Pure decision logic for the deterministic agent demo.
// No DOM, network, storage, or OIDC here: UI and adapter code own those.

const SERVICES = ['pizza', 'bank', 'marketplace', 'insurance'];
export const AGENT_CLIENT_ID = 'ohpp-order-agent';

export const STEP_LABELS = [
  'Check OHPP connection',
  'Fetch menu',
  'Submit order',
  'Wait for direct response',
  'Finish',
];

export const MAX_WAIT_POLLS = 120;
export const POLL_INTERVAL_MS = 2500;
export const MAX_WAIT_MS = 5 * 60 * 1000;
export const FETCH_TIMEOUT_MS = 10000;

export function boundedTimeoutMs(remainingMs) {
  if (!Number.isFinite(remainingMs) || remainingMs <= 0) return null;
  return Math.min(FETCH_TIMEOUT_MS, remainingMs);
}

export function pollDelayMs(remainingMs) {
  return remainingMs > 0 ? Math.min(POLL_INTERVAL_MS, remainingMs) : null;
}

export const FIXED_DELIVERY_ADDRESS = Object.freeze({
  line1: '1 Demo Street',
  city: 'London',
  postcode: 'E1 1AA',
  instructions: 'OHPP agent demo (synthetic address)',
});

export function serviceSelection(world, saved) {
  const services = world === '1' ? SERVICES : ['pizza'];
  return { services, initial: services.includes(saved) ? saved : 'pizza' };
}

export function buildOidcSettings(origin, service = 'pizza', port = '8080') {
  if (!SERVICES.includes(service) || !['8080', '8180'].includes(port)) {
    throw new Error('Unsupported sign-in configuration.');
  }
  const authority = `http://localhost:${port}/realms/ohpp-${service}`;
  const base = String(origin || '').replace(/\/+$/, '');
  return {
    authority,
    client_id: service === 'pizza' ? AGENT_CLIENT_ID : 'ohpp-world-agent',
    redirect_uri: `${base}/callback`,
    post_logout_redirect_uri: `${base}/`,
    response_type: 'code',
    scope: 'openid profile',
    automaticSilentRenew: false,
    metadata: {
      issuer: authority,
      authorization_endpoint: `${authority}/protocol/openid-connect/auth`,
      token_endpoint: `${authority}/protocol/openid-connect/token`,
      userinfo_endpoint: `${authority}/protocol/openid-connect/userinfo`,
      end_session_endpoint: `${authority}/protocol/openid-connect/logout`,
      jwks_uri: `${authority}/protocol/openid-connect/certs`,
    },
  };
}

export function chooseFirstAvailablePizza(menu) {
  if (!Array.isArray(menu)) return null;
  return menu.find((item) => item && item.category === 'pizza' && item.available === true) || null;
}

export function buildOrderPayload(item) {
  if (!item || typeof item.id !== 'string' || !item.id) return null;
  if (typeof item.name !== 'string' || !item.name) return null;
  if (!Number.isFinite(item.basePrice) || item.basePrice <= 0) return null;
  return {
    items: [{
      id: 'agent-item-1',
      menuItemId: item.id,
      name: item.name,
      quantity: 1,
      unitPrice: item.basePrice,
      totalPrice: item.basePrice,
    }],
    deliveryAddress: { ...FIXED_DELIVERY_ADDRESS },
    specialInstructions: 'OHPP agent demo order (synthetic).',
  };
}

export function formatMoney(pence) {
  const value = Number.isFinite(pence) ? pence : 0;
  return `£${(value / 100).toFixed(2)}`;
}

// 'confirmed' | 'pending' | 'cancelled' | 'problem'
export function classifyOrderStatus(order) {
  const status = order && typeof order.status === 'string' ? order.status : '';
  if (status === 'confirmed' || status === 'preparing' || status === 'out_for_delivery' || status === 'delivered') return 'confirmed';
  if (status === 'pending_confirmation') return 'pending';
  if (status === 'cancelled') return 'cancelled';
  return 'problem';
}

export function createInitialState() {
  return {
    phase: 'idle',
    stepIndex: 0,
    connected: null,
    item: null,
    orderId: null,
    orderStatus: null,
    pollCount: 0,
    submitted: false,
    skippedWait: false,
    outcome: null,
    message: '',
  };
}

function finish(state, outcome, stepIndex, message) {
  return { ...state, phase: 'done', outcome, stepIndex, message };
}

export function reduceAgentEvent(state, event) {
  if (!event || typeof event.type !== 'string') return state;
  if (event.type === 'RUN_RESET') return createInitialState();
  if (event.type === 'RUN_STARTED') {
    return {
      ...createInitialState(),
      phase: 'running',
      stepIndex: 0,
      message: 'Checking whether the signed-in account is connected to OHPP at Pizza…',
    };
  }
  if (state.phase !== 'running') return state;

  switch (event.type) {
    case 'CONNECTION_KNOWN': {
      const connected = event.connected === true;
      return {
        ...state,
        connected,
        stepIndex: 1,
        message: connected
          ? 'Pizza reports this account is connected to OHPP. Expect the order to wait for a direct human response.'
          : 'Pizza reports this account is not connected to OHPP. Expect the order to complete without a participation request.',
      };
    }
    case 'MENU_CHOSEN':
      return {
        ...state,
        item: event.item || null,
        stepIndex: 2,
        message: event.item
          ? `Menu fetched. Agent chose ${event.item.name} (${formatMoney(event.item.basePrice)}).`
          : 'Menu fetched, but no available pizza was found.',
      };
    case 'ORDER_PLACED': {
      if (state.submitted) return state;
      const order = event.order || {};
      const outcome = classifyOrderStatus(order);
      const base = { ...state, submitted: true, orderId: order.id || null, orderStatus: order.status || null };
      if (outcome === 'confirmed') {
        return finish({ ...base, skippedWait: true }, 'confirmed', 4, state.connected
          ? 'Order confirmed by Pizza.'
          : 'Order confirmed directly by Pizza. No OHPP participation was requested for this run.');
      }
      if (outcome === 'pending') {
        return {
          ...base, stepIndex: 3,
          message: 'Pizza is waiting. Review the order with your provider. The agent cannot answer for you.',
        };
      }
      if (outcome === 'cancelled') {
        return finish(base, 'cancelled', 4, 'Order was cancelled. The agent has stopped. It will not resubmit.');
      }
      return finish(base, 'problem', 4, 'Pizza returned an unexpected order state. The agent has stopped. It will not resubmit.');
    }
    case 'POLL_RESULT': {
      if (!state.submitted || state.outcome) return state;
      const order = event.order || {};
      const outcome = classifyOrderStatus(order);
      const polled = { ...state, pollCount: state.pollCount + 1, orderStatus: order.status || state.orderStatus };
      if (outcome === 'pending') {
        if (polled.pollCount > MAX_WAIT_POLLS) {
          return finish(polled, 'problem', 4, 'Still waiting after the polling budget. The agent has stopped without resubmitting. Check the order in Pizza.');
        }
        return { ...polled, stepIndex: 3, message: 'Waiting for a direct reply. Review the order with your provider.' };
      }
      if (outcome === 'confirmed') {
        return finish(polled, 'confirmed', 4, 'Pizza confirmed the order after the Resolver reported a direct reply.');
      }
      if (outcome === 'cancelled') {
        return finish(polled, 'cancelled', 4, 'The request was not confirmed and the order was cancelled. The agent has stopped. It will not resubmit.');
      }
      return finish(polled, 'problem', 4, 'Pizza returned an unexpected order state while polling. The agent has stopped. It will not resubmit.');
    }
    case 'FAILED':
      return finish(state, 'problem', 4, `${event.message || 'Something went wrong.'} The agent has stopped. It will not resubmit.`);
    default:
      return state;
  }
}
