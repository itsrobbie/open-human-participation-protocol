import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { api, type HistoryEntry } from '../api/client'
import { History } from './History'

const queryOverride = vi.hoisted(() => ({ current: undefined as unknown }))

vi.mock('@tanstack/react-query', async (importOriginal) => {
  const original = await importOriginal<typeof import('@tanstack/react-query')>()
  return {
    ...original,
    useQuery: (...args: Parameters<typeof original.useQuery>) =>
      queryOverride.current ?? original.useQuery(...args),
  }
})

vi.mock('../api/client', async (importOriginal) => {
  const original = await importOriginal<typeof import('../api/client')>()
  return { ...original, api: { ...original.api, getHistory: vi.fn() } }
})

const getHistory = vi.mocked(api.getHistory)

function entry(id: string, status = 'Resolved'): HistoryEntry {
  return {
    id,
    requestId: `request-${id}`,
    appId: 'bank.test',
    appName: id === 'second' ? 'Insurance' : 'Bank',
    actionSummary: `Action ${id}`,
    type: 'Select',
    category: 'test',
    status,
    resolutionMethod: 'Web',
    createdAt: '2026-08-01T08:00:00Z',
    resolvedAt: '2026-08-01T08:01:00Z',
  }
}

function renderHistory() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<QueryClientProvider client={client}><History /></QueryClientProvider>)
}

describe('History', () => {
  beforeEach(() => {
    getHistory.mockReset()
    queryOverride.current = undefined
  })

  it('History_RendersLoadingState', async () => {
    let resolveHistory!: (value: Awaited<ReturnType<typeof api.getHistory>>) => void
    getHistory.mockReturnValue(new Promise((resolve) => { resolveHistory = resolve }))
    const { container } = renderHistory()

    expect(container.querySelectorAll('.animate-pulse')).not.toHaveLength(0)
    await act(async () => resolveHistory({ items: [], totalCount: 0, page: 1, pageSize: 20 }))
    expect(await screen.findByText('No participation records yet')).toBeInTheDocument()
  })

  it('History_RendersErrorState', async () => {
    queryOverride.current = {
      data: undefined,
      isLoading: false,
      error: new Error('offline'),
      refetch: vi.fn(),
    }
    renderHistory()

    expect(screen.getByText('Failed to load history.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument()
  })

  it('History_RendersEmptyAndPopulatedStates', async () => {
    getHistory.mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 20 })
    const view = renderHistory()
    expect(await screen.findByText('No participation records yet')).toBeInTheDocument()

    view.unmount()
    getHistory.mockResolvedValue({ items: [entry('first')], totalCount: 1, page: 1, pageSize: 20 })
    renderHistory()
    expect(await screen.findByText('Action first')).toBeInTheDocument()
    expect(screen.getByText('Bank (bank.test) · Select · test')).toBeInTheDocument()
  })

  it('shows how each resolved request was answered without guessing unknown methods', async () => {
    const methods = ['AutoApproved', 'Delegated', 'WebApproval', 'Device', 'Unknown', null]
    const items = methods.map((resolutionMethod, index) => ({ ...entry(String(index)), resolutionMethod }))
    getHistory.mockResolvedValue({ items, totalCount: items.length, page: 1, pageSize: 20 })
    renderHistory()

    await screen.findByText('Action 0')
    const badges = screen.getAllByTestId(/^ohpp\.history\.method\./)
    expect(badges.map(badge => badge.textContent)).toEqual([
      'Automatic rule', 'Delegated', 'Direct (browser)', 'Direct (device)',
    ])
  })

  it('History_PaginatesAndRefetchesTheSelectedPage', async () => {
    getHistory.mockImplementation(async (page) => ({
      items: [entry(page === 1 ? 'first' : 'second')],
      totalCount: 21,
      page,
      pageSize: 20,
    }))
    const user = userEvent.setup()
    renderHistory()
    expect(await screen.findByText('Action first')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(await screen.findByText('Action second')).toBeInTheDocument()
    expect(getHistory).toHaveBeenLastCalledWith(2, 20)
  })

  it('History_FiltersByTextAndStatus', async () => {
    getHistory.mockResolvedValue({
      items: [entry('first'), entry('second', 'Pending')],
      totalCount: 2,
      page: 1,
      pageSize: 20,
    })
    const user = userEvent.setup()
    renderHistory()
    await screen.findByText('Action first')

    await user.type(screen.getByRole('searchbox'), 'Insurance')
    expect(screen.queryByText('Action first')).not.toBeInTheDocument()
    expect(screen.getByText('Action second')).toBeInTheDocument()

    await user.clear(screen.getByRole('searchbox'))
    await user.selectOptions(screen.getByRole('combobox'), 'Resolved')
    await waitFor(() => expect(screen.queryByText('Action second')).not.toBeInTheDocument())
  })

  it('distinguishes matching questions by safe answer and reference, without searching private payloads', async () => {
    const twin = entry('one')
    const items = [
      { ...twin, answerSummary: 'Friday' },
      { ...twin, id: 'two', requestId: 'request-two', answerSummary: 'Decline', decisionPayload: 'secret' },
      { ...entry('typed'), type: 'Text', answerSummary: 'secret' },
      { ...entry('private'), masked: true, answerSummary: 'secret' },
      { ...entry('protected'), requiresDevice: true, answerSummary: 'secret' },
      { ...entry('old', 'Expired'), answerSummary: 'secret' },
      { ...entry('malformed'), answerSummary: { value: 'secret' } },
    ]
    getHistory.mockResolvedValue({ items, totalCount: items.length, page: 1, pageSize: 20 })
    const user = userEvent.setup()
    renderHistory()
    const search = await screen.findByRole('searchbox', { name: /Search/ })
    expect(screen.getByText('Friday')).toBeVisible()
    expect(screen.getByText('Decline')).toBeVisible()
    expect(document.body).not.toHaveTextContent('secret')
    await user.type(search, 'friday')
    expect(screen.getByText('request-one')).toBeVisible()
    expect(screen.queryByText('Decline')).toBeNull()
    await user.clear(search)
    await user.type(search, 'request-two')
    expect(screen.getByText('Decline')).toBeVisible()
    await user.clear(search)
    await user.type(search, 'secret')
    expect(screen.getByTestId('ohpp.history.clear-filters')).toBeVisible()
  })
})
