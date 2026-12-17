import { expect, type Page } from '@playwright/test'
import { MARKETPLACE_URL } from '../test-urls'
import type { RequesterDriver } from '../fixtures/whole-case-scenario'

/**
 * MarketplacePage — the Marketplace (NeonMarket) requester driver for
 * WholeCaseScenario.
 *
 * Drives the STANDARD (non-high-value) purchase, which raises a SINGLE `select`
 * participation request with one option `confirm` ("Confirm Purchase");
 * answering `confirm` transitions the purchase pending_confirmation -> confirmed.
 * This is the portal-web-attester-drivable path. (A >= £100 product raises a
 * `signature` request, and bundle/delivery/total flows raise multiselect/
 * datetime/number — those are separate request-type coverage, not this
 * single-confirm whole-case.)
 *
 * The product `cotton-tshirt` is £24.99 (< the £100 HIGH_VALUE_THRESHOLD) and is
 * stocked, so buying it while OHPP-connected raises exactly one `confirm` select.
 *
 * Marketplace signs in via a Keycloak redirect (login-button -> #username/
 * #password/#kc-login -> back to the app, hero-section is the authed landing
 * marker). Connect is via the portal "Connect App" paste (the scenario's
 * PortalPage.connectApp handles the portal side); the challenge is read from the
 * Settings page. The OHPP connection persists in the once-reset shared DB, so
 * isAlreadyConnected reports the live state and the scenario reuses it rather
 * than disconnect+reconnect (which does not round-trip resolver-side).
 *
 * NOTE the testid names differ from pizza: generate-challenge-button (not
 * connect-ohpp-button) and disconnect-button (not disconnect-ohpp-button).
 */
export class MarketplacePage implements RequesterDriver {
  readonly name = 'Marketplace'
  readonly historyMatch = 'marketplace'

  constructor(private readonly page: Page) {}

  private async signIn(): Promise<void> {
    await this.page.goto(MARKETPLACE_URL)
    // The Keycloak SSO session can already be live by this spec (earlier
    // marketplace specs logged in), so login-button is absent and the authed
    // app shell renders instead — clicking a missing login-button would hang.
    // hero-section is the authed landing marker; if present, the session is live.
    if (await this.page.getByTestId('hero-section').isVisible({ timeout: 3_000 }).catch(() => false)) {
      return
    }
    await this.page.getByTestId('login-button').click()
    await this.page.waitForURL(/realms\/ohpp-marketplace/, { timeout: 15_000 })
    await this.page.fill('#username', 'demo')
    await this.page.fill('#password', 'demo')
    await this.page.click('#kc-login')
    await this.page.waitForURL(
      new RegExp(MARKETPLACE_URL.replace('http://', '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&')),
      { timeout: 15_000 },
    )
    await expect(this.page.getByTestId('hero-section')).toBeVisible({ timeout: 10_000 })
  }

  async isAlreadyConnected(): Promise<boolean> {
    await this.signIn()
    await this.page.getByTestId('nav-settings').click()
    const generate = this.page.getByTestId('generate-challenge-button')
    const disconnect = this.page.getByTestId('disconnect-button')
    await expect(generate.or(disconnect)).toBeVisible({ timeout: 20_000 })
    // Marketplace renders Generate disabled until the provider list arrives.
    await expect(generate.or(disconnect)).toBeEnabled({ timeout: 20_000 })
    return disconnect.isVisible()
  }

  async generateChallengeUri(): Promise<string> {
    await this.page.getByTestId('generate-challenge-button').click()
    const uri = this.page.getByTestId('challenge-uri')
    await expect(uri).toBeVisible({ timeout: 10_000 })
    const value = (await uri.textContent())?.trim() ?? ''
    expect(value).toContain('ohpp://register?challenge=')
    return value
  }

  async confirmConnected(): Promise<void> {
    // Settings polls for the registration callback.
    await expect(this.page.getByTestId('disconnect-button')).toBeVisible({ timeout: 35_000 })
  }

  async initiateAction(): Promise<void> {
    await this.buyStandardProduct()
    await expect(
      this.page.getByTestId('status-badge-pending_confirmation'),
    ).toBeVisible({ timeout: 15_000 })
  }

  async buyStandardProduct(): Promise<void> {
    // A sub-£100 T-shirt purchase raises one select request.
    await this.page.goto(`${MARKETPLACE_URL}/products/cotton-tshirt`)
    const buy = this.page.getByTestId('buy-button')
    await expect(buy).toBeEnabled({ timeout: 10_000 })
    await buy.click()
    await this.page.waitForURL(/\/purchases\//, { timeout: 15_000 })
  }

  async assertCancelledState(): Promise<void> {
    await expect(this.page.getByTestId('status-badge-cancelled')).toBeVisible({ timeout: 30_000 })
  }

  async assertDoneState(): Promise<void> {
    // The purchase DETAIL page auto-polls /api/purchases/{id} every 3s while
    // status === 'pending_confirmation' (react-query refetchInterval), and
    // GET /api/purchases/{id} reconciles the resolved participation outcome
    // server-side. So after the attester answers `confirm`, this page advances
    // to confirmed on its own — just wait for the confirmed badge on the page
    // the buy already landed us on.
    await expect(
      this.page.getByTestId('status-badge-confirmed'),
    ).toBeVisible({ timeout: 30_000 })
  }
}
