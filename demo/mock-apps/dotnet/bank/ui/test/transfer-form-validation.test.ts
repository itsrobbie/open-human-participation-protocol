import { renderSVG } from 'uqr'
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest'

const indexHtmlPath = resolve(
  dirname(fileURLToPath(import.meta.url)),
  '../../src/Bank.Presentation/wwwroot/index.html',
)

let fetchMock: Mock<() => Promise<Response>>

function byId<T extends HTMLElement>(id: string): T {
  const el = document.getElementById(id)
  if (!el) throw new Error('#' + id + ' not found - index.html fixture out of sync with app.ts')
  return el as T
}

/** Load the real Bank page + app.ts with no server and no API traffic. */
async function loadBankUi() {
  vi.resetModules()
  vi.stubGlobal('localStorage', { getItem: () => null, setItem: vi.fn(), removeItem: vi.fn() })
  fetchMock = vi.fn(async () =>
    new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } }),
  )
  vi.stubGlobal('fetch', fetchMock)
  // Node's Request needs an absolute URL. Browsers resolve relative paths automatically.
  vi.stubGlobal('Request', class extends Request {
    constructor(input: RequestInfo | URL, init?: RequestInit) {
      super(typeof input === 'string' ? new URL(input, window.location.href) : input, init)
    }
  })

  const html = readFileSync(indexHtmlPath, 'utf8')
  const parsed = new DOMParser().parseFromString(html, 'text/html')
  // The real app is imported below; the page script tag is not served here.
  parsed.querySelectorAll('script').forEach((script) => script.remove())
  document.body.innerHTML = parsed.body.innerHTML

  await import('../src/app')

  // Playwright spec 17 navigated via nav-payments; the shell routes on
  // the hash, so do the same (this also unhides the payments section).
  window.location.hash = '#payments'
  window.dispatchEvent(new Event('hashchange'))

  // loadAccount() normally populates this select from the API; seed one
  // payee directly so the form matches the spec 17 starting state.
  const payeeSelect = byId<HTMLSelectElement>('payee-select')
  const option = document.createElement('option')
  option.value = 'payee-1'
  option.textContent = 'Test Payee'
  payeeSelect.append(option)
  payeeSelect.value = 'payee-1'

  fetchMock.mockClear()
}

function fillAmountAndReference(amount: string, reference: string) {
  byId<HTMLInputElement>('amount').value = amount
  byId<HTMLInputElement>('reference').value = reference
}

function clickSubmit() {
  const button = document.querySelector<HTMLButtonElement>('#transfer-form button[type="submit"]')
  if (!button) throw new Error('#transfer-form submit button not found')
  const form = byId<HTMLFormElement>('transfer-form')
  // requestSubmit runs the same constraint validation as clicking the
  // submit button: invalid controls block the submit event entirely.
  if (typeof form.requestSubmit === 'function') form.requestSubmit(button)
  else button.click()
}

function expectBlocked() {
  // Submit handler never ran: review stays hidden, no result, no request.
  expect(byId('transfer-review').hidden).toBe(true)
  expect(byId('transfer-result').textContent).not.toContain('Transfer completed')
  expect(fetchMock).not.toHaveBeenCalled()
}

beforeEach(loadBankUi)

afterEach(() => {
  vi.unstubAllGlobals()
  document.body.innerHTML = ''
})

describe('Bank - Transfer form validation', () => {
  it.each([
    ['0', 'rangeUnderflow'],
    ['-50', 'rangeUnderflow'],
    ['', 'valueMissing'],
  ] as const)('rejects amount "%s" with %s before review', (value, reason) => {
    fillAmountAndReference(value, 'Invalid amount')
    const amount = byId<HTMLInputElement>('amount')
    expect(amount.validity[reason]).toBe(true)
    expect(amount.checkValidity()).toBe(false)
    clickSubmit()
    expectBlocked()
  })

  it('valid amount passes validation and reaches review (control)', () => {
    fillAmountAndReference('10.00', 'Valid amount control')
    const amount = byId<HTMLInputElement>('amount')
    expect(amount.checkValidity()).toBe(true)
    clickSubmit()
    expect(byId('transfer-review').hidden).toBe(false)
    expect(byId('review-amount').textContent).toContain('10.00')
    expect(fetchMock).not.toHaveBeenCalled()
  })
})

it('shows the current provider, earlier transfer origin and a blocked disconnect', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([{
    status: 'Completed', payeeName: 'Sam', amount: 10, createdAt: '2026-12-01T00:00:00Z',
    resolverUrl: 'https://old.test', verifiedMethod: 'direct',
  }])).mockResolvedValueOnce(Response.json({
    balance: 30, payees: [], ohppRegistration: { resolverUrl: 'https://current.test' },
  }))
  byId('active-account').dispatchEvent(new Event('change'))
  await vi.waitFor(() => expect(byId('ohpp-status').textContent).toContain('https://current.test'))
  expect(document.querySelector('[data-testid="ohpp.bank.connected-badge"]')).not.toBeNull()
  expect(byId('transaction-list').textContent).toContain('https://old.test')
  expect(byId('transaction-list').textContent).toContain('direct')
  expect(byId('ohpp-connect-section').hidden).toBe(true)
  fetchMock.mockResolvedValueOnce(new Response(null, { status: 409 }))
  byId('disconnect-btn').click()
  await vi.waitFor(() => expect(byId('ohpp-result').textContent).toContain('pending'))
  expect(byId('ohpp-disconnect-section').style.display).toBe('block')

  fetchMock.mockResolvedValueOnce(Response.json({ status: 'disconnected' }))
    .mockResolvedValueOnce(Response.json({ balance: 30, payees: [], ohppRegistration: null }))
  byId('disconnect-btn').click()
  await vi.waitFor(() => expect(document.querySelector('[data-testid="ohpp.bank.disconnected-notice"]')).not.toBeNull())
  expect(byId('ohpp-connect-section').hidden).toBe(false)
})

it('shows only the latest private link as a local QR and clears both at expiry', async () => {
  vi.useFakeTimers()
  try {
    const start = Date.now()
    const link = byId<HTMLTextAreaElement>('challenge-uri')
    for (const seconds of [1, 2]) {
      const challengeUri = 'ohpp://register?challenge=ab_C-' + seconds
      const expiresAt = new Date(start + seconds * 1000).toISOString()
      fetchMock.mockResolvedValueOnce(Response.json({ challengeUri, expiresAt }))
      byId('generate-challenge-btn').click()
      await vi.advanceTimersByTimeAsync(0)
      expect(link.value).toBe(challengeUri)
      const qr = byId<HTMLImageElement>('challenge-qr')
      expect(qr.alt).toMatch(/scan/i)
      expect(qr.src).toBe('data:image/svg+xml,' + encodeURIComponent(renderSVG(link.value, { border: 4, ecc: 'M' })))
    }
    await vi.advanceTimersByTimeAsync(1000)
    expect(link.value).toContain('ab_C-2')
    await vi.advanceTimersByTimeAsync(1000)
    expect(link.value).toBe('')
    expect(byId('challenge-qr').hasAttribute('src')).toBe(false)
    expect(byId('challenge-display').style.display).toBe('none')
  } finally {
    vi.useRealTimers()
  }
})
