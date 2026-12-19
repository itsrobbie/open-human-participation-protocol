import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createMemoryHistory, RouterProvider } from '@tanstack/react-router'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { api } from '../api/client'
import { clearTokens, getAccessToken, getRefreshToken, refreshAccessToken, sessionSubject, setTokens } from '../auth/token'
import { ToastProvider } from '../components/Toast'
import { router } from '../router'

const subject = '50ea66ea-b4cd-46f1-a23c-92bcbd797775'
const account = { email: 'jo@example.test', activeApps: 0, activeDevices: 0, pendingCount: 0 }
const phone = {
  id: 'one', name: 'My phone', deviceType: 'mobile', hasKey: true, isActive: true,
  registeredAt: '2026-01-01T00:00:00Z', lastSeenAt: null,
}
const invitation = (domain: string, expires = Date.now() + 60000) => btoa(JSON.stringify({
  requesterAppId: domain, challengeId: '0123456789abcdef0123456789abcdef',
  createdAt: new Date(Date.now() - 120000), expiresAt: new Date(expires),
})).replace(/=+$/, '')
const token = (sub = subject, lifetime = 3600) => 'header.' + btoa(JSON.stringify({ sub, exp: Date.now() / 1000 + lifetime })) + '.signature'
const summary = vi.fn()
const send = vi.fn()
const find = (key: string) => screen.findByTestId('ohpp.' + key)

beforeEach(() => {
  vi.stubGlobal('scrollTo', vi.fn())
  send.mockReset()
  summary.mockReset().mockImplementation(() => Promise.resolve(Response.json(account)))
  vi.stubGlobal('fetch', (request: Request | string, init?: RequestInit) =>
    request instanceof Request && new URL(request.url).pathname === '/api/users/me/summary'
      ? summary(request) : send(request, init))
  vi.spyOn(api, 'createUser').mockResolvedValue(undefined)
  vi.spyOn(api, 'getUserSummary').mockResolvedValue(account)
  vi.spyOn(api, 'getDevices').mockResolvedValue([])
  vi.spyOn(api, 'getRegisteredApps').mockResolvedValue([])
})

afterEach(() => {
  vi.unstubAllGlobals()
  vi.useRealTimers()
  vi.restoreAllMocks()
  localStorage.clear()
})

function open(path: string, authenticated = true) {
  if (authenticated) setTokens(token(), token())
  router.update({ history: createMemoryHistory({ initialEntries: [path] }) })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 5000 } } })
  render(<QueryClientProvider client={client}><ToastProvider><RouterProvider router={router} /></ToastProvider></QueryClientProvider>)
  return userEvent.setup()
}

it.each(['login', 'register'])('resumes only the invitation after %s and waits for consent', async mode => {
  const payload = invitation('repair.example')
  const user = open('/register-app#challenge=' + payload, false)
  expect(await find('auth.invitation')).toHaveTextContent('repair.example')
  expect(screen.queryByText(/demo account/i)).toBeNull()
  if (mode === 'register') await user.click(await find('login.create-account'))
  const email = await find(mode + '.email')
  expect(email).toHaveAccessibleName('Email')
  expect(email).toHaveAttribute('type', 'email')
  expect(email).toHaveAttribute('autocomplete', 'email')
  expect(email).toBeRequired()
  expect(email.closest('form')?.querySelectorAll('input')).toHaveLength(2)
  await user.type(email, account.email)
  const password = await find(mode + '.password')
  expect(password).toHaveAccessibleName('Password')
  expect(password).toHaveAttribute('autocomplete', mode === 'register' ? 'new-password' : 'current-password')
  const secret = ' an example password '
  await user.type(password, secret)
  send.mockResolvedValueOnce(Response.json({ userId: subject, accessToken: token(), refreshToken: token() }))
  await user.click(await find(mode + '.submit'))
  const auth: Request = send.mock.calls[0][0]
  expect(auth.url).toBe(window.location.origin + '/api/auth/' + mode)
  expect(await auth.json()).toEqual({ email: account.email, password: secret })
  expect(sessionSubject()).toBe(subject)
  const review = await find('registerapp.preview')
  expect(review).toHaveTextContent(/claimed domain/i)
  expect(review).toHaveTextContent(/not verified/i)
  expect(review).toHaveTextContent(account.email)
  expect(screen.getByText(window.location.host).previousElementSibling).toHaveTextContent(/^Portal$/)
  expect(review).toHaveTextContent(/email stays private/i)
  expect(send).toHaveBeenCalledTimes(1)
  send.mockResolvedValueOnce(Response.json({ appId: 'repair.example' }))
  await user.click(await find('registerapp.confirm'))
  expect(await find('registerapp.success')).toHaveTextContent('repair.example')
  expect(send).toHaveBeenCalledTimes(2)
  const request: Request = send.mock.calls[1][0]
  expect(new URL(request.url).pathname).toBe('/api/registrations/process-challenge')
  expect(await request.json()).toEqual({ challengePayload: payload })
  await waitFor(() => expect(router.state.location.hash).toBe(''))
})

