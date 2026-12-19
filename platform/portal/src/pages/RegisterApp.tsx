import { useCallback, useEffect, useState } from 'react'
import { Link, useLocation, useNavigate } from '@tanstack/react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ensureFreshToken, getAccessToken, sessionId, sessionSubject } from '../auth/token'
import type { UserSummary } from '../api/client'
import { onboarding } from '../api/onboarding'
import { expired, invitationHash, readInvitation } from '../invitation'
import { ErrorState } from '../components/ErrorState'

export function RegisterApp() {
  const hash = useLocation({ select: location => invitationHash(location.hash) })
  const navigate = useNavigate()
  const [uri, setUri] = useState('')
  const [error, setError] = useState('')
  const [connected, setConnected] = useState('')
  const preview = hash ? readInvitation(hash) : undefined

  function review() {
    const result = readInvitation(uri)
    if (!result.invitation) {
      setError(result.error)
      return
    }
    setUri('')
    setError('')
    void navigate({ to: '/register-app', hash: 'challenge=' + encodeURIComponent(result.invitation.payload), replace: true })
  }

  function finish(domain = '') {
    setConnected(domain)
    void navigate({ to: '/register-app', hash: '', replace: true })
  }

  return (
    <div className="reading">
      <p className="eyebrow">Connected services</p>
      <h1 className="page-title" data-testid="ohpp.registerapp.heading">
        {preview?.invitation ? 'Review connection' : connected ? 'Service connected' : 'Connect a service'}
      </h1>
      {preview?.invitation ? (
        <Review key={hash} {...preview.invitation} finish={finish} />
      ) : connected ? (
        <section className="panel space-y-5">
          <p role="status" data-testid="ohpp.registerapp.success"><strong>{connected}</strong> is connected. Return to the service to continue. Its questions will appear here when they arrive.</p>
          <div className="actions">
            <Link className="primary" to="/pending" data-testid="ohpp.registerapp.questions">View questions</Link>
            <Link className="secondary" to="/apps" data-testid="ohpp.registerapp.manage">Manage connections</Link>
          </div>
        </section>
      ) : (
        <section className="panel space-y-5">
          <p className="muted" id="link-help">Start at the service you want to connect. Choose OHPP and copy its invitation. Keep the link private.</p>
          <label className="field">Connection link
            <textarea rows={4} data-testid="ohpp.registerapp.uri" value={uri} placeholder="ohpp://register?challenge=…"
              autoComplete="off" spellCheck={false} aria-describedby="link-help" aria-invalid={!!error}
              onChange={event => { setUri(event.target.value); setError(''); if (hash) finish() }} />
          </label>
          {(error || preview?.error) && <p role="alert" className="problem" data-testid="ohpp.registerapp.error">{error || preview?.error}</p>}
          <button className="primary" data-testid="ohpp.registerapp.connect" disabled={!uri.trim()} onClick={review}>Review connection</button>
          <p className="muted text-sm">You’ll see the claimed domain before your provider contacts the service.</p>
        </section>
      )}
    </div>
  )
}

