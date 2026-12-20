import { type Page } from '@playwright/test'
import { BasePage } from './base'
import { PORTAL_URL } from '../test-urls'

/**
 * Portal LIFECYCLE page object (production-lifecycle plan, Phase 1.3). The
 * existing PortalPage covers sign-up, login, enableWebApprovals (revoke-all + register a
 * browser device), and connectApp (the web-attester path). This one covers the
 * Portal's settings, history/audit navigation and device-management reads.
 *
 * All OHPP-surface lookups are by data-testid (P1); deterministic waits via the
 * BasePage helpers (P2). Grounded in testids verified present 2026-10-25:
 *   devices:  ohpp.devices.heading/-enable-web-approvals, ohpp.devices.revoke.<id>
 *   history:  ohpp.history.heading/-search/-status-filter/-next-page/-prev-page/
 *             -page-indicator/-clear-filters
 *   settings: ohpp.settings.heading/-token/-save/-saved/-resolver-info
 *
 * KNOWN GAP (addressed in Phase 4.4): the history page has no per-row or
 * attestation-detail testid yet (ohpp.history.row.<requestId> +
 * ohpp.history.attestation.<requestId>); the cross-surface audit assertion adds
 * those keys when 4.4 builds that flow.
 */
export class PortalLifecyclePage extends BasePage {
  constructor(page: Page) {
    super(page, PORTAL_URL)
  }

  // --- History / audit --------------------------------------------------------

  async gotoHistory(): Promise<void> {
    await this.goto('/history')
    await this.waitFor('ohpp.history.heading')
  }

  async filterHistory(status: string): Promise<void> {
    await this.gotoHistory()
    await this.testid('ohpp.history.status-filter')
      .selectOption(status)
      .catch(async () => {
        await this.clickTestId(`ohpp.history.filter-${status}`)
      })
  }

  // --- Settings ---------------------------------------------------------------

  async gotoSettings(): Promise<void> {
    await this.goto('/settings')
    await this.waitFor('ohpp.settings.heading')
  }

  async readResolverInfo(): Promise<string> {
    await this.gotoSettings()
    return (await this.testid('ohpp.settings.resolver-info').textContent()) ?? ''
  }

  // --- Device management (reads; PortalPage owns enable/revoke mutation) ------

  async gotoDevices(): Promise<void> {
    await this.goto('/devices')
    await this.waitFor('ohpp.devices.heading')
  }

  async activeDeviceCount(): Promise<number> {
    await this.gotoDevices()
    return this.page
      .locator('[data-testid^="ohpp.devices.revoke."]:not([disabled])')
      .count()
  }
}
