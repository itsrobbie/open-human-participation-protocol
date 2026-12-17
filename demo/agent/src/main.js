import './style.css';
import { UserManager } from 'oidc-client-ts';
import { buildOidcSettings, FETCH_TIMEOUT_MS, formatMoney, serviceSelection } from './logic.js';
import { loadChoices, runAction } from './actions.js';
import { companies } from './companies.js';

const find = selector => document.querySelector(selector);
const byId = id => find(`[data-testid="${id}"]`);
const choice = find('#choice');
const connection = byId('connection-status');
const start = byId('start-run');
const reset = byId('reset-run');
const signIn = byId('sign-in');
const signOut = byId('sign-out');
const message = byId('run-message');
const result = byId('result');
const steps = byId('steps');
const selectionKey = 'ohpp.agent.company';
let service;
let company;
let manager;
let user;
let choices = [];
let state = {};
let busy = false;

function element(tag, text, id) {
  const node = document.createElement(tag);
  node.textContent = text;
  if (id) node.dataset.testid = id;
  return node;
}

const { services, initial } = serviceSelection(import.meta.env.VITE_OHPP_WORLD, sessionStorage.getItem(selectionKey));
const nav = find('nav');
nav.hidden = services.length === 1;
for (const id of services) {
  const { name, symbol } = companies[id];
  const button = element('button', name, 'ohpp.agent.service.' + id);
  button.dataset.service = id;
  const icon = element('span', symbol);
  icon.setAttribute('aria-hidden', 'true');
  button.prepend(icon);
  button.addEventListener('click', () => {
    if (!busy && service !== id) selectCompany(id);
  });
  nav.append(button);
}

function controls() {
  for (const button of nav.children) {
    button.disabled = busy;
    button.setAttribute('aria-pressed', String(button.dataset.service === service));
  }
  signIn.hidden = !!user;
  signIn.disabled = busy || !manager;
  signOut.hidden = !user;
  signOut.disabled = busy;
  const account = byId('signed-in-user');
  account.hidden = !user;
  account.textContent = user
    ? `${company.name} · ${user.profile.name || user.profile.preferred_username || 'Signed in'}` : '';
  choice.disabled = busy || !choices.length || !!state.outcome;
  start.disabled = choice.disabled || !user;
  reset.disabled = busy || !user;
}

function renderCompany() {
  document.body.dataset.service = service;
  find('#company').textContent = company.company;
  find('#task-title').textContent = company.title;
  find('#description').textContent = company.description;
  find('label').textContent = company.choice;
  choice.dataset.testid = 'ohpp.agent.choice.' + service;
  signIn.textContent = 'Sign in to ' + company.name;
  signOut.textContent = 'Leave ' + company.name;
  steps.replaceChildren(...company.steps.map(label => element('li', label)));
  find('#help-title').textContent = company.help;
  find('.notes').replaceChildren(...company.notes.map(([title, text]) => {
    const article = element('article', '');
    article.append(element('h3', title), element('p', text));
    return article;
  }));
  const facts = company.facts || [
    [service === 'insurance' ? 'Claim ID' : 'Purchase ID', 'ohpp.agent.action-id'],
    ['Participation ID', 'ohpp.agent.request-id'], ['Service status', 'ohpp.agent.status'],
  ];
  byId('run-facts').replaceChildren(...facts.map(([label, id]) => {
    const row = element('div', '');
    row.append(element('dt', label), element('dd', '–', id));
    return row;
  }));
}

function showConnection(connected) {
  connection.dataset.state = String(connected);
  connection.textContent = connected ? 'OHPP connected at Pizza' : 'Not connected to OHPP at Pizza';
}

function update(change) {
  state = { ...state, ...change };
  const { stepIndex, outcome, orderStatus, item } = state;
  const problem = outcome === 'problem';
  for (const [index, step] of [...steps.children].entries()) {
    const current = index === stepIndex;
    if (index === 3 && state.skippedWait) {
      step.className = 'skipped';
      step.textContent = 'No wait needed';
      step.removeAttribute('aria-current');
      continue;
    }
    if (step.textContent !== company.steps[index]) step.textContent = company.steps[index];
    step.className = current ? (problem ? 'error' : outcome ? outcome : 'active')
      : index < stepIndex ? 'done' : '';
    step.setAttribute('aria-current', current ? 'step' : 'false');
  }
  if (service === 'pizza') {
    if (typeof state.connected === 'boolean') showConnection(state.connected);
    const statuses = { pending_confirmation: 'Waiting for direct human response', confirmed: 'Confirmed',
      preparing: 'Confirmed', cancelled: 'Cancelled' };
    byId('order-status').textContent = statuses[orderStatus] || orderStatus || '–';
    byId('order-id').textContent = state.orderId || '–';
    byId('chosen-pizza').textContent = item ? `${item.name} (${formatMoney(item.basePrice)})` : '–';
  } else {
    if (service === 'bank') {
      byId('ohpp.agent.transfer').textContent = state.requestId ? choice.selectedOptions[0].textContent : '–';
    } else {
      byId('ohpp.agent.action-id').textContent = state.actionId || '–';
    }
    byId('ohpp.agent.request-id').textContent = state.requestId || '–';
    byId('ohpp.agent.status').textContent = state.status || '–';
  }
  message.hidden = !!outcome;
  message.dataset.attention = String(stepIndex === 3);
  if (!outcome && message.textContent !== state.message) message.textContent = state.message;
  result.hidden = !outcome;
  result.dataset.outcome = outcome || '';
  result.setAttribute('role', problem ? 'alert' : 'status');
  result.textContent = outcome ? state.message : '';
}

