import { expect, test } from '@playwright/test'
import { BankUiPage } from '../pages/bank-ui'

// Real account balance and server refusal. See make test-unit-bank-ui for form constraints.
test.describe('Bank — Transfer error handling', () => {
  test.beforeEach(async ({ page }) => {
    const bank = new BankUiPage(page)
    await bank.gotoAndWaitLoaded()
    await bank.gotoNav('payments')
  })

  test('transfer exceeding balance shows insufficient funds', async ({ page }) => {
    const bank = new BankUiPage(page)
    const balance = await bank.balanceAmount()
    await bank.fillTransferForm({ amount: String(balance + 1000), reference: 'Over balance test' })
    await bank.submitTransferForm()
    await bank.confirmTransfer()
    const result = bank.transferResult()
    await expect(result).toBeVisible({ timeout: 10_000 })
    await expect(result).not.toContainText('Processing...', { timeout: 10_000 })
    expect((await result.textContent())?.toLowerCase()).toContain('insufficient')
  })
})
