import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi, type Mock } from 'vitest'
import { ToastProvider } from '../components/Toast'
import { client } from '../api/client'
import type { components } from '../api/schema'
import { Pending } from './Pending'

vi.mock('../auth/token', () => ({ ensureFreshToken: vi.fn().mockResolvedValue('access-token') }))

const OWN_ID = '11111111-1111-1111-1111-111111111111'
const DELEGATE_ID = '22222222-2222-2222-2222-222222222222'

const requests = [
  {
    id: 'select-request',
    appId: 'bank.test',
    actionSummary: 'Choose one',
    description: 'Select one app option',
    rationale: null,
    type: 'select',
    options: [{ key: 'custom-key', label: 'Custom option' }],
    placeholder: null,
    masked: false,
    keyboard: null,
    expiresAt: null,
    createdAt: '2026-08-01T08:00:00Z',
  },
  {
    id: 'multi-request',
    appId: 'insurance.test',
    actionSummary: 'Choose several',
    description: null,
    rationale: null,
    type: 'multiselect',
    options: [
      { key: 'alpha', label: 'Alpha' },
      { key: 'beta', label: 'Beta' },
    ],
    placeholder: null,
    masked: false,
    keyboard: null,
    expiresAt: null,
    createdAt: '2026-08-01T08:00:00Z',
  },
]

function selectRequest(overrides: Record<string, unknown> = {}) {
  return {
    id: 'select-request',
    appId: 'bank.test',
    actionSummary: 'Choose one',
    description: 'Select one app option',
    rationale: null,
    type: 'select',
    options: [{ key: 'custom-key', label: 'Custom option' }],
    placeholder: null,
    masked: false,
    keyboard: null,
    expiresAt: null,
    createdAt: '2026-08-01T08:00:00Z',
    ...overrides,
  }
}

function stubFetch(getPending: () => unknown[], enabled = true) {
  const submitted: unknown[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input)
    if (url.endsWith('/status')) return new Response(JSON.stringify({ enabled, reason: null }))
    if (url.endsWith('/pending')) return new Response(JSON.stringify(getPending()))
    if (url.includes('/resolve')) {
      submitted.push(JSON.parse(String(init?.body)))
      return new Response(null, { status: 200 })
    }
    return new Response(null, { status: 404 })
  }))
  return submitted
}

interface PostInit {
  params?: { path: { requestId: string } }
  body?: { delegateUserId: string } | components['schemas']['CreateRuleRequest']
}

type PostResult = { data?: unknown; error?: unknown; response: Response }

function stubPost(
  impl: (path: string, init: PostInit | undefined) => Promise<PostResult>,
) {
  const spy = vi.spyOn(client, 'POST') as unknown as Mock<
    (path: string, init?: PostInit) => Promise<PostResult>
  >
  spy.mockImplementation(async (path, init) => {
    if (path === '/api/users/me') {
      return { data: { id: OWN_ID }, error: undefined, response: new Response(null, { status: 200 }) }
    }
    return impl(path, init)
  })
  return spy
}

function stubPostOk(onDelegate: () => void) {
  return stubPost(async () => {
    onDelegate()
    return { data: undefined, error: undefined, response: new Response(null, { status: 204 }) }
  })
}

function renderPending() {
  const clientQ = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={clientQ}>
      <ToastProvider><Pending /></ToastProvider>
    </QueryClientProvider>,
  )
}

function stubRules(getRules: () => components['schemas']['RuleResponse'][] = () => []) {
  return vi.spyOn(client, 'GET').mockImplementation(async () => ({
    data: getRules(),
    response: new Response(null, { status: 200 }),
  }))
}

