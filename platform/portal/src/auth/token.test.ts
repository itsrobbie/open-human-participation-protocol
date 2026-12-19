import { client } from '../api/client'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import {
  clearTokens,
  ensureFreshToken,
  getAccessToken,
  getRefreshToken,
  hasValidSession,
  refreshAccessToken,
  setTokens,
  startTokenRefreshTimer,
  signInPath,
} from './token'

function jwt(expiresAtSeconds: number): string {
  const payload = btoa(JSON.stringify({ exp: expiresAtSeconds }))
    .replaceAll('+', '-')
    .replaceAll('/', '_')
    .replaceAll('=', '')
  return `header.${payload}.signature`
}

describe('Portal token lifecycle', () => {
  const now = new Date('2026-08-01T08:00:00Z')
  const nowSeconds = Math.floor(now.getTime() / 1000)

  beforeEach(() => {
    localStorage.clear()
    vi.useFakeTimers()
    vi.setSystemTime(now)
    vi.restoreAllMocks()
  })

  it('Token_HasValidSession_UsesLiveAccessToken', () => {
    setTokens(jwt(nowSeconds + 600), jwt(nowSeconds + 1800))
    expect(hasValidSession()).toBe(true)
  })

  it('Token_HasValidSession_UsesLiveRefreshTokenWhenAccessExpired', () => {
    setTokens(jwt(nowSeconds - 1), jwt(nowSeconds + 1800))
    expect(hasValidSession()).toBe(true)
  })

  it('Token_EnsureFreshToken_RefreshesExpiringAccessToken', async () => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    const refreshedAccess = jwt(nowSeconds + 900)
    const refreshedRefresh = jwt(nowSeconds + 3600)
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({
      access_token: refreshedAccess,
      refresh_token: refreshedRefresh,
    }), { status: 200 })))

    expect(await ensureFreshToken()).toBe(refreshedAccess)
    expect(getRefreshToken()).toBe(refreshedRefresh)
  })

  it('Token_RefreshAccessToken_DeduplicatesConcurrentRequests', async () => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({
      access_token: jwt(nowSeconds + 900),
      refresh_token: jwt(nowSeconds + 3600),
    }), { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)

    await Promise.all([refreshAccessToken(), refreshAccessToken(), refreshAccessToken()])

    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('discards a refresh body delivered after sign-out', async () => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    let finish!: (body: unknown) => void
    const json = vi.fn(() => new Promise(resolve => { finish = resolve }))
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json }))

    const pending = ensureFreshToken()
    await Promise.resolve()
    expect(json).toHaveBeenCalled()
    clearTokens()
    finish({ access_token: jwt(nowSeconds + 900), refresh_token: jwt(nowSeconds + 3600) })

    expect(await pending).toBeNull()
    expect(getAccessToken()).toBeNull()
    expect(getRefreshToken()).toBeNull()
  })

  it.each([200, 401])('ignores a delayed %i from the prior login', async status => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    const fetchMock = vi.fn().mockResolvedValue(Response.json({
      access_token: jwt(nowSeconds + 900), refresh_token: jwt(nowSeconds + 3600),
    }, { status }))
    vi.stubGlobal('fetch', fetchMock)
    const pending = refreshAccessToken()
    const access = jwt(nowSeconds + 800)
    const refresh = jwt(nowSeconds + 3200)
    setTokens(access, refresh)

    expect(await pending).toBe(false)
    expect(getAccessToken()).toBe(access)
    expect(getRefreshToken()).toBe(refresh)
  })

  it('lets a new login refresh independently of a pending request', async () => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    const access = jwt(nowSeconds + 900)
    vi.stubGlobal('fetch', vi.fn()
      .mockResolvedValueOnce(new Response(null, { status: 401 }))
      .mockResolvedValueOnce(Response.json({ access_token: access, refresh_token: jwt(nowSeconds + 3600) })))
    const previous = refreshAccessToken()
    setTokens(jwt(nowSeconds + 20), jwt(nowSeconds + 1900))
    expect(await ensureFreshToken()).toBe(access)
    expect(await previous).toBe(false)
  })

  it('does not sign out a replacement session when a background refresh fails', async () => {
    setTokens(jwt(nowSeconds + 30), jwt(nowSeconds + 1800))
    const access = jwt(nowSeconds + 800)
    vi.stubGlobal('fetch', vi.fn(async () => {
      setTokens(access, jwt(nowSeconds + 3200))
      throw new Error('offline')
    }))
    const stop = startTokenRefreshTimer()
    await vi.advanceTimersByTimeAsync(30_000)
    stop()
    expect(getAccessToken()).toBe(access)
  })

  it('ignores an earlier request’s 401 even when the next login reused the access token', async () => {
    const access = jwt(nowSeconds + 600)
    const refresh = jwt(nowSeconds + 1800)
    setTokens(access, refresh)
    const refreshRequest = vi.fn().mockResolvedValue(new Response(null, { status: 401 }))
    vi.stubGlobal('fetch', refreshRequest)
    await client.GET('/api/users/me/summary', {
      baseUrl: window.location.origin,
      fetch: async () => {
        setTokens(access, refresh)
        return new Response(null, { status: 401 })
      },
    })
    expect(refreshRequest).not.toHaveBeenCalled()
    expect(getAccessToken()).toBe(access)
  })

  it('still returns to sign-in when proactive refresh expires before a 401', async () => {
    const replace = vi.fn()
    const origin = window.location.origin
    vi.stubGlobal('window', { location: { replace, pathname: '/register-app', hash: '#challenge=abc' } })
    try {
      setTokens(jwt(nowSeconds - 1), jwt(nowSeconds - 1))
      await client.GET('/api/users/me/summary', {
        baseUrl: origin,
        fetch: async () => new Response(null, { status: 401 }),
      })
      expect(replace).toHaveBeenCalledWith('/login#challenge=abc')
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('Token_RefreshAccessToken_NetworkFailurePreservesTokens', async () => {
    const access = jwt(nowSeconds + 30)
    const refresh = jwt(nowSeconds + 1800)
    setTokens(access, refresh)
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new Error('offline')))

    expect(await refreshAccessToken()).toBe(false)
    expect(getAccessToken()).toBe(access)
    expect(getRefreshToken()).toBe(refresh)
  })
})

it('keeps only a connection invitation on forced sign-in', () => {
  expect(signInPath('/register-app', '#challenge=abc')).toBe('/login#challenge=abc')
  expect(signInPath('/settings', '#challenge=abc')).toBe('/login')
  expect(signInPath('/register-app', '#next=https://other.example')).toBe('/login')
})
