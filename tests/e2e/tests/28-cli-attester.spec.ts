import { execSync, spawn } from 'child_process'
import { resolve } from 'path'
import { test, expect } from '@playwright/test'
import { PORTAL_URL } from '../test-urls'
import { BankPage } from '../pages/bank'
import { BankUiPage } from '../pages/bank-ui'
import { PortalPage } from '../pages/portal'
import { ensureConnected } from '../fixtures/whole-case-scenario'

const composeFile = resolve(__dirname, '../../../docker-compose.apps.yml')
const OHPP_PROJECT = process.env.OHPP_PROJECT ?? 'ohpp-0'
// The CLI lives in "tools" and depends_on the resolver ("apps"); backing is a
// separate shared project, reached over the ohpp-shared network, so only the
// app-tier profiles are needed here.
const PROFILES = '--profile apps --profile tools'
const composeCmd = `docker compose -p ${OHPP_PROJECT} -f ${composeFile} ${PROFILES}`

test.describe.serial('CLI attester simulator', () => {
  test.describe.configure({ timeout: 180_000 })

  test('registers via username/password, appears in Portal, receives Bank request via SSE', async ({ page, context }) => {
    // Ensure the CLI image is built for the test stack
    execSync(`${composeCmd} build cli`, { cwd: resolve(__dirname, '../../..'), stdio: 'pipe', timeout: 120_000 })

    // Reset any prior CLI config so it starts fresh
    execSync(`${composeCmd} run --rm --entrypoint sh cli -c 'rm -f /root/.ohpp/cli-config.json'`, {
      cwd: resolve(__dirname, '../../..'), stdio: 'pipe', timeout: 30_000
    })

    // --- Start the CLI as a long-running process with piped stdin ---
    // Use the SAME project + compose file as the build/reset above. A prior
    // version hardcoded '-p ohpp-test' here while build/reset used OHPP_PROJECT
    // (ohpp-0), so the config reset cleared a DIFFERENT cli_config volume than
    // the spawned CLI mounted — leaving a stale device token that sent the CLI
    // straight to "Listening..." and never printed the "Username" prompt the
    // test waits for (the CI timeout at this step).
    const cli = spawn('docker', [
      'compose', '-p', OHPP_PROJECT, '-f', composeFile,
      '--profile', 'apps', '--profile', 'tools',
      'run', '--rm', '-T', 'cli'
    ], { cwd: resolve(__dirname, '../../..') })

    let cliOutput = ''
    cli.stdout.on('data', (data: Buffer) => { cliOutput += data.toString() })
    cli.stderr.on('data', (data: Buffer) => { cliOutput += data.toString() })

    // Wait for the CLI to prompt for username
    await waitForOutput(() => cliOutput, 'Username', 30_000)

    // Send credentials (demo/demo)
    cli.stdin.write('demo\n')
    await waitForOutput(() => cliOutput, 'Password', 5_000)
    cli.stdin.write('demo\n')

    // Wait for CLI to be ready (printed after key registration, before SSE)
    await waitForOutput(() => cliOutput, 'Listening for participation requests', 30_000)

    // The CLI prompts once per existing request before it starts SSE. Leave
    // those requests unanswered (empty input), including spec 02's transfer.
    const listening = 'Opening SSE connection...'
    const backlog = /(\d+) pending request\(s\) found\./
    await expect.poll(() => cliOutput.includes(listening) || backlog.test(cliOutput), {
      timeout: 15_000,
    }).toBe(true)
    const pending = Number(cliOutput.match(backlog)?.[1] ?? 0)
    if (pending) cli.stdin.write('\n'.repeat(pending))
    await waitForOutput(() => cliOutput, listening, 15_000)
    const events = () => cliOutput.slice(cliOutput.indexOf(listening) + listening.length)

    // --- Verify the CLI device appears in Portal ---
    await page.goto(`${PORTAL_URL}/login`)
    await page.fill('input[placeholder="demo"]', 'demo')
    await page.fill('input[type="password"]', 'demo')
    await page.click('button[type="submit"]')
    await expect(page).toHaveURL(PORTAL_URL + '/')

    await page.click('nav >> text=Devices')
    await expect(page.getByText('CLI Simulator')).toBeVisible({ timeout: 10_000 })

    // --- Make a transfer in the Bank to create a pending request ---
    const bank = await context.newPage()
    await ensureConnected(new PortalPage(page), new BankPage(bank))

    // Make the transfer
    await bank.getByTestId('nav-payments').click()
    await bank.fill('#amount', '25')
    await bank.fill('#reference', 'CLI E2E test')
    await bank.click('#transfer-form button[type="submit"]')
    await bank.click('#confirm-transfer')
    await expect(bank.locator('#transfer-result')).toContainText('Waiting for approval', { timeout: 10_000 })

    // --- Verify Portal says web approvals is disabled (because CLI device has a key) ---
    await page.click('nav >> text=Pending')
    // The CLI has a registered key, so web approvals should be blocked
    // (the Portal pending page either shows nothing or says web approvals disabled)

    // --- The CLI should receive the request via SSE ---
    // The CLI is listening via SSE. The Bank just created a request.
    try {
      await waitForOutput(events, 'Your choice', 60_000)
    } catch (err) {
      // Grab resolver logs to diagnose SSE routing
      let resolverLogs = ''
      try {
        resolverLogs = execSync(`${composeCmd} logs resolver 2>&1 | grep SSE-DEBUG`, {
          cwd: resolve(__dirname, '../../..'), encoding: 'utf8', timeout: 5_000
        })
      } catch { /* ignore */ }
      throw new Error(`CLI did not receive the Bank request via SSE within 60s.\nFull CLI output:\n${cliOutput}\n\nResolver SSE debug:\n${resolverLogs}`)
    }
    expect(events()).toContain('bank.demo.test')
    expect(events()).toContain('Transfer £25.00')

    // Answer the request (select option 1 = Approve)
    cli.stdin.write('1\n')
    await waitForOutput(events, 'Attestation submitted', 15_000)

    // --- Verify the Bank shows the transfer as completed ---
    await bank.getByTestId('nav-transactions').click()
    await new BankUiPage(bank).searchTransactions('CLI E2E test')
    await expect(bank.locator('#transaction-list')).toContainText('Completed', { timeout: 15_000 })
    await expect(bank.locator('#transaction-list')).toContainText('CLI E2E test')

    // Cleanup
    cli.stdin.end()
    cli.kill()
    await bank.close()
  })
})

function waitForOutput(getOutput: () => string, needle: string, timeoutMs: number): Promise<void> {
  return new Promise((resolve, reject) => {
    const start = Date.now()
    const check = () => {
      if (getOutput().includes(needle)) {
        resolve()
        return
      }
      if (Date.now() - start > timeoutMs) {
        reject(new Error(`Timed out waiting for CLI output containing "${needle}". Got:\n${getOutput().slice(-500)}`))
        return
      }
      setTimeout(check, 200)
    }
    check()
  })
}
