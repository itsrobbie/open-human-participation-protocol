import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { api } from '../api/client'
import { clearTokens } from '../auth/token'
import { ErrorState } from '../components/ErrorState'

export function Settings() {
  const account = useQuery({ queryKey: ['user-summary'], queryFn: api.getUserSummary })

  return (
    <div className="reading">
      <h1 className="page-title" data-testid="ohpp.settings.heading">Account</h1>
      <section className="panel space-y-4">
        {account.isError ? (
          <ErrorState message="We couldn’t load your details." onRetry={() => account.refetch()} />
        ) : account.data ? (
          <div>
            <h2 className="muted text-sm">Email</h2>
            <p className="break-words text-xl font-semibold" data-testid="ohpp.settings.email"><bdi>{account.data.email}</bdi></p>
          </div>
        ) : <p role="status">Loading account…</p>}
        <p data-testid="ohpp.settings.resolver-info">Your provider · <strong>{window.location.host}</strong></p>
        <button className="secondary" data-testid="ohpp.settings.logout"
          onClick={() => { clearTokens(); window.location.replace('/login') }}>
          Sign out of this browser
        </button>
      </section>
      <section className="panel space-y-4" data-testid="ohpp.settings.recovery">
        <h2 className="text-xl font-semibold">Lost your phone or account access?</h2>
        <p>Review your devices and revoke the lost one. Revoking a device won’t sign you out of other sessions. Ask the service for a new question if one still needs the lost phone.</p>
        <Link className="primary" data-testid="ohpp.settings.devices" to="/devices">Manage devices</Link>
        <p className="muted text-sm">For help recovering access, changing your email or closing your account, contact your provider through a known support channel. Never send a password, invitation or answer.</p>
      </section>
      <section className="panel space-y-3">
        <h2 className="text-xl font-semibold">Changing providers</h2>
        <p>Review your connections here first. Return to each service and link it again with your new provider. Your history, saved choices and device keys don’t move automatically.</p>
        <Link className="text-link" data-testid="ohpp.settings.apps" to="/apps">Connected services</Link>
      </section>
    </div>
  )
}
