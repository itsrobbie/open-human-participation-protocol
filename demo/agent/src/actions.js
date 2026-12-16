import {
  boundedTimeoutMs, buildOrderPayload, createInitialState, reduceAgentEvent, FIXED_DELIVERY_ADDRESS, formatMoney,
  MAX_WAIT_MS, MAX_WAIT_POLLS, pollDelayMs,
} from './logic.js';

const shipping = 499;
const incidents = ['chair', 'desk'];
const estimate = 100;

function validId(id) {
  return typeof id === 'string' && /^[A-Za-z0-9_-]+$/.test(id);
}

export async function loadChoices(service, api) {
  switch (service) {
    case 'pizza':
      return (await api('/api/menu'))
        .filter(item => item?.category === 'pizza' && item.available === true && buildOrderPayload(item))
        .map(item => ({ id: item.id, label: `${item.name} · ${formatMoney(item.basePrice)}`, item }));
    case 'bank':
      return (await api('/api/accounts'))
        .filter(account => account.ohppRegistration?.resolverUrl && validId(account.id))
        .flatMap(account => account.payees.filter(payee => validId(payee.id)).map(payee => ({
          id: `${account.id}:${payee.id}`,
          label: `${account.name} → ${payee.name} · £12.50`,
          payload: { fromAccountId: account.id, toPayeeId: payee.id, amount: 12.5, reference: 'World' },
        })));
    case 'marketplace': {
      const { line1, city, postcode } = FIXED_DELIVERY_ADDRESS;
      const { products } = await api('/api/products?sortBy=price');
      return products.filter(p => validId(p.id) && p.stock > 0 && Number.isInteger(p.price)
        && p.price > 0 && p.price + shipping < 10000)
        .map(p => ({
          id: p.id,
          label: `${p.name} · ${formatMoney(p.price + shipping)} delivered`,
          payload: { items: [{ productId: p.id, quantity: 1 }], shippingAddress: { line1, city, postcode, country: 'UK' } },
        }));
    }
    case 'insurance': {
      const today = new Date().toISOString().slice(0, 10);
      const choices = [];
      for (const policy of await api('/api/policies')) {
        if (!validId(policy.id) || !policy.customerName || policy.status !== 'Active'
          || !(policy.coverageLimit >= estimate && policy.validFrom <= today && policy.validFrom <= policy.validTo)) continue;
        for (const item of incidents) {
          const description = 'Water damaged a ' + item;
          choices.push({
            id: policy.id + ':' + item,
            label: `${policy.policyNumber} · ${description} · £${estimate}`,
            payload: { policyId: policy.id, claimantName: policy.customerName, incidentDate: policy.validFrom,
              description, estimatedAmount: estimate },
          });
        }
      }
      return choices;
    }
    default: throw new Error('Unknown company.');
  }
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

// Only status reads enter this loop. Each read settles before the next delay starts.
export async function pollUntilDone(read, accept, { now = Date.now, wait = sleep } = {}) {
  const deadline = now() + MAX_WAIT_MS;
  for (let n = 0; n < MAX_WAIT_POLLS; n++) {
    const delay = pollDelayMs(deadline - now());
    if (!delay) break;
    await wait(delay);
    const timeout = boundedTimeoutMs(deadline - now());
    if (!timeout) break;
    const result = await read(timeout);
    if (now() >= deadline) break;
    if (accept(result)) return;
  }
  throw new Error('Timed out waiting for a reply.');
}

function check(condition) {
  if (!condition) throw new Error('The service response did not match this action.');
}

function terminal(update, status, outcome, message, stepIndex = 4) {
  update({ stepIndex, status, outcome, message });
  return true;
}

async function orderPizza(choice, api, update, clock) {
  let state = createInitialState();
  function dispatch(event) {
    state = reduceAgentEvent(state, event);
    update(state);
  }
  dispatch({ type: 'RUN_STARTED' });
  const { connected } = await api('/api/ohpp/status');
  check(typeof connected === 'boolean');
  dispatch({ type: 'CONNECTION_KNOWN', connected });
  const menu = await loadChoices('pizza', api);
  const current = menu.find(entry => entry.id === choice.id);
  if (!current || current.label !== choice.label) throw new Error('The menu changed. Reset and choose again.');
  dispatch({ type: 'MENU_CHOSEN', item: current.item });
  const order = await api('/api/orders', { method: 'POST', body: JSON.stringify(buildOrderPayload(current.item)) });
  check(validId(order.id));
  dispatch({ type: 'ORDER_PLACED', order });
  if (state.outcome) return;
  await pollUntilDone(timeout => api(`/api/orders/${order.id}/status`, {}, timeout), next => {
    check(next.id === order.id);
    dispatch({ type: 'POLL_RESULT', order: next });
    return state.outcome;
  }, clock);
}

async function transfer(payload, api, update, clock) {
  let result;
  try {
    result = await api('/api/transfers', { method: 'POST', body: JSON.stringify(payload) });
  } catch (error) {
    if (error.httpStatus === 400 && error.serviceStatus === 'Failed') {
      return terminal(update, 'Failed', 'cancelled', error.message, 2);
    }
    if (error.httpStatus === 404) {
      return terminal(update, 'Blocked', 'cancelled', 'Bank could not find this account or payee. Reset to refresh the list.', 2);
    }
    throw error;
  }
  if (['Denied', 'Failed', 'Expired'].includes(result.status)) {
    return terminal(update, result.status, 'cancelled', 'Bank did not complete this transfer.', 2);
  }
  const requestId = result.participationRequestId;
  check(result.success === true && result.status === 'PendingApproval' && validId(requestId));
  update({ stepIndex: 3, requestId, status: result.status,
    message: 'Review the transfer on your enrolled device. Bank requires a direct device reply.' });
  const path = `/api/transfers/${requestId}/status?accountId=${payload.fromAccountId}`;
  await pollUntilDone(timeout => api(path, {}, timeout), next => {
    check(next.participationRequestId == null || next.participationRequestId === requestId);
    if (next.status === 'PendingApproval' && next.success === true) return false;
    if (next.status === 'Completed' && next.success === true) {
      return terminal(update, next.status, 'confirmed', 'Bank completed the transfer.');
    }
    check(['Denied', 'Failed', 'Expired'].includes(next.status));
    return terminal(update, next.status, 'cancelled', 'Bank did not complete this transfer.');
  }, clock);
}

async function purchase(payload, api, update, clock) {
  const initial = await api('/api/purchases', { method: 'POST', body: JSON.stringify(payload) });
  const { id, participationRequestId: requestId } = initial;
  check(validId(id) && validId(requestId));
  update({ stepIndex: 3, actionId: id, requestId, status: initial.status,
    message: 'Waiting for Marketplace. Check your provider for a request or an automatic reply.' });
  function accept(next) {
    check(next.id === id && next.participationRequestId === requestId);
    if (next.status === 'pending_confirmation') return false;
    check(['confirmed', 'cancelled'].includes(next.status));
    const method = next.resolutionMethod ? ` Reported method · ${next.resolutionMethod}.` : '';
    const reason = next.participationStatus === 'expired' ? ' The request expired.' : '';
    return terminal(update, next.status, next.status, `Marketplace ${next.status} the purchase.${reason}${method}`);
  }
  if (!accept(initial)) await pollUntilDone(timeout => api(`/api/purchases/${id}/status`, {}, timeout), accept, clock);
}

const dispositions = new Map([
  ['MoreInformationRequired', 'Insurance needs more information. Open the claim to continue.'],
  ['ApprovedForNextStep', 'Insurance approved the next step. No payout has been made.'],
  ['Escalated', 'Insurance escalated the claim for review.'],
  ['Expired', 'The request expired. Check the submitted claim in Insurance.'],
  ['Cancelled', 'Insurance cancelled the claim.'],
]);

async function claim(payload, api, update, clock) {
  const submitted = await api('/api/claims', { method: 'POST', body: JSON.stringify(payload) });
  const { id, status } = submitted;
  check(validId(id) && status === 'Submitted');
  update({ stepIndex: 2, actionId: id, status, message: 'Claim submitted. Asking Insurance for the next step.' });
  const path = `/api/claims/${id}/participation`;
  const { isSuccess, requestId } = await api(path + '?scenario=SelectDisposition', { method: 'POST' });
  check(isSuccess === true && validId(requestId));
  update({ stepIndex: 3, requestId, status: 'AwaitingParticipation',
    message: 'Choose the next step on your enrolled device. Only Insurance can apply the answer.' });
  await pollUntilDone(timeout => api(path + '/status', {}, timeout), next => {
    check(next.id === id && next.participationRequestId === requestId);
    if (next.status === 'AwaitingParticipation') return false;
    check(dispositions.has(next.status));
    const stopped = ['Expired', 'Cancelled'].includes(next.status);
    return terminal(update, next.status, stopped ? 'cancelled' : 'confirmed', dispositions.get(next.status));
  }, clock);
}

export function runAction(service, choice, api, update, clock) {
  switch (service) {
    case 'pizza': return orderPizza(choice, api, update, clock);
    case 'bank': return transfer(choice.payload, api, update, clock);
    case 'marketplace': return purchase(choice.payload, api, update, clock);
    case 'insurance': return claim(choice.payload, api, update, clock);
    default: throw new Error('Unknown action.');
  }
}
