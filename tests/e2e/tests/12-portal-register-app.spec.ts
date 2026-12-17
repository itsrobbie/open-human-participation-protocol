import { expect } from '@playwright/test'
import { PortalPage } from '../pages/portal'
import { test } from '../fixtures/bank-challenge'

/**
 * Portal Connect-App full user journey — converted to page objects (Phase 4.1).
 */
test.describe('Portal — Connect App (full user journey)', () => {
  test.beforeEach(async ({ page }) => {
    const portal = new PortalPage(page)
    await portal.login()
    await portal.assertOnDashboard()
  })

  test('connect app page shows the form', async ({ page }) => {
    const portal = new PortalPage(page)
    await portal.gotoNav('/register-app')
    await portal.assertHeading('registerapp')
    await expect(portal.testid('ohpp.registerapp.uri')).toBeVisible()
    await expect(portal.testid('ohpp.registerapp.connect')).toBeVisible()
  })

  test('connect app button disabled without input', async ({ page }) => {
    const portal = new PortalPage(page)
    await portal.gotoNav('/register-app')
    await portal.assertConnectDisabled()
  })

  test('invalid URI shows error', async ({ page }) => {
    const portal = new PortalPage(page)
    await portal.gotoNav('/register-app')
    await portal.connectAppExpectingError('not-a-valid-uri')
  })

  test('end-to-end: generate link in bank, paste in portal, connect app', async ({ page, challengeUri }) => {
    expect(challengeUri).toContain('ohpp://register?challenge=')

    const portal = new PortalPage(page)
    await portal.connectAppExpectingSuccess(challengeUri)
  })
})
