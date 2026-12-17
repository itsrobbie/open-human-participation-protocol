import { it } from 'node:test';
import assert from 'node:assert/strict';
import { loadChoices, runAction, pollUntilDone } from '../src/actions.js';
import { MAX_WAIT_MS, MAX_WAIT_POLLS } from '../src/logic.js';

const bank = [
  { id: 'unlinked', payees: [{ id: 'other' }] },
  { id: 'demo-account', name: 'Checking', ohppRegistration: { resolverUrl: 'https://resolver:8443' },
    payees: [{ id: 'a', name: 'Anna' }, { id: 'b', name: 'Bob' }] },
];
const products = { products: [
  { id: 'sold', name: 'Tea', stock: 0, price: 30 },
  { id: 'high', name: 'Radio', stock: 1, price: 9501 },
  { id: 'ok', name: 'Speaker', stock: 1, price: 9500 },
] };
const policies = [
  { id: 'old', status: 'Expired' },
  { id: 'active', policyNumber: 'POL-1', status: 'Active', coverageLimit: 500,
    validFrom: '2026-01-01', validTo: '2027-01-01', customerName: 'Alex' },
];

// Record the public customer calls. Each fixture is consumed at most once.
function scenario(...responses) {
  const calls = [];
  const changes = [];
  async function api(path, options = {}) {
    calls.push([options.method || 'GET', path, options.body && JSON.parse(options.body)]);
    assert.ok(responses.length, 'unexpected call');
    const next = responses.shift();
    if (next instanceof Error) throw next;
    return next;
  }
  return { calls, changes, api, run: (service, choice) =>
    runAction(service, choice, api, change => changes.push(change), { wait: async () => {} }) };
}

it('uses only linked Bank payees and polls the selected account once per check until refusal', async () => {
  const pending = { success: true, status: 'PendingApproval', participationRequestId: 'req-1' };
  const s = scenario(bank, pending, pending, { success: false, status: 'Denied' });
  const choices = await loadChoices('bank', s.api);
  assert.equal(choices.length, 2);
  assert.match(choices[1].label, /Bob/);
  await s.run('bank', choices[1]);
  assert.deepEqual(s.calls, [
    ['GET', '/api/accounts', undefined],
    ['POST', '/api/transfers', { fromAccountId: 'demo-account', toPayeeId: 'b', amount: 12.5, reference: 'World' }],
    ['GET', '/api/transfers/req-1/status?accountId=demo-account', undefined],
    ['GET', '/api/transfers/req-1/status?accountId=demo-account', undefined],
  ]);
  assert.equal(s.changes.at(-1).outcome, 'cancelled');
  assert.equal(s.changes.at(-1).status, 'Denied');
});

it('keeps a Marketplace purchase below £100 with shipping and reports the returned method', async () => {
  const purchase = { id: 'p1', participationRequestId: 'r1', status: 'pending_confirmation' };
  const s = scenario(products, purchase, { ...purchase, status: 'confirmed', resolutionMethod: 'delegated' });
  const choices = await loadChoices('marketplace', s.api);
  assert.equal(choices.length, 1);
  assert.match(choices[0].label, /Speaker.*£99.99/);
  await s.run('marketplace', choices[0]);
  assert.deepEqual(s.calls.map(([method, path]) => [method, path]), [
    ['GET', '/api/products?sortBy=price'], ['POST', '/api/purchases'], ['GET', '/api/purchases/p1/status'],
  ]);
  assert.deepEqual(s.calls[1][2].items, [{ productId: 'ok', quantity: 1 }]);
  assert.equal(s.changes.at(-1).outcome, 'confirmed');
  assert.match(s.changes.at(-1).message, /delegated/);
});

it('asks for disposition once on a covered submitted claim and preserves the actual next step', async () => {
  const claim = { id: 'c1', status: 'Submitted', claimNumber: 'C-01' };
  const s = scenario(policies, claim, { isSuccess: true, requestId: 'r1' },
    { ...claim, participationRequestId: 'r1', status: 'MoreInformationRequired', selectedOption: 'more-information' });
  const [choice] = await loadChoices('insurance', s.api);
  await s.run('insurance', choice);
  assert.deepEqual(s.calls, [
    ['GET', '/api/policies', undefined],
    ['POST', '/api/claims', { policyId: 'active', claimantName: 'Alex', incidentDate: '2026-01-01',
      description: 'Water damaged a chair', estimatedAmount: 100 }],
    ['POST', '/api/claims/c1/participation?scenario=SelectDisposition', undefined],
    ['GET', '/api/claims/c1/participation/status', undefined],
  ]);
  assert.equal(s.changes.at(-1).status, 'MoreInformationRequired');
  assert.match(s.changes.at(-1).message, /more information/i);
});

