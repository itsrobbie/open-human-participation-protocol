import './style.css';
import { UserManager } from 'oidc-client-ts';
import {
  FETCH_TIMEOUT_MS,
  MAX_WAIT_MS,
  buildOidcSettings,
  buildOrderPayload,
  boundedTimeoutMs,
  chooseFirstAvailablePizza,
  createInitialState,
  formatMoney,
  pollDelayMs,
  reduceAgentEvent,
  STEP_LABELS,
} from './logic.js';

const app = document.querySelector('#app');

function el(tag, attrs = {}, children = []) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'className') node.className = v;
    else if (k === 'text') node.textContent = v;
    else if (k.startsWith('data-')) node.setAttribute(k, v);
    else if (k === 'disabled') node.disabled = Boolean(v);
    else if (k === 'hidden') node.hidden = Boolean(v);
    else node.setAttribute(k, v);
  }
  for (const child of [children].flat().filter(Boolean)) {
    node.append(child.nodeType ? child : document.createTextNode(child));
  }
  return node;
}

let userManager = null;
let accessToken = null;
let signedInName = '';
let runState = createInitialState();
let connectionKnown = null; // null | boolean (pre-run check)
let runToken = 0;

async function api(path, options = {}, timeoutMs = FETCH_TIMEOUT_MS) {
  const res = await fetch(path, {
    ...options,
    signal: AbortSignal.timeout(timeoutMs),
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${accessToken}`,
    },
  });
  if (res.status === 401) {
    throw new Error('Your Pizza sign-in has expired. Sign in again and check My Orders before placing another order.');
  }
  if (!res.ok) {
    const data = await res.json().catch(() => null);
    throw new Error(data?.error || `Pizza returned HTTP ${res.status}`);
  }
  return res.json();
}

function dispatch(event) {
  runState = reduceAgentEvent(runState, event);
  renderRun();
  return runState;
}

async function followOrder(myToken, orderId) {
  const deadline = Date.now() + MAX_WAIT_MS;
  // Each request settles before the next delay starts. Never retry the order.
  while (myToken === runToken && !runState.outcome) {
    const delay = pollDelayMs(deadline - Date.now());
    if (!delay) break;
    await new Promise(resolve => setTimeout(resolve, delay));
    if (myToken !== runToken) return;
    const timeout = boundedTimeoutMs(deadline - Date.now());
    if (!timeout) break;
    const order = await api(`/api/orders/${encodeURIComponent(orderId)}/status`, {}, timeout);
    if (myToken !== runToken) return;
    if (Date.now() >= deadline) break;
    dispatch({ type: 'POLL_RESULT', order });
  }
  if (!runState.outcome && myToken === runToken) {
    dispatch({ type: 'FAILED', message: 'Timed out waiting for a reply. Check the order in Pizza.' });
  }
}

async function runAgent() {
  if (runState.phase === 'running') return;
  const myToken = ++runToken;
  dispatch({ type: 'RUN_STARTED' });
  try {
    const status = await api('/api/ohpp/status');
    if (myToken !== runToken) return;
    connectionKnown = status.connected === true;
    dispatch({ type: 'CONNECTION_KNOWN', connected: connectionKnown });
    renderConnection();
    const menu = await api('/api/menu');
    if (myToken !== runToken) return;
    const item = chooseFirstAvailablePizza(menu);
    dispatch({ type: 'MENU_CHOSEN', item });
    if (!item) {
      dispatch({ type: 'FAILED', message: 'No available pizza on the menu right now.' });
      return;
    }
    const payload = buildOrderPayload(item);
    if (!payload) {
      dispatch({ type: 'FAILED', message: 'The chosen menu item could not be ordered.' });
      return;
    }
    const order = await api('/api/orders', { method: 'POST', body: JSON.stringify(payload) }, FETCH_TIMEOUT_MS);
    if (myToken !== runToken) return;
    dispatch({ type: 'ORDER_PLACED', order });
    if (!runState.outcome && runState.orderStatus === 'pending_confirmation' && order.id) {
      await followOrder(myToken, order.id);
    }
  } catch (err) {
    if (myToken !== runToken) return;
    dispatch({ type: 'FAILED', message: err.name === 'TimeoutError' ? 'Pizza did not respond in time. Check My Orders before trying again.' : err.message });
  }
}

function resetRun() {
  runToken += 1;
  dispatch({ type: 'RUN_RESET' });
}

function humanStatusText(order) {
  if (!order) return '—';
  if (order.status === 'pending_confirmation') return 'Waiting for direct human response';
  if (order.status === 'confirmed' || order.status === 'preparing') return 'Confirmed';
  if (order.status === 'cancelled') return 'Cancelled';
  return order.status;
}

function connectionLabel() {
  if (!accessToken) return 'Sign in to check whether Pizza is connected to OHPP.';
  if (connectionKnown === null) return 'Checking Pizza connection…';
  return connectionKnown ? 'OHPP connected at Pizza' : 'Not connected to OHPP at Pizza';
}

function renderConnection() {
  const node = document.querySelector('[data-testid="connection-status"]');
  if (!node) return;
  node.textContent = connectionLabel();
  node.dataset.state = connectionKnown === null ? 'unknown' : String(connectionKnown);
}

function renderRun() {
  const steps = document.querySelector('[data-testid="steps"]');
  const message = document.querySelector('[data-testid="run-message"]');
  const result = document.querySelector('[data-testid="result"]');
  const orderIdNode = document.querySelector('[data-testid="order-id"]');
  const orderStatusNode = document.querySelector('[data-testid="order-status"]');
  const chosenNode = document.querySelector('[data-testid="chosen-pizza"]');
  const startBtn = document.querySelector('[data-testid="start-run"]');
  const resetBtn = document.querySelector('[data-testid="reset-run"]');
  if (!steps) return;

  [...steps.children].forEach((li, i) => {
    li.classList.toggle('done', i < runState.stepIndex || runState.phase === 'done');
    li.classList.toggle('active', i === runState.stepIndex && runState.phase === 'running');
    li.setAttribute('aria-current', i === runState.stepIndex && runState.phase === 'running' ? 'step' : 'false');
  });
  if (message) message.textContent = runState.message || 'Ready. Sign in, then start the agent.';
  if (orderIdNode) orderIdNode.textContent = runState.orderId || '—';
  if (orderStatusNode) orderStatusNode.textContent = humanStatusText(runState.orderStatus ? { status: runState.orderStatus } : null);
  if (chosenNode) chosenNode.textContent = runState.item ? `${runState.item.name} (${formatMoney(runState.item.basePrice)})` : '—';
  if (result) {
    result.hidden = !runState.outcome;
    result.dataset.outcome = runState.outcome || '';
    result.textContent = runState.outcome ? runState.message : '';
    result.className = `result ${runState.outcome || ''}`.trim();
  }
  if (startBtn) startBtn.disabled = runState.phase === 'running' || !accessToken;
  if (resetBtn) resetBtn.disabled = runState.phase === 'running';
}

function render() {
  app.replaceChildren();
  const header = el('header', { className: 'topbar' }, [
    el('div', { className: 'brand', 'data-testid': 'app-title' }, [
      el('span', { className: 'brand-mark', text: '🍕' }),
      el('div', {}, [
        el('strong', { text: 'OHPP Agent Demo' }),
        el('small', { text: 'Slice & Dice Pizza · Scripted demo' }),
      ]),
    ]),
    el('div', { className: 'top-actions', 'data-testid': 'auth-area' }, signedInName
      ? [
          el('span', { className: 'signed-in', 'data-testid': 'signed-in-user', text: signedInName }),
          el('button', { className: 'btn ghost', 'data-testid': 'sign-out', type: 'button', text: 'Leave demo' }),
        ]
      : [el('button', { className: 'btn primary', 'data-testid': 'sign-in', type: 'button', text: 'Sign in' })]),
  ]);

  const signInBtn = header.querySelector('[data-testid="sign-in"]');
  if (signInBtn) signInBtn.addEventListener('click', () => userManager?.signinRedirect());
  const signOutBtn = header.querySelector('[data-testid="sign-out"]');
  if (signOutBtn) signOutBtn.addEventListener('click', async () => {
    await userManager.removeUser();
    window.location.reload();
  });

  const stepsList = el('ol', { className: 'steps', 'data-testid': 'steps' },
    STEP_LABELS.map((label) => el('li', { className: 'step' }, [
      el('span', { className: 'step-dot', 'aria-hidden': 'true', text: '•' }),
      el('span', { text: label }),
    ])));

  const mainCard = el('section', { className: 'card hero' }, [
    el('p', { className: 'kicker', text: 'Same task, two runs' }),
    el('h1', { text: 'An agent orders pizza — with or without a human in the loop' }),
    el('p', { className: 'lede', text: 'This scripted agent picks the first available pizza from the menu, places a test order on your behalf and checks its progress. Pizza decides when to ask you for confirmation.' }),
    el('div', { className: 'connection', 'data-testid': 'connection-status', 'data-state': connectionKnown === null ? 'unknown' : String(connectionKnown), role: 'status', text: connectionLabel() }),
    stepsList,
    el('p', { className: 'message', 'data-testid': 'run-message', role: 'status', 'aria-live': 'polite', text: runState.message || (accessToken ? 'Ready. Start the agent.' : 'Sign in to your own synthetic account to begin.') }),
    renderFacts(),
    el('div', { className: 'actions' }, [
      el('button', { className: 'btn primary large', 'data-testid': 'start-run', type: 'button', text: 'Start agent run', disabled: runState.phase === 'running' || !accessToken }),
      el('button', { className: 'btn secondary large', 'data-testid': 'reset-run', type: 'button', text: 'Reset', disabled: runState.phase === 'running' }),
    ]),
    el('div', { className: 'result', 'data-testid': 'result', role: 'status', hidden: !runState.outcome, 'data-outcome': runState.outcome || '' }, runState.outcome ? runState.message : ''),
  ]);
  mainCard.querySelector('[data-testid="start-run"]').addEventListener('click', runAgent);
  mainCard.querySelector('[data-testid="reset-run"]').addEventListener('click', resetRun);

  const help = el('section', { className: 'card help', 'data-testid': 'help' }, [
    el('h2', { text: 'How the two runs differ' }),
    el('div', { className: 'help-grid' }, [
      el('article', {}, [
        el('h3', { text: 'Without OHPP' }),
        el('p', { text: 'If your account is not connected at Pizza, Pizza confirms the order directly. The agent finishes immediately and says so — no participation request is sent.' }),
      ]),
      el('article', {}, [
        el('h3', { text: 'With OHPP connected' }),
        el('p', { text: 'Pizza sends a direct confirmation request. The order stays pending while you answer in Portal or your enrolled client. The agent only polls Pizza’s order status and finishes on confirmed; a cancellation or problem stops it without resubmission.' }),
      ]),
      el('article', {}, [
        el('h3', { text: 'What the record means' }),
        el('p', { text: 'Pizza checks the signed answer and the reported method. A browser reply tells Pizza what the Resolver recorded. It cannot establish who was at the keyboard.' }),
      ]),
    ]),
    el('p', { className: 'note', text: 'After the first order, open Settings in Pizza. Choose Connect OHPP, register the link in Portal, then run the same order again here.' }),
  ]);

  const footer = el('footer', { className: 'footer', 'data-testid': 'footer-note' }, [
    el('span', { text: 'Local demo · Synthetic accounts and orders · No purchase or delivery' }),
  ]);

  app.append(header, el('main', { className: 'layout' }, [mainCard, help]), footer);
  renderRun();
  renderConnection();
}

function renderFacts() {
  const rows = [
    ['Chosen pizza', 'chosen-pizza', runState.item ? `${runState.item.name} (${formatMoney(runState.item.basePrice)})` : '—'],
    ['Order ID (live)', 'order-id', runState.orderId || '—'],
    ['Order status', 'order-status', humanStatusText(runState.orderStatus ? { status: runState.orderStatus } : null)],
  ];
  return el('dl', { className: 'facts', 'data-testid': 'run-facts' },
    rows.map(([term, testid, value]) => el('div', { className: 'fact' }, [
      el('dt', { text: term }),
      el('dd', { 'data-testid': testid, text: value }),
    ])));
}

async function loadConnection() {
  if (!accessToken) return;
  try {
    const status = await api('/api/ohpp/status');
    connectionKnown = status.connected === true;
  } catch {
    connectionKnown = null;
  }
  renderConnection();
  const node = document.querySelector('[data-testid="connection-status"]');
  if (node && connectionKnown === null) node.textContent = 'Could not reach Pizza. Reload to check again.';
}

async function init() {
  const settings = buildOidcSettings(window.location.origin);
  userManager = new UserManager(settings);
  try {
    if (window.location.pathname === '/callback') {
      const cbUser = await userManager.signinRedirectCallback();
      accessToken = cbUser.access_token || null;
      signedInName = (cbUser.profile && (cbUser.profile.name || cbUser.profile.preferred_username || cbUser.profile.email)) || 'Signed in';
      window.history.replaceState({}, document.title, '/');
    } else {
      const existing = await userManager.getUser();
      if (existing && !existing.expired) {
        accessToken = existing.access_token || null;
        signedInName = (existing.profile && (existing.profile.name || existing.profile.preferred_username || existing.profile.email)) || 'Signed in';
      }
    }
  } catch (err) {
    // Leave a signed-out, readable page rather than a blank screen.
    console.error('OIDC init failed', err);
  }
  runState = createInitialState();
  render();
  if (accessToken) loadConnection();
}

init();
