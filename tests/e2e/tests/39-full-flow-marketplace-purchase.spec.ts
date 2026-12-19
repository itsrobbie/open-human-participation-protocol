import { expect, test, type Locator } from '@playwright/test'
import { MarketplacePage } from '../pages/marketplace'
import { PortalPage } from '../pages/portal'
import { PortalAttester } from '../pages/portal-attester'
import { runWholeCaseWithPortalAttester } from '../fixtures/whole-case-scenario'

const APP_ID = 'marketplace.demo.test'
const PENDING_CARD = 'ohpp.pending.card.'
const SAVED_RULE = 'ohpp.pending.choice.rule.'

async function idFromTestId(locator: Locator, prefix: string): Promise<string> {
  await expect(locator).toBeVisible({ timeout: 15_000 })
  const testId = await locator.getAttribute('data-testid')
  if (!testId?.startsWith(prefix)) throw new Error(`Expected a test ID starting with ${prefix}`)
  return testId.slice(prefix.length)
}

// Run after the Marketplace auth and page specs, which rely on an unlinked account.
test('Marketplace owner can answer, delegate and automate on one registration', async ({
  browser,
  context,
}) => {
  test.setTimeout(240_000)

  const requesterPage = await context.newPage()
  const portalPage = await context.newPage()
  const marketplace = new MarketplacePage(requesterPage)
  const owner = new PortalPage(portalPage)

  await runWholeCaseWithPortalAttester(portalPage, {
    requester: marketplace,
    firstOptionKey: 'confirm',
    answers: [{ kind: 'select', option: 'confirm' }],
  })

  // Earlier specs can leave other apps' pending requests on the shared account.
  const ownerPurchase = portalPage.locator(`[data-testid^="${PENDING_CARD}"]`).filter({
    has: portalPage.getByTestId(`ohpp.pending.sender.${APP_ID}`),
  })

  const { requestId, ruleId } = await test.step('Save Confirm as a rule for future equivalent purchases', async () => {
    await marketplace.initiateAction()
    await owner.goto('/pending')
    const requestId = await idFromTestId(ownerPurchase, PENDING_CARD)

    const choice = (control: string) => ownerPurchase.getByTestId(
      `ohpp.pending.choice.${control}.${requestId}`,
    )
    await expect(choice('open')).toBeVisible({ timeout: 15_000 })
    await choice('open').click()
    await choice('mode').selectOption('automatic')
    await choice('option').selectOption('confirm')
    await choice('acknowledge').check()
    await choice('save').click()

    const savedRule = owner.testid('ohpp.pending.choices')
      .locator(`[data-testid^="${SAVED_RULE}"]`).filter({ hasText: APP_ID })
    const ruleId = await idFromTestId(savedRule, SAVED_RULE)
    await expect(savedRule.getByTestId(`ohpp.pending.choice.status.${ruleId}`)).toHaveText('Enabled')
    return { requestId, ruleId }
  })

  await test.step('Delegate that same pending purchase to another Resolver account', async () => {
    const delegateContext = await browser.newContext()
    try {
      const delegatePage = await delegateContext.newPage()
      const delegate = new PortalPage(delegatePage)
      await delegate.registerNewUser()
      await delegate.goto('/devices')
      await delegate.clickTestId('ohpp.devices.enable-web-approvals')
      await expect(delegate.testid('ohpp.devices.registered-toast')).toBeVisible()
      await delegate.goto('/pending')
      await delegate.clickTestId('ohpp.pending.own-id.open')
      const delegateId = await delegate.waitFor('ohpp.pending.own-id.value')

      const card = owner.testid(`${PENDING_CARD}${requestId}`)
      const assignment = (control: string) => card.getByTestId(
        `ohpp.pending.delegate.${control}.${requestId}`,
      )
      await assignment('open').click()
      await assignment('input').fill((await delegateId.innerText()).trim())
      await assignment('review').click()
      await assignment('confirm').click()
      await expect(card.getByTestId(`ohpp.pending.assigned.${requestId}`)).toBeVisible()

      await expect(delegate.testid(`ohpp.pending.delegated-to-me.${requestId}`))
        .toBeVisible({ timeout: 15_000 })
      await new PortalAttester(delegatePage).answerCard(requestId, { kind: 'select', option: 'confirm' })
      await marketplace.assertDoneState()
    } finally {
      await delegateContext.close()
    }
  })

  await test.step('Confirm the next equivalent purchase automatically and show both methods in History', async () => {
    await marketplace.buyStandardProduct()
    await marketplace.assertDoneState()

    await owner.goto('/history')
    await owner.fillTestId('ohpp.history.search', APP_ID)
    await expect(portalPage.getByText('Direct (browser)', { exact: true })).toBeVisible()
    await expect(owner.testid(`ohpp.history.method.${requestId}`)).toHaveText('Delegated')
    await expect(portalPage.getByText('Automatic rule', { exact: true })).toBeVisible()
  })

  await test.step('Disable the rule and cancel a newly pending purchase', async () => {
    await owner.goto('/pending')
    const rule = owner.testid(`${SAVED_RULE}${ruleId}`)
    await rule.getByTestId(`ohpp.pending.choice.toggle.${ruleId}`).click()
    await expect(rule.getByTestId(`ohpp.pending.choice.status.${ruleId}`)).toHaveText('Disabled')

    await expect(owner.testid(`${PENDING_CARD}${requestId}`)).toBeHidden()
    await marketplace.initiateAction()
    const newRequestId = await idFromTestId(ownerPurchase, PENDING_CARD)
    await new PortalAttester(portalPage).answerCard(newRequestId, { kind: 'select', option: 'cancel' })
    await marketplace.assertCancelledState()
  })

  await portalPage.close()
  await requesterPage.close()
})
