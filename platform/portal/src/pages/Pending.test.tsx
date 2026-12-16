import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi, type Mock } from 'vitest'
import { ToastProvider } from '../components/Toast'
import { client } from '../api/client'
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

function stubFetch(getPending: () => unknown[]) {
  const submitted: unknown[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input)
    if (url.endsWith('/status')) return new Response(JSON.stringify({ enabled: true, reason: null }))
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
  body?: { delegateUserId: string }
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

describe('Pending protocol controls', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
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
