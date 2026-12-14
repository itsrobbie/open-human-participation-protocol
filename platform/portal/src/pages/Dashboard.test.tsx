import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { client } from '../api/client'
import { Dashboard } from './Dashboard'

describe('Dashboard', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('shows a retryable error when the summary request cannot connect', async () => {
    const get = vi.spyOn(client, 'GET').mockRejectedValue(new TypeError('Failed to fetch'))
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const user = userEvent.setup()

    render(
      <QueryClientProvider client={queryClient}>
        <Dashboard />
      </QueryClientProvider>,
    )

    const message = await screen.findByTestId('ohpp.errorstate.message')
    expect(message).toBeVisible()
    expect(message).toHaveTextContent('Failed to load dashboard.')
    const retry = screen.getByTestId('ohpp.errorstate.retry')
    expect(retry).toBeVisible()
    expect(get).toHaveBeenNthCalledWith(1, '/api/users/me/summary')

    await user.click(retry)

    await waitFor(() => expect(get).toHaveBeenNthCalledWith(2, '/api/users/me/summary'))
  })
})
