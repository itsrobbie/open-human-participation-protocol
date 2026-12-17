import { expect, type Page } from '@playwright/test'
import { BankUiPage } from './bank-ui'
import type { RequesterDriver } from '../fixtures/whole-case-scenario'

/**
 * BankPage — the Bank requester driver (a RequesterDriver for WholeCaseScenario).
 *
 * Wraps the Bank SPA's existing stable testids/ids (nav-settings, nav-payments,
 * generate-challenge/challenge-uri, transfer-payee, transfer-amount, transfer-reference,
 * review-transfer, confirm-transfer, #transfer-result, ohpp.bank.connected-badge). These are
 * the pre-existing bare-named identifiers accepted by the contract — stable, not
 * text/order. No sleeps; waits on the keyed elements.
 */
export class BankPage implements RequesterDriver {
  readonly name = 'Bank'
  readonly historyMatch = 'bank'

  private readonly ui: BankUiPage

  constructor(
    private readonly page: Page,
    private readonly reference = 'whole-case transfer',
  ) {
    this.ui = new BankUiPage(page)
  }

  async isAlreadyConnected(): Promise<boolean> {
    await this.ui.gotoAndWaitLoaded()
    if (!(await this.ui.connectedBadge().isVisible())) return false
    await expect(this.ui.connectedBadge()).toContainText('OHPP Connected')
    return true
  }

  async generateChallengeUri(): Promise<string> {
    return this.ui.generateChallenge()
  }

  async confirmConnected(): Promise<void> {
    await this.ui.assertOhppConnected()
    await expect(this.ui.connectedBadge()).toContainText('OHPP Connected')
  }

  async initiateAction(): Promise<void> {
    await this.page.getByTestId('nav-payments').click()
    await this.page.getByTestId('transfer-payee').selectOption({ index: 0 })
    await this.page.getByTestId('transfer-amount').fill('50.00')
    await this.page.getByTestId('transfer-reference').fill(this.reference)
    await this.page.getByTestId('review-transfer').click()
    await this.page.getByTestId('confirm-transfer').click()
    const result = this.page.locator('#transfer-result')
    await expect(result).toBeVisible({ timeout: 15_000 })
    await expect(result).toContainText('Waiting for approval', { timeout: 15_000 })
  }

  async assertDoneState(): Promise<void> {
    const result = this.page.locator('#transfer-result')
    await expect(result).toContainText('approved and completed', { timeout: 30_000 })
  }
}