describe('Pending protocol controls', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
    stubRules()
  })

  it('Pending_SelectAndMultiselect_RenderAppOptionsAndSubmitTypedAnswers', async () => {
    const submitted = stubFetch(() => requests)
    stubPostOk(() => {})
    const user = userEvent.setup()
    renderPending()

    await user.click(await screen.findByRole('button', { name: 'Custom option' }))
    await waitFor(() => expect(submitted).toContainEqual({ selectedOption: 'custom-key' }))

    await user.click(screen.getByRole('checkbox', { name: 'Alpha' }))
    await user.click(screen.getByRole('checkbox', { name: 'Beta' }))
    await user.click(screen.getByRole('button', { name: 'Submit' }))

    await waitFor(() => expect(submitted).toContainEqual({ selectedOptions: ['alpha', 'beta'] }))
  })

  it('Pending_OwnerCanAssignDelegate_ByResolverUserId_AfterConfirmation', async () => {
    let pending: unknown[] = [selectRequest()]
    stubFetch(() => pending)
    const post = stubPostOk(() => {
      pending = [selectRequest({ delegatedTo: DELEGATE_ID })]
    })
    const user = userEvent.setup()
    renderPending()

    await user.click(await screen.findByTestId('ohpp.pending.delegate.open.select-request'))
    await user.type(screen.getByLabelText("Delegate's Resolver user ID"), DELEGATE_ID)
    await user.click(screen.getByRole('button', { name: 'Review assignment' }))

    const confirmText = await screen.findByText(/Assign this request to Resolver user/)
    expect(confirmText).toHaveTextContent(DELEGATE_ID)
    expect((await screen.findAllByText(/can submit one answer/)).length).toBeGreaterThan(0)
    expect(screen.getByText(/no longer be able to answer/)).toBeVisible()

    await user.click(screen.getByRole('button', { name: 'Confirm assignment' }))

    await waitFor(() =>
      expect(post).toHaveBeenCalledWith('/api/web-approvals/{requestId}/delegate', {
        params: { path: { requestId: 'select-request' } },
        body: { delegateUserId: DELEGATE_ID },
      }),
    )

    const assigned = await screen.findByTestId('ohpp.pending.assigned.select-request')
    expect(assigned).toHaveTextContent(DELEGATE_ID)
    expect(assigned).toHaveTextContent(/Waiting for their answer/)
    expect(screen.queryByRole('button', { name: 'Custom option' })).toBeNull()
  })

  it('Pending_AssignDelegate_RejectsInvalidUuidAndSelfAssignment', async () => {
    stubFetch(() => [selectRequest()])
    const post = stubPostOk(() => {})
    const user = userEvent.setup()
    renderPending()

    await user.click(await screen.findByTestId('ohpp.pending.delegate.open.select-request'))
    const input = screen.getByLabelText("Delegate's Resolver user ID")

    await user.type(input, 'not-a-uuid')
    await user.click(screen.getByRole('button', { name: 'Review assignment' }))
    expect(await screen.findByText(/valid Resolver user ID/)).toBeVisible()

    await user.clear(input)
    await user.type(input, OWN_ID)
    await user.click(screen.getByRole('button', { name: 'Review assignment' }))
    expect(await screen.findByText(/cannot assign this request to yourself/)).toBeVisible()

    const delegateCalls = post.mock.calls.filter(([path]) => String(path).includes('delegate'))
    expect(delegateCalls).toHaveLength(0)
    expect(screen.queryByRole('button', { name: 'Confirm assignment' })).toBeNull()
  })

  it('Pending_AssignDelegateFailure_KeepsFormAndShowsError', async () => {
    stubFetch(() => [selectRequest()])
    stubPost(async () => ({
      data: undefined,
      error: { error: 'unknown user' },
      response: new Response(null, { status: 400 }),
    }))
    const user = userEvent.setup()
    renderPending()

    await user.click(await screen.findByTestId('ohpp.pending.delegate.open.select-request'))
    await user.type(screen.getByLabelText("Delegate's Resolver user ID"), DELEGATE_ID)
    await user.click(screen.getByRole('button', { name: 'Review assignment' }))
    await user.click(await screen.findByRole('button', { name: 'Confirm assignment' }))

    expect(await screen.findByText(/Could not assign this delegate/)).toBeVisible()
    expect(screen.getByRole('button', { name: 'Confirm assignment' })).toBeVisible()
  })

  it('Pending_IncomingDelegatedRequest_ShowsBadgeNoChainingAndDelegateCanAnswer', async () => {
    const submitted = stubFetch(() => [selectRequest({ delegatedTo: OWN_ID, delegatedToMe: true })])
    stubPostOk(() => {})
    const user = userEvent.setup()
    renderPending()

    const badge = await screen.findByTestId('ohpp.pending.delegated-to-me.select-request')
    expect(badge).toHaveTextContent(/Delegated to you/)
    expect(screen.queryByTestId('ohpp.pending.delegate.open.select-request')).toBeNull()

    await user.click(screen.getByRole('button', { name: 'Custom option' }))
    await waitFor(() => expect(submitted).toContainEqual({ selectedOption: 'custom-key' }))
  })

  it('Pending_OwnerAssignedRequest_ShowsAssignedStateAndNoAnswerControls', async () => {
    stubFetch(() => [selectRequest({ delegatedTo: DELEGATE_ID })])
    stubPostOk(() => {})
    renderPending()

    const assigned = await screen.findByTestId('ohpp.pending.assigned.select-request')
    expect(assigned).toHaveTextContent(DELEGATE_ID)
    expect(assigned).toHaveTextContent(/no longer answer/)
    expect(screen.queryByRole('button', { name: 'Custom option' })).toBeNull()
    expect(screen.queryByTestId('ohpp.pending.delegate.open.select-request')).toBeNull()
  })

  it('Pending_OwnerCanSeeAndCopyOwnResolverUserId', async () => {
    stubFetch(() => [selectRequest()])
    stubPostOk(() => {})
    const user = userEvent.setup()
    renderPending()

    const value = await screen.findByTestId('ohpp.pending.own-id.value')
    expect(value).toHaveTextContent(OWN_ID)

    // user-event replaces navigator.clipboard during setup, so stub it after render.
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })

    await user.click(screen.getByTestId('ohpp.pending.own-id.copy'))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(OWN_ID))
    expect(screen.getByTestId('ohpp.pending.own-id.copy')).toHaveTextContent(/Copied/)
  })
})

