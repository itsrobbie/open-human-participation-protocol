import { useRef, useState } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { api, type DeviceInfo } from '../api/client'
import { ConfirmDialog } from '../components/ConfirmDialog'
import { ErrorState } from '../components/ErrorState'
import { ListSkeleton } from '../components/Skeleton'
import { formatDateTime } from '../utils/time'

export function Devices() {
  const queryClient = useQueryClient()
  const { data, isLoading, error, refetch } = useQuery({
    queryKey: ['devices'],
    queryFn: api.getDevices,
    refetchOnMount: 'always',
  })
  const [target, setTarget] = useState<DeviceInfo | null>(null)
  const creating = useRef(false)

  function refresh() {
    return Promise.all(['devices', 'user-summary', 'web-approvals-status', 'web-approvals-pending'].map(key =>
      queryClient.invalidateQueries({ queryKey: [key] })))
  }

  const register = useMutation({
    mutationFn: async () => { await api.createDevice('This browser', 'browser') },
    onSettled: async () => {
      try { await refresh() } finally { creating.current = false }
    },
  })
  const revoke = useMutation({
    mutationFn: api.deleteDevice,
    onSettled: refresh,
  })

  if (isLoading) return <ListSkeleton count={2} />
  if (error) return <ErrorState message="We couldn’t load your devices." onRetry={() => refetch()} />
  const devices = data?.filter(device => device.isActive) ?? []
  const keys = devices.filter(device => device.hasKey)
  const lastKey = target?.hasKey && keys.length === 1

  return (
    <div className="reading">
      <h1 className="page-title" data-testid="ohpp.devices.heading">Devices</h1>
      <section className="panel space-y-3">
        <h2 className="text-xl font-semibold">{keys.length ? 'Answer on your enrolled device' : 'Answer eligible questions here'}</h2>
        {keys.length ? (
          <p className="notice">You can manage this account here. While a device key is active, you can’t answer or assign questions in any browser.</p>
        ) : (
          <>
            <p>You don’t need to register a browser. Questions that require an enrolled device still need one.</p>
            <p className="notice">Before adding a phone, finish any browser replies. Once the app adds a device key, you can’t answer or assign questions in any browser on this account.</p>
          </>
        )}
        <p className="muted text-sm">To add a phone, sign in to the OHPP app with this provider and finish device setup. Check for a registered key here.</p>
      </section>
      {register.isSuccess && <p role="status" className="notice" data-testid="ohpp.devices.registered-toast">Browser record added. Your answering permissions haven’t changed.</p>}
      {revoke.isSuccess && <p role="status" className="notice">Device revoked. Check the remaining devices below.</p>}
      {(register.isError || revoke.isError) && <p role="alert" className="problem">We couldn’t confirm the change. Refresh this page to check your devices before trying again.</p>}
      <h2 className="text-xl font-semibold">Active devices</h2>
      {!devices.length && (
        <div className="panel space-y-3">
          <p>No active devices.</p>
          <p className="muted text-sm">You can add a browser record to this list. It won’t add a security key, identify this browser on future visits or change where you can answer.</p>
          <button data-testid="ohpp.devices.enable-web-approvals" className="secondary"
            disabled={register.isPending || revoke.isPending} onClick={() => {
              if (creating.current) return
              creating.current = true
              revoke.reset()
              register.mutate()
            }}>
            {register.isPending ? 'Adding…' : 'Add browser record'}
          </button>
        </div>
      )}
      {devices.map(device => (
        <section className="panel flex flex-wrap items-center justify-between gap-4" key={device.id}
          data-testid={`ohpp.devices.card.${device.id}`}>
          <div className="min-w-0">
            <h3 className="font-semibold">{device.deviceType === 'browser' ? 'Browser record' : <bdi>{device.name}</bdi>}</h3>
            <p className="text-sm">{device.hasKey ? 'Key registered' : 'No key registered'}</p>
            <p className="muted mt-1 text-sm">Added {formatDateTime(device.registeredAt)}
              {device.lastSeenAt && ' · Last seen ' + formatDateTime(device.lastSeenAt)}</p>
          </div>
          <button className="danger" data-testid={`ohpp.devices.revoke.${device.id}`} disabled={revoke.isPending || register.isPending}
            aria-label={`Revoke ${device.name}`} onClick={() => { register.reset(); revoke.reset(); setTarget(device) }}>
            Revoke
          </button>
        </section>
      ))}
      <section className="space-y-2">
        <h2 className="text-lg font-semibold">Lost your phone?</h2>
        <p className="muted">Revoke the lost device and contact your provider about other active sessions. Set up a replacement in the app. Ask the service for a fresh question if the original needs the lost device.</p>
      </section>
      <ConfirmDialog open={!!target} onOpenChange={open => { if (!open) setTarget(null) }}
        title={target?.deviceType === 'browser' ? 'Revoke browser record?' : `Revoke ${target?.name}?`}
        description={`This removes the device registration. It won’t sign out other sessions. ${lastKey
          ? 'This is the last active key. Browser replies and assignments may become available again. '
          : ''}Restricted questions still require the original device or a new question from the service.`}
        confirmLabel="Revoke" variant="danger" onConfirm={() => { if (target) revoke.mutate(target.id) }} />
    </div>
  )
}