function Review({ domain, payload, expiry, finish }: {
  domain: string
  payload: string
  expiry: number
  finish: (domain?: string) => void
}) {
  const [session] = useState(() => ({ id: sessionId(), subject: sessionSubject() }))
  const [sending, setSending] = useState(false)
  const [error, setError] = useState('')
  const cache = useQueryClient()
  const sessionChanged = 'Your account or session changed. Sign in again to review this invitation.'
  const uncertain = 'We couldn’t confirm the connection. Check Connected services before trying again. If the link has expired or was already used, request a new one.'

  const isCurrent = useCallback(() =>
    !!session.id && !!session.subject && session.id === sessionId() && session.subject === sessionSubject(),
  [session])

  useEffect(() => {
    function checkSession() {
      if (!isCurrent()) setError(sessionChanged)
    }
    window.addEventListener('storage', checkSession)
    return () => window.removeEventListener('storage', checkSession)
  }, [isCurrent])

  const account = useQuery({
    queryKey: ['user-summary', session],
    queryFn: async () => {
      if (!isCurrent()) return null
      const token = await ensureFreshToken()
      if (!token || !isCurrent() || getAccessToken() !== token) return null
      const { response, data } = await onboarding.GET('/api/users/me/summary', {
        headers: { Authorization: 'Bearer ' + token },
      })
      if (!isCurrent() || response.status === 401) return null
      const summary = data as unknown as UserSummary
      if (!response.ok || !summary?.email?.trim()) throw new Error('Account unavailable')
      return summary
    },
  })

  async function consent() {
    setSending(true)
    try {
      const token = isCurrent() && await ensureFreshToken()
      if (!token || !isCurrent() || getAccessToken() !== token) {
        setError(sessionChanged)
        return
      }
      if (expiry <= Date.now()) {
        setError(expired)
        return
      }
      const { response, data } = await onboarding.POST('/api/registrations/process-challenge', {
        body: { challengePayload: payload },
        headers: { Authorization: 'Bearer ' + token },
      })
      if (!isCurrent() || response.status === 401) {
        setError(sessionChanged)
      } else if (response.ok && (data as { appId?: string } | undefined)?.appId === domain) {
        finish(domain)
      } else {
        setError(uncertain)
      }
    } catch {
      setError(uncertain)
    } finally {
      setSending(false)
    }
    void cache.invalidateQueries({ queryKey: ['registered-apps'] })
    void cache.invalidateQueries({ queryKey: ['user-summary'], exact: true })
  }

  if (!isCurrent() || account.data === null || error === sessionChanged) {
    return (
      <section className="panel space-y-5">
        <p role="alert" className="problem" data-testid="ohpp.registerapp.error">{sessionChanged}</p>
        <div className="actions">
          <Link className="primary" to="/login" replace hash={'challenge=' + encodeURIComponent(payload)}
            data-testid="ohpp.registerapp.sign-in">Sign in again</Link>
          <button className="secondary" data-testid="ohpp.registerapp.cancel" onClick={() => finish()}>Close</button>
        </div>
      </section>
    )
  }
  if (account.isError) return <ErrorState message="We couldn’t check your account." onRetry={() => account.refetch()} />
  if (!account.data) return <p role="status">Checking account…</p>

  return (
    <section className="panel space-y-5" data-testid="ohpp.registerapp.preview">
      <div>
        <p className="muted text-sm">Claimed domain · not verified</p>
        <h2 className="text-2xl font-bold"><bdi>{domain}</bdi></h2>
      </div>
      <p className="notice">Only connect if you started this invitation and recognise the domain. Anyone can put a domain in a link.</p>
      <dl className="space-y-2">
        <div><dt>Account</dt><dd className="break-words"><bdi>{account.data.email}</bdi></dd></div>
        <div><dt>Portal</dt><dd>{window.location.host}</dd></div>
        <div><dt>Link expires</dt><dd>{new Date(expiry).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })} (local time)</dd></div>
      </dl>
      <p>When you connect, the service receives your account ID and your provider’s address for sending questions. That address may differ from the Portal address above. Your sign-in email stays private. The service can send you questions and receive your answers and how they were given. Disconnect later in Connected services.</p>
      {error && <p role="alert" className="problem" data-testid="ohpp.registerapp.error">{error}</p>}
      <div className="actions">
        {error ? <Link className="primary" to="/apps" data-testid="ohpp.registerapp.check">Check connections</Link> :
          <button className="primary" data-testid="ohpp.registerapp.confirm" onClick={consent} disabled={sending}>
            {sending ? 'Connecting…' : 'Connect to ' + domain}
          </button>}
        <button className="secondary" data-testid="ohpp.registerapp.cancel" onClick={() => finish()} disabled={sending}>
          {error ? 'Close' : 'Don’t connect'}
        </button>
      </div>
    </section>
  )
}
