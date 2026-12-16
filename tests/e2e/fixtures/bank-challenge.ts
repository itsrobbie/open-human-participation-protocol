import { expect, test as base } from '@playwright/test'
import { BankUiPage } from '../pages/bank-ui'
import { PortalPage } from '../pages/portal'

/** Portal registration and replay need an unused challenge, even after spec 02. */
export const test = base.extend<{ challengeUri: string }>({
  challengeUri: async ({ page, context }, use) => {
    const bankPage = await context.newPage()
    const bank = new BankUiPage(bankPage)
    await bank.gotoAndWaitLoaded()
    if (await bank.connectedBadge().isVisible()) {
      // The transfer account can still have pending requests. Switching Bank
      // accounts alone would rotate the same Resolver user's Bank registration.
      await bank.selectActiveAccount('demo-current')
      await expect(bankPage.getByTestId('ohpp.bank.disconnected-notice')).toBeVisible()
      const portal = new PortalPage(page)
      await portal.logout()
      await portal.registerNewUser()
      await portal.assertOnDashboard()
    }

    await use(await bank.generateChallenge())

    // Release only the link created by this test. The Bank polls the callback
    // on Settings, so keep the selected account and wait for its badge.
    await expect(bank.connectedBadge()).toBeVisible({ timeout: 15_000 })
    await bankPage.getByTestId('disconnect-ohpp').click()
    await expect(bankPage.getByTestId('ohpp.bank.disconnected-notice')).toBeVisible()
    await bankPage.close()
  },
})