it('retains the submitted claim ID if asking for participation fails and never retries', async () => {
  const s = scenario(policies, { id: 'c1', status: 'Submitted' }, new Error('blocked'));
  const [choice] = await loadChoices('insurance', s.api);
  await assert.rejects(s.run('insurance', choice), /blocked/);
  assert.equal(s.changes.at(-1).actionId, 'c1');
  assert.equal(s.calls.length, 3);
});

it('does not present a result for a different participation request', async () => {
  const s = scenario(policies, { id: 'c1', status: 'Submitted' }, { isSuccess: true, requestId: 'r1' },
    { id: 'c1', participationRequestId: 'r2', status: 'ApprovedForNextStep' });
  const [choice] = await loadChoices('insurance', s.api);
  await assert.rejects(s.run('insurance', choice), /match/);
});

it('stops polling on the first exhausted limit, ignoring responses after the deadline', async () => {
  let count = 0;
  const fixed = { now: () => 0, wait: async () => {} };
  await assert.rejects(pollUntilDone(async () => ++count, () => false, fixed), /Timed out/);
  assert.equal(count, MAX_WAIT_POLLS);
  let time = 0;
  await assert.rejects(pollUntilDone(async () => { time = MAX_WAIT_MS; }, () => assert.fail('late result'),
    { ...fixed, now: () => time }), /Timed out/);
});

it('offers a second distinct incident even with only one covered policy', async () => {
  const s = scenario(policies);
  const choices = await loadChoices('insurance', s.api);
  assert.deepEqual(choices.map(c => c.payload.description), ['Water damaged a chair', 'Water damaged a desk']);
  assert.equal(new Set(choices.map(c => c.id)).size, 2);
});

it('offers available pizzas in menu order and respects the selected pizza on refresh', async () => {
  const menu = ['cheese', 'pepper'].map(id => ({ id, name: id, category: 'pizza', basePrice: 500, available: true }));
  const s = scenario(menu, { connected: true }, menu, { id: 'abc', status: 'pending_confirmation' },
    { id: 'abc', status: 'confirmed' });
  const choices = await loadChoices('pizza', s.api);
  assert.deepEqual(choices.map(c => c.id), ['cheese', 'pepper']);
  await s.run('pizza', choices[1]);
  assert.equal(s.calls[3][2].items[0].menuItemId, 'pepper');
  assert.equal(s.changes.at(-1).outcome, 'confirmed');
});

it('stops before ordering if the pizza price changed', async () => {
  const pizza = { id: 'one', name: 'Cheese', category: 'pizza', basePrice: 500, available: true };
  const s = scenario([pizza], { connected: false }, [{ ...pizza, basePrice: 600 }]);
  const [choice] = await loadChoices('pizza', s.api);
  await assert.rejects(s.run('pizza', choice), /menu changed/i);
  assert.ok(s.calls.every(([method]) => method === 'GET'));
});

it('reports a blocked transfer when Bank returns an HTTP 400 Failed result', async () => {
  const rejection = Object.assign(new Error('Bank refused'), { httpStatus: 400, serviceStatus: 'Failed' });
  const s = scenario(bank, rejection);
  const [choice] = await loadChoices('bank', s.api);
  await s.run('bank', choice);
  assert.equal(s.changes.at(-1).status, 'Failed');
  assert.equal(s.changes.at(-1).outcome, 'cancelled');
  assert.equal(s.calls.length, 2);
});

it('requires a successful bank status before showing completion', async () => {
  const s = scenario(bank, { success: true, status: 'PendingApproval', participationRequestId: 'req' },
    { success: false, status: 'Completed' });
  const [choice] = await loadChoices('bank', s.api);
  await assert.rejects(s.run('bank', choice), /match/);
});