it('announces a sign-up conflict and preserves the invitation when switching to sign-in', async () => {
  const user = open('/register#challenge=' + invitation('library.example'), false)
  for (const [field, value] of Object.entries({ email: account.email, password: 'secret' })) {
    await user.type(await find('register.' + field), value)
  }
  send.mockResolvedValueOnce(Response.json({ error: 'internal detail' }, { status: 409 }))
  await user.click(await find('register.submit'))
  expect(await find('register.error')).toHaveAttribute('role', 'alert')
  expect(await find('register.error')).toHaveTextContent(/that email already exists/)
  await user.click(await find('register.back-to-login'))
  await find('login.submit')
  expect(await find('auth.invitation')).toHaveTextContent('library.example')
})

it('blocks an invalid email and keeps rejected sign-in details private', async () => {
  const user = open('/login', false)
  const email = await find('login.email')
  await user.type(email, 'invalid')
  await user.type(await find('login.password'), 'secret')
  await user.click(await find('login.submit'))
  expect(email).toBeInvalid()
  expect(send).not.toHaveBeenCalled()
  await user.clear(email)
  await user.type(email, account.email)
  send.mockResolvedValueOnce(Response.json({ error: account.email }, { status: 401 }))
  await user.click(await find('login.submit'))
  const error = await find('login.error')
  expect(error).toHaveAttribute('role', 'alert')
  expect(error).toHaveTextContent(/check your email and password/i)
  expect(error).not.toHaveTextContent(account.email)
  expect(getAccessToken()).toBeNull()
})

it('refuses malformed, expired and confusing claims locally and lets the user walk away', async () => {
  const user = open('/register-app')
  const input = await find('registerapp.uri')
  expect(input).toHaveAccessibleName('Connection link')
  for (const payload of ['%', invitation('repair.example', 0), invitation('a.example@evil.example')]) {
    await user.clear(input)
    await user.paste(payload)
    await user.click(await find('registerapp.connect'))
    expect(await find('registerapp.error')).toHaveAttribute('role', 'alert')
  }
  await user.clear(input)
  await user.paste('ohpp://register?challenge=' + invitation('library.example'))
  await user.click(await find('registerapp.connect'))
  expect(await find('registerapp.preview')).toHaveTextContent('library.example')
  expect(screen.queryByTestId('ohpp.registerapp.uri')).toBeNull()
  await user.click(await find('registerapp.cancel'))
  expect(await find('registerapp.uri')).toHaveValue('')
  expect(send).not.toHaveBeenCalled()
})

it('withholds connection consent when the provider omits the account email', async () => {
  summary.mockResolvedValueOnce(Response.json({ ...account, email: '' }))
  open('/register-app#challenge=' + invitation('garden.example'))
  expect(await find('errorstate.message')).toHaveTextContent(/check your account/i)
  expect(screen.queryByTestId('ohpp.registerapp.confirm')).toBeNull()
  expect(send).not.toHaveBeenCalled()
})

it('blocks consent after the active account changes', async () => {
  const user = open('/register-app#challenge=' + invitation('garden.example'))
  const confirm = await find('registerapp.confirm')
  setTokens(token('other'), token('other'))
  await user.click(confirm)
  expect(await find('registerapp.error')).toHaveTextContent(/account/i)
  expect(send).not.toHaveBeenCalled()
})

