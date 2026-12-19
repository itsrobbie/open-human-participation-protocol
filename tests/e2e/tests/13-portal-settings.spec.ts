import { test, expect } from '@playwright/test'
import { PortalPage } from '../pages/portal'

// Component tests own recovery copy and the absence of token controls.
test('Account shows the current provider and signs out of the running app', async ({ page }) => {
  const portal = new PortalPage(page)
  await portal.login()
  await portal.gotoNav('/settings')
  await expect(portal.testid('ohpp.settings.resolver-info')).toContainText(new URL(page.url()).host)
  await portal.testid('ohpp.settings.logout').click()
  await expect(portal.testid('ohpp.login.email')).toBeVisible()
})