async function api(path, options = {}, timeout = FETCH_TIMEOUT_MS) {
  if (!user || user.expired) {
    user = null;
    throw new Error('Sign in again to continue.');
  }
  const res = await fetch(path, {
    ...options, signal: AbortSignal.timeout(timeout), redirect: 'error', cache: 'no-store',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${user.access_token}` },
  });
  if (res.status === 401) {
    user = null;
    throw new Error('Your sign-in expired. Sign in again.');
  }
  if (!res.ok) {
    const data = await res.json().catch(() => null);
    const reason = typeof data?.error === 'string' ? data.error : 'Check the account and its provider link.';
    const error = new Error(`${company.name} returned HTTP ${res.status}. ${reason}`);
    error.httpStatus = res.status;
    error.serviceStatus = data?.status;
    throw error;
  }
  return res.json();
}

function explain(error) {
  if (error.name === 'TimeoutError') return company.name + ' did not respond in time.';
  if (error instanceof TypeError || error instanceof SyntaxError) return 'Could not read the response from ' + company.name + '.';
  return error.message;
}

async function prepare() {
  busy = true;
  choices = [];
  state = {};
  controls();
  connection.dataset.state = 'unknown';
  connection.textContent = user ? 'Loading choices…'
    : services.length === 1 ? 'Sign in to see the Pizza menu.' : 'Each company has a separate sign-in.';
  choice.replaceChildren(new Option(user ? 'Loading…' : 'Sign in to see choices'));
  update({ message: user ? 'Looking up your options…' : `Sign in to ${company.name} to begin.` });
  try {
    if (!user) return;
    const available = await loadChoices(service, api);
    if (service === 'pizza') {
      const status = await api('/api/ohpp/status');
      if (typeof status.connected !== 'boolean') throw new Error('Could not verify the Pizza connection.');
      showConnection(status.connected);
    } else {
      connection.textContent = 'Signed in to ' + company.name;
    }
    choices = available;
    if (!choices.length) {
      choice.replaceChildren(new Option('No available choices'));
      update({ outcome: 'problem', message: company.empty });
      return;
    }
    choice.replaceChildren(...choices.map(entry => new Option(entry.label, entry.id)));
    update({ stepIndex: service === 'pizza' ? undefined : 0,
      message: 'Check your choice, then start the run. The agent cannot answer participation requests.' });
  } catch (error) {
    choice.replaceChildren(new Option('Unavailable'));
    connection.textContent = 'Choices unavailable';
    update({ outcome: 'problem', message: explain(error) + (user ? ' Reset to refresh choices.' : '') });
  } finally {
    busy = false;
    controls();
  }
}

start.addEventListener('click', async () => {
  const selected = choices.find(entry => entry.id === choice.value);
  if (busy || !user || !selected || state.outcome) return;
  busy = true;
  controls();
  if (service !== 'pizza') update({ stepIndex: service === 'insurance' ? 1 : 2, message: 'Submitting your selection…' });
  try {
    await runAction(service, selected, api, update);
  } catch (error) {
    update({ outcome: 'problem', message: `${explain(error)} The agent stopped without retrying. Check ${company.name} before starting again.` });
  } finally {
    busy = false;
    controls();
  }
});

reset.addEventListener('click', prepare);

signIn.addEventListener('click', async () => {
  busy = true;
  controls();
  try {
    await manager.signinRedirect();
  } catch {
    busy = false;
    controls();
    update({ outcome: 'problem', message: 'Could not open sign-in. Please try again.' });
  }
});

signOut.addEventListener('click', async () => {
  busy = true;
  controls();
  try {
    await manager.removeUser();
    user = null;
    await prepare();
  } catch {
    busy = false;
    controls();
    update({ outcome: 'problem', message: 'Could not clear this sign-in. Reload and try again.' });
  }
});

async function selectCompany(id) {
  busy = true;
  service = id;
  company = companies[id];
  user = null;
  manager = null;
  renderCompany();
  controls();
  const callback = location.pathname === '/callback';
  try {
    sessionStorage.setItem(selectionKey, service);
    manager = new UserManager(buildOidcSettings(location.origin, service, import.meta.env.VITE_WORLD_KEYCLOAK_PORT));
    const account = callback ? await manager.signinRedirectCallback() : await manager.getUser();
    if (account?.access_token && !account.expired) user = account;
  } catch {
    await prepare();
    update({ outcome: 'problem', message: 'Sign-in failed. Check the local login settings and try again.' });
    return;
  } finally {
    if (callback) history.replaceState({}, document.title, '/');
  }
  await prepare();
}

selectCompany(initial);