describe('Pending saved choices', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  const scope = {
    appId: 'bank.test',
    conditions: [{ field: 'category', operator: 'equals', value: 'Transfers' }],
  }

  it.each([
    ['automatic', 'none', true, 'custom-key'],
    ['requiredDevice', 'requiredDevice', false, null],
  ] as const)('saves an acknowledged %s choice for the exact scope', async (mode, authLevel, autoRespondEnabled, autoRespondOption) => {
    const submitted = stubFetch(() => [selectRequest({
      category: 'Transfers',
      options: [
        { key: 'x'.repeat(256), label: 'Another option' },
        { key: 'custom-key', label: 'Custom option' },
        { key: 'other', label: 'Other', freeText: true },
      ],
    })])
    let saved: components['schemas']['RuleResponse'][] = []
    stubRules(() => saved)
    const post = stubPost(async (_path, init) => {
      saved = [{ ...init?.body, id: 'new-rule', enabled: true }]
      return { data: saved[0], response: new Response(null, { status: 201 }) }
    })
    const user = userEvent.setup()
    renderPending()

    await user.click(await screen.findByTestId('ohpp.pending.choice.open.select-request'))
    const form = within(screen.getByTestId('ohpp.pending.choice.form.select-request'))
    expect(form.getByText('bank.test')).toBeVisible()
    expect(form.getByText('Transfers')).toBeVisible()
    const save = form.getByRole('button', { name: 'Save choice' })
    expect(save).toBeDisabled()

    await user.selectOptions(form.getByLabelText('For future requests'), mode)
    if (autoRespondOption) {
      const answer = form.getByLabelText('Answer option')
      expect(within(answer).queryByRole('option', { name: 'Other' })).toBeNull()
      await user.selectOptions(answer, 'x'.repeat(256))
      expect(form.getByRole('alert')).toHaveTextContent('too long')
      expect(form.getByRole('checkbox')).toBeDisabled()
      await user.selectOptions(answer, autoRespondOption)
      expect(form.getByText('custom-key')).toBeVisible()
      expect(form.getByText(/even if the wording or details change/)).toBeVisible()
    } else {
      expect(form.getByText(/Without an enrolled device/)).toBeVisible()
    }
    expect(save).toBeDisabled()
    await user.click(form.getByRole('checkbox'))
    await user.click(save)

    await waitFor(() => expect(post).toHaveBeenCalledWith('/api/rules', {
      headers: { 'Idempotency-Key': 'select-request' },
      body: expect.objectContaining({
        ...scope, authLevel, autoRespondEnabled, autoRespondOption, autoRespondValue: null, enabled: true,
        name: autoRespondEnabled ? 'Auto-answer custom-key for bank.test / Transfers' : 'Require enrolled device',
      }),
    }))
    expect(await screen.findByTestId('ohpp.pending.choice.rule.new-rule')).toBeVisible()
    expect(submitted).toHaveLength(0)
  })

  it('keeps protected requests read-only and limits seeding to eligible owner selects', async () => {
    stubFetch(() => [
      selectRequest({ id: 'protected', category: 'Transfers', requiresDevice: true }),
      selectRequest({ id: 'incoming', category: 'Transfers', delegatedToMe: true }),
      selectRequest({ id: 'assigned', category: 'Transfers', delegatedTo: DELEGATE_ID }),
      selectRequest({ id: 'multi', category: 'Transfers', type: 'multiselect' }),
      selectRequest({ id: 'uncategorised' }),
    ])
    stubPostOk(() => {})
    stubRules()
    renderPending()

    const notice = await screen.findByTestId('ohpp.pending.requires-device.protected')
    expect(notice).toHaveTextContent(/requires your enrolled device/i)
    const card = within(screen.getByTestId('ohpp.pending.card.protected'))
    expect(card.queryByRole('button')).toBeNull()
    expect(screen.queryAllByTestId(/^ohpp\.pending\.choice\.open\./)).toHaveLength(0)
  })

  it('manages scoped choices with web approvals disabled and preserves other rules', async () => {
    stubFetch(() => [], false)
    const choice = {
      ...scope,
      id: 'exact',
      conditions: [{ id: 'condition-id', ...scope.conditions[0] }],
      name: 'My saved choice',
      enabled: true,
      authLevel: 'requiredDevice',
      autoRespondEnabled: false,
      autoRespondOption: null,
      autoRespondValue: null,
    }
    const unrelated = { ...choice, id: 'unrelated', authLevel: 'biometric' }
    let rules = [choice, unrelated]
    stubRules(() => rules)
    const put = vi.spyOn(client, 'PUT').mockImplementation(async (_path, init) => {
      const updated = { ...choice, enabled: init?.body?.enabled ?? true }
      rules = [updated, unrelated]
      return { data: updated, response: new Response(null, { status: 200 }) }
    })
    const remove = vi.spyOn(client, 'DELETE').mockImplementation(async () => {
      rules = [unrelated]
      return { response: new Response(null, { status: 204 }) }
    })
    const user = userEvent.setup()
    renderPending()

    expect(await screen.findByTestId('ohpp.pending.disabled-notice')).toBeVisible()
    const card = within(await screen.findByTestId('ohpp.pending.choice.rule.exact'))
    expect(card.getByText('bank.test')).toBeVisible()
    expect(card.getByText('Transfers')).toBeVisible()
    expect(screen.queryByTestId('ohpp.pending.choice.rule.unrelated')).toBeNull()
    expect(fetch).not.toHaveBeenCalledWith('/api/web-approvals/pending', expect.anything())
    await user.click(card.getByRole('button', { name: 'Disable' }))

    expect(await card.findByText('Disabled')).toBeVisible()
    const { id, ...fields } = choice
    const savedFields = { ...fields, conditions: scope.conditions }
    expect(put).toHaveBeenNthCalledWith(1, '/api/rules/{id}', {
      params: { path: { id } },
      body: { ...savedFields, enabled: false },
    })
    await user.click(card.getByRole('button', { name: 'Re-enable' }))
    expect(await card.findByText('Enabled')).toBeVisible()
    expect(put).toHaveBeenNthCalledWith(2, '/api/rules/{id}', {
      params: { path: { id } },
      body: savedFields,
    })

    await user.click(card.getByRole('button', { name: 'Remove' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Remove choice' }))
    await waitFor(() => expect(screen.queryByTestId('ohpp.pending.choice.rule.exact')).toBeNull())
    expect(remove).toHaveBeenCalledExactlyOnceWith('/api/rules/{id}', { params: { path: { id } } })
  })

  it('shows saved choices when there are no pending requests', async () => {
    stubFetch(() => [])
    stubPostOk(() => {})
    stubRules(() => [{
      ...scope, id: 'exact', name: 'Auto-answer', authLevel: 'none',
      enabled: true, autoRespondEnabled: true, autoRespondOption: 'custom-key',
    }])
    renderPending()

    expect(await screen.findByTestId('ohpp.pending.empty')).toBeVisible()
    expect(await screen.findByTestId('ohpp.pending.choice.rule.exact')).toHaveTextContent('custom-key')
  })
})
