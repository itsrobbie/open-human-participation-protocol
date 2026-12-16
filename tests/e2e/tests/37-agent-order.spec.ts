import { expect, test } from '@playwright/test'
import { runWholeCaseWithPortalAttester } from '../fixtures/whole-case-scenario'
import { PizzaPage } from '../pages/pizza'
import { AGENT_URL } from '../test-urls'

// Runs after the disconnected Pizza checks and before the connected checkout.
// The agent has a separate browser session and can observe only Pizza's API.
test('same agent and account, with and without an OHPP handoff', async ({ browser, page, context }) => {
  test.setTimeout(180_000)
  const pizza = new PizzaPage(page)
  const portal = await context.newPage()
  const agent = await browser.newPage()
  try {
    await agent.goto(AGENT_URL)
    await agent.getByTestId('sign-in').click()
    await agent.locator('#username').fill('demo')
    await agent.locator('#password').fill('demo')
    await agent.locator('#kc-login').click()
    const run = agent.getByTestId('start-run')
    const status = agent.getByTestId('order-status')
    const id = agent.getByTestId('order-id')
    const item = agent.getByTestId('chosen-pizza')
    await expect(agent.getByTestId('connection-status')).toContainText('Not connected')
    await run.click()
    await expect(status).toHaveText('Confirmed', { timeout: 15_000 })
    const unchecked = await id.innerText()
    const firstPizza = await item.innerText()
    await agent.getByTestId('reset-run').click()

    await runWholeCaseWithPortalAttester(portal, {
      requester: {
        name: 'Order agent',
        historyMatch: pizza.historyMatch,
        async isAlreadyConnected() {
          const linked = await pizza.isAlreadyConnected()
          expect(linked).toBe(false)
          return linked
        },
        generateChallengeUri: () => pizza.generateChallengeUri(),
        confirmConnected: () => pizza.confirmConnected(),
        async initiateAction() {
          await run.click()
          await expect(status).toHaveText('Waiting for direct human response', { timeout: 15_000 })
          await expect(item).toHaveText(firstPizza)
          await expect(id).not.toHaveText(unchecked)
        },
        async assertDoneState() {
          await expect(status).toHaveText('Confirmed', { timeout: 30_000 })
          await page.getByTestId('nav-orders').click()
          for (const order of [unchecked, await id.innerText()]) {
            const row = page.getByTestId(`order-row-${order}`)
            await expect(row.getByTestId('status-badge-confirmed')).toBeVisible()
          }
        },
      },
      firstOptionKey: 'confirm',
      answers: [{ kind: 'select', option: 'confirm' }],
    })
  } finally {
    await agent.close()
  }
})
