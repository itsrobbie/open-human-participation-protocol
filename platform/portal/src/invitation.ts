// This is a local preview only. Registration checks and callbacks belong to the provider.
const invalid = 'Invalid invitation. Copy the full connection link from the service and try again.'
export const expired = 'This invitation has expired. Get a new link from the service.'

export function invitationHash(hash: string) {
  return hash.startsWith('challenge=') ? hash : ''
}

export function readInvitation(input: string) {
  try {
    const value = input.trim()
    let payload = value
    if (value.startsWith('ohpp://register?')) {
      payload = new URL(value).searchParams.get('challenge') ?? ''
    } else if (value.startsWith('challenge=')) {
      payload = new URLSearchParams(value).get('challenge') ?? ''
    } else if (value.startsWith(window.location.origin + '/register-app#')) {
      payload = new URLSearchParams(new URL(value).hash.slice(1)).get('challenge') ?? ''
    }
    const bytes = Uint8Array.from(atob(payload.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0))
    const { requesterAppId: domain, expiresAt } = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes))
    const label = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/i
    if (typeof domain !== 'string' || domain.length > 253 || !domain.includes('.') ||
        !domain.split('.').every(part => label.test(part))) return { error: invalid }
    const expiry = typeof expiresAt === 'string' ? Date.parse(expiresAt) : NaN
    if (!Number.isFinite(expiry)) return { error: invalid }
    if (expiry <= Date.now()) return { error: expired }
    return { invitation: { domain, payload, expiry } }
  } catch {
    return { error: invalid }
  }
}