it('requests the review summary with the reviewed credentials and rejects a late result', async () => {
  let finish!: (response: Response) => void
  summary.mockReturnValueOnce(new Promise<Response>(resolve => { finish = resolve }))
  open('/register-app#challenge=' + invitation('garden.example'))
  const access = getAccessToken()
  await waitFor(() => expect(summary).toHaveBeenCalledOnce())
  expect(summary.mock.calls[0][0].headers.get('Authorization')).toBe('Bearer ' + access)
  setTokens(token('other'), token('other'))
  finish(Response.json(account))
  await find('registerapp.sign-in')
  expect(screen.queryByText(account.email)).toBeNull()
  expect(screen.queryByTestId('ohpp.registerapp.confirm')).toBeNull()
  expect(send).not.toHaveBeenCalled()
})

it('requires review again after another login even for the same subject', async () => {
  const user = open('/register-app#challenge=' + invitation('garden.example'))
  const confirm = await find('registerapp.confirm')
  setTokens(token(), token())
  await user.click(confirm)
  expect(send).not.toHaveBeenCalled()
  await find('registerapp.sign-in')
})

it.each(['sign-out', 'switch', 'unchanged'])('binds confirmation to the review during refresh with %s', async change => {
  const payload = invitation('garden.example')
  setTokens(token(subject, 90), token())
  const user = open('/register-app#challenge=' + payload, false)
  const confirm = await find('registerapp.confirm')
  vi.setSystemTime(Date.now() + 35000)
  let finish!: (response: Response) => void
  send.mockReturnValueOnce(new Promise<Response>(resolve => { finish = resolve }))
  await user.click(confirm)
  expect(send.mock.calls[0][0]).toMatch(/openid-connect\/token$/)
  if (change === 'sign-out') clearTokens()
  if (change === 'switch') setTokens(token('other'), token('other'))
  const access = getAccessToken()
  const refresh = getRefreshToken()
  const renewed = token()
  send.mockResolvedValueOnce(Response.json({ appId: 'garden.example' }))
  finish(Response.json({ access_token: renewed, refresh_token: token() }))
  if (change === 'unchanged') {
    await find('registerapp.success')
    expect(send.mock.calls[1][0].headers.get('Authorization')).toBe('Bearer ' + renewed)
    return
  }
  await waitFor(() => expect(screen.queryByText('Connecting…')).toBeNull())
  expect(send).toHaveBeenCalledTimes(1)
  expect(getAccessToken()).toBe(access)
  expect(getRefreshToken()).toBe(refresh)
  expect(await find('registerapp.sign-in')).toHaveAttribute('href', '/login#challenge=' + payload)
})

it('guides a new person directly to a connection and exposes account recovery without token controls', async () => {
  const user = open('/')
  expect(await find('dashboard.welcome')).not.toHaveTextContent(account.email)
  expect(await find('dashboard.start')).toHaveAttribute('href', '/register-app')
  expect(await find('nav.link./pending')).toHaveTextContent('Questions')
  await user.click(await find('nav.link./settings'))
  expect(await find('settings.heading')).toHaveTextContent('Account')
  expect(await find('settings.email')).toHaveTextContent(account.email)
  expect(await find('settings.recovery')).toHaveTextContent(/lost/i)
  expect(screen.queryByTestId('ohpp.settings.token')).toBeNull()
})

it('keeps the count, explains phone handoff and warns before removing the last key', async () => {
  vi.mocked(api.getUserSummary).mockResolvedValue({ ...account, activeDevices: 1, activeApps: 1, pendingCount: 2 })
  vi.mocked(api.getDevices).mockResolvedValue([phone])
  const user = open('/')
  expect(await find('dashboard.heading')).toHaveTextContent('2 questions')
  expect(await find('dashboard.handoff')).toHaveTextContent(/assign/i)
  await user.click(await find('nav.link./devices'))
  await user.click(await find('devices.revoke.one'))
  const dialog = screen.getByRole('dialog')
  expect(dialog).toHaveTextContent(/browser/i)
  expect(dialog).toHaveTextContent(/still require/i)
})

it('explains cancellation by domain before disconnecting a service', async () => {
  vi.mocked(api.getRegisteredApps).mockResolvedValue([{
    id: 'service', appName: 'Visits', appId: 'repair.example', appIcon: null, isActive: true,
    registeredAt: phone.registeredAt, revokedAt: null,
  }])
  const user = open('/apps')
  await user.click(await find('apps.revoke.repair.example'))
  expect(screen.getByRole('dialog')).toHaveTextContent(/repair.example/)
  expect(screen.getByRole('dialog')).toHaveTextContent(/cancel/i)
})

