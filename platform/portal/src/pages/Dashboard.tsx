import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { api } from '../api/client'
import { ErrorState } from '../components/ErrorState'
import { DashboardSkeleton } from '../components/Skeleton'

export function Dashboard() {
  const { data: summary, error, refetch } = useQuery({
    queryKey: ['user-summary'],
    queryFn: api.getUserSummary,
    refetchOnMount: 'always',
  })
  const devices = useQuery({
    queryKey: ['devices'],
    queryFn: api.getDevices,
    refetchOnMount: 'always',
    enabled: !!summary,
  })

  if (error) return <ErrorState message="Failed to load dashboard." onRetry={() => refetch()} />
  if (!summary) return <DashboardSkeleton />

  const { pendingCount, activeApps, activeDevices } = summary
  const firstSteps = !activeApps && !pendingCount
  const keyed = devices.data?.some(device => device.isActive && device.hasKey)
  const count = pendingCount === 1 ? '1 question' : pendingCount + ' questions'
  const stats = [
    { slug: 'pending-requests', label: 'Questions waiting', value: pendingCount, to: '/pending' },
    { slug: 'connected-apps', label: 'Connected services', value: activeApps, to: '/apps' },
    { slug: 'devices', label: 'Devices', value: activeDevices, to: '/devices' },
  ] as const

  return (
    <div className="space-y-6">
      <div className="grid gap-5 lg:grid-cols-[1.2fr_1fr]">
        <section className="panel flex flex-col items-start justify-center gap-5 sm:p-10">
          <p className="eyebrow" data-testid="ohpp.dashboard.welcome">Welcome</p>
          <h1 className="page-title sm:text-5xl" data-testid="ohpp.dashboard.heading">
            {firstSteps ? 'Connect your first service' : pendingCount ? count + ' waiting' : 'No questions waiting'}
          </h1>
          {devices.isError ? (
            <ErrorState message="We couldn’t check where you can answer." onRetry={() => devices.refetch()} />
          ) : !devices.data ? (
            <p role="status">Checking devices…</p>
          ) : keyed ? (
            <p className="notice" data-testid="ohpp.dashboard.handoff">
              Open OHPP on your enrolled device to answer. You can manage your account here, but you can’t reply or assign questions in this browser while a device key is active.
            </p>
          ) : (
            <p className="muted max-w-md">{firstSteps
              ? 'Get an invitation from a service you use. You can answer eligible questions in this browser without adding a device.'
              : 'You can answer eligible questions here. Questions that require an enrolled device stay restricted.'}</p>
          )}
          <div className="actions">
            {firstSteps && <Link className="primary" data-testid="ohpp.dashboard.start" to="/register-app">Connect a service</Link>}
            <Link className={firstSteps || keyed ? 'secondary' : 'primary'} data-testid="ohpp.dashboard.questions" to="/pending">
              {firstSteps ? 'Skip for now' : 'View questions'}
            </Link>
            {keyed && <Link className="text-link" to="/devices" data-testid="ohpp.dashboard.devices">Manage devices</Link>}
          </div>
        </section>
        <section className="rounded-2xl bg-brand-dark p-6 text-white dark:border dark:border-slate-700 sm:p-8">
          <h2 className="text-xl font-bold">{firstSteps ? 'How it works' : 'Your next steps'}</h2>
          {firstSteps ? (
            <ol className="mt-5 space-y-5">
              {[
                ['Check the invitation', 'Paste the link and check the domain before you share your account ID.'],
                ['Choose how to answer', 'Read the question and options. Decide whether to reply or leave it for later.'],
                ['Find the record', 'Open History to review your reply. Check the outcome with the service.'],
              ].map(([title, detail], index) => (
                <li key={title} className="flex gap-4">
                  <span aria-hidden="true" className="grid h-8 w-8 shrink-0 place-items-center rounded-full bg-brand-primary font-bold">{index + 1}</span>
                  <div><h3 className="font-semibold">{title}</h3><p className="mt-1 text-sm text-slate-200">{detail}</p></div>
                </li>
              ))}
            </ol>
          ) : (
            <div className="mt-4 divide-y divide-white/20">
              <Link className="block py-4 hover:underline" to="/history" data-testid="ohpp.dashboard.history">
                <strong>Review history →</strong>
                <span className="mt-1 block text-sm text-slate-200">Find previous replies. Check with the service for the outcome.</span>
              </Link>
              <Link className="block py-4 hover:underline" to="/apps" data-testid="ohpp.dashboard.services">
                <strong>Manage services →</strong>
                <span className="mt-1 block text-sm text-slate-200">Connect another service or stop future questions from one you no longer use.</span>
              </Link>
            </div>
          )}
        </section>
      </div>
      <div className="grid gap-4 sm:grid-cols-3">
        {stats.map(stat => (
          <Link key={stat.slug} to={stat.to} className="panel flex items-center justify-between gap-3 hover:border-brand-primary"
            data-testid={`ohpp.dashboard.stat.${stat.slug}`}>
            <span className="font-medium">{stat.label}</span>
            <strong className="highlight text-3xl tabular-nums">{stat.value}</strong>
          </Link>
        ))}
      </div>
    </div>
  )
}
