import { STEP_LABELS } from './logic.js';

export const companies = {
  pizza: {
    name: 'Pizza', symbol: '🍕', company: 'Slice & Dice Pizza', title: 'Order a pizza',
    description: 'The agent orders one pizza for delivery to 1 Demo Street, London. Keep the first available pizza or choose another.',
    choice: 'Pizza from today’s menu', empty: 'No pizza is available right now.',
    steps: STEP_LABELS,
    facts: [['Chosen pizza', 'chosen-pizza'], ['Order ID', 'order-id'], ['Order status', 'order-status']],
    help: 'How the two runs differ',
    notes: [
      ['Without OHPP', 'Pizza can confirm the order immediately. Find the order ID in My Orders, then reset the agent.'],
      ['With OHPP connected', 'Connect in Pizza settings and repeat the order. Pizza waits for a direct confirmation. A rule or delegate cannot confirm this checkout.'],
      ['What the record means', 'Pizza checks the signed reply. A browser reply records a response path. It cannot establish who was at the keyboard.'],
    ],
  },
  bank: {
    name: 'Bank', symbol: '🏦', company: 'Bank · Existing payees', title: 'Send £12.50',
    description: 'Choose a linked account and one of its saved payees. The agent requests an immediate transfer with the reference “World”.',
    choice: 'Account and payee', empty: 'No eligible payee. Connect an account with a saved payee in Bank, then reset.',
    steps: ['Find linked accounts', 'Choose payee', 'Submit transfer', 'Wait for device reply', 'Bank outcome'],
    facts: [['Transfer', 'ohpp.agent.transfer'], ['Transfer request ID', 'ohpp.agent.request-id'], ['Service status', 'ohpp.agent.status']],
    help: 'Who can move the money?',
    notes: [
      ['Before you start', 'Connect OHPP in Bank. Only accounts with a provider link and a saved payee appear here.'],
      ['Device required', 'Review the payee and amount on your enrolled device. Bank refuses a browser, rule or delegated reply for this transfer.'],
      ['Check the account', 'Bank decides whether to complete the transfer. Check the account activity before repeating an uncertain transfer.'],
    ],
  },
  marketplace: {
    name: 'Marketplace', symbol: '🛍️', company: 'Marketplace · Single item', title: 'Buy one item',
    description: 'Choose an item for delivery to 1 Demo Street, London. Each total includes £4.99 shipping and stays below £100.',
    choice: 'In-stock item', empty: 'No items are available within this budget.',
    steps: ['Find available items', 'Choose item', 'Submit purchase', 'Wait for decision', 'Purchase outcome'],
    help: 'How a purchase proceeds',
    notes: [
      ['Connect first', 'Link your provider in Marketplace settings. This agent cannot shop without a link.'],
      ['Your decision', 'Answer through your provider or use an eligible rule or delegate. Manage any required grant in Marketplace.'],
      ['Check the purchase', 'Marketplace checks the response and decides whether to confirm. Match the purchase ID with your account.'],
    ],
  },
  insurance: {
    name: 'Insurance', symbol: '☂️', company: 'Insurance · Contents claim', title: 'File a £100 claim',
    description: 'Choose a policy and a water damage incident. The agent submits a claim for the first day of cover and asks Insurance for the next step.',
    choice: 'Policy and incident', empty: 'No active policy covers this claim.',
    steps: ['Find active policies', 'Submit claim', 'Request next step', 'Wait for device reply', 'Claim outcome'],
    help: 'What happens to the claim?',
    notes: [
      ['Connect first', 'Connect your provider in Insurance before submitting a claim.'],
      ['Choose on your device', 'Review the claim on your enrolled device. Insurance requires a direct device reply to decide the next step.'],
      ['Keep the claim ID', 'The claim can remain submitted if participation fails. Check Insurance before filing again.'],
    ],
  },
};