it('checks the current account instead of showing a previous account cached on the dashboard', async () => {
  const user = open('/')
  await find('dashboard.start')
  setTokens(token('other'), token('other'))
  summary.mockResolvedValueOnce(Response.json({ ...account, email: 'other@example.test' }))
  await user.click(await find('dashboard.start'))
  await user.click(await find('registerapp.uri'))
  await user.paste(invitation('garden.example'))
  await user.click(await find('registerapp.connect'))
  expect(await find('registerapp.preview')).toHaveTextContent('other@example.test')
})

it('offers a safe way back to sign-in for the same invitation after a session expires', async () => {
  const payload = invitation('library.example')
  const user = open('/register-app#challenge=' + payload)
  const confirm = await find('registerapp.confirm')
  localStorage.clear()
  await user.click(confirm)
  const link = await find('registerapp.sign-in')
  expect(link).toHaveAttribute('href', '/login#challenge=' + payload)
  expect(send).not.toHaveBeenCalled()
})

it('keeps an uncertain result private and avoids a second submission', async () => {
  const user = open('/register-app#challenge=' + invitation('museum.example'))
  send.mockResolvedValueOnce(Response.json({ error: 'internal details' }, { status: 400 }))
  await user.click(await find('registerapp.confirm'))
  const error = await find('registerapp.error')
  expect(error).toHaveTextContent(/check connected services/i)
  expect(error).not.toHaveTextContent('internal details')
  expect(screen.queryByTestId('ohpp.registerapp.confirm')).toBeNull()
})

it.each(['switch', 'sign-out'])('removes private History on a storage event after another tab’s %s', async change => {
  send.mockResolvedValueOnce(Response.json({ totalCount: 1, items: [{
    id: 'one', requestId: 'visit', appId: 'repair.example', appName: 'Repair', type: 'Select',
    actionSummary: 'Private visit', createdAt: phone.registeredAt, status: 'Resolved',
  }] }))
  open('/history')
  await screen.findByText('Private visit')
  if (change === 'switch') setTokens(token('other'), token('other'))
  else clearTokens()
  const access = getAccessToken()
  fireEvent(window, new StorageEvent('storage'))
  expect(screen.queryByText('Private visit')).toBeNull()
  expect(getAccessToken()).toBe(access)
})

it.each(['switch', 'refresh'])('binds an acknowledged choice to the displayed session on %s', async change => {
  const writes = vi.fn()
  send.mockImplementation(async (request: Request) => {
    if (request.method === 'POST') writes(request)
    const path = new URL(request.url).pathname
    if (path.endsWith('/status')) return Response.json({ enabled: true })
    if (path.endsWith('/pending')) return Response.json([{
      id: 'visit', appId: 'repair.example', category: 'Visits', actionSummary: 'Pick a day',
      type: 'select', options: [{ key: 'fri', label: 'Friday' }], createdAt: phone.registeredAt,
    }])
    return Response.json([])
  })
  const user = open('/pending')
  await user.click(await find('pending.choice.open.visit'))
  await user.selectOptions(await find('pending.choice.mode.visit'), 'requiredDevice')
  await user.click(await find('pending.choice.acknowledge.visit'))
  const save = await find('pending.choice.save.visit')
  expect(save).toBeEnabled()
  if (change === 'refresh') {
    const renewed = token(subject, 7200)
    send.mockResolvedValueOnce(Response.json({ access_token: renewed, refresh_token: token() }))
    await refreshAccessToken()
    fireEvent(window, new StorageEvent('storage'))
    await user.click(save)
    await screen.findByText('Choice saved.')
    expect(writes).toHaveBeenCalledOnce()
    expect(writes.mock.calls[0][0].headers.get('Authorization')).toBe('Bearer ' + renewed)
    return
  }
  // Another tab has logged in, but its storage event hasn't arrived yet.
  setTokens(token('other'), token('other'))
  await user.click(save)
  await find('session.changed')
  expect(writes).not.toHaveBeenCalled()
})
