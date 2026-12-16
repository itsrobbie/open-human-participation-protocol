import { randomUUID } from 'node:crypto'

const callbackPath = '/ohpp/registration-callback'
const appName = 'Alternate Forwarding'

const nonBlank = (value) => typeof value === 'string' && value.trim().length > 0

export function createForwarding({ origin, resolverUrl, appId, sdk }) {
  const remote = new URL(resolverUrl)
  if (
    remote.protocol !== 'https:' ||
    remote.href !== `${remote.origin}/` ||
    remote.origin === new URL(origin).origin
  ) {
    throw new Error('Forwarding requires a distinct HTTPS Resolver origin')
  }
  const pinnedResolver = remote.origin
  const credentialStore = new sdk.InMemoryCredentialStore()
  const callbacks = new sdk.CallbackHandler(credentialStore)
  const challenges = new sdk.ChallengeGenerator({ appId })
  const client = new sdk.OhppRequesterClient({
    appId,
    appName,
    baseUrl: origin,
    callbackPath,
    resolverUrl: pinnedResolver,
    pinResolverOrigin: true,
    credentialStore,
    protocolVersion: '1.0',
  })

  let pending
  let accepting = false
  let delegatedTo

  function matchesGrant(grant) {
    return delegatedTo !== undefined &&
      grant?.resolverUrl === pinnedResolver &&
      grant.delegatedTo === delegatedTo &&
      nonBlank(grant.requestId)
  }

  return {
    metadata: { appId, name: appName, version: '1.0', endpoints: { registrationCallback: callbackPath } },

    challenge() {
      if (delegatedTo !== undefined || accepting) {
        throw new Error('Forwarding registration already linked or in progress')
      }
      pending = challenges.createChallenge()
      return sdk.ChallengeGenerator.encodeChallenge(pending)
    },

    async accept(body) {
      if (
        !pending ||
        body?.challengeId !== pending.challengeId ||
        !(Date.parse(pending.expiresAt) > Date.now()) ||
        (body.resolverBaseUrl !== pinnedResolver && body.resolverBaseUrl !== `${pinnedResolver}/`) ||
        ![body.userId, body.accessToken, body.registrationId].every(nonBlank)
      ) return false

      // Claim the live challenge before the SDK can write credentials asynchronously.
      pending = undefined
      accepting = true
      try {
        const credentials = await callbacks.handleCallback(JSON.stringify(body))
        if (!credentials) return false
        delegatedTo = credentials.userId
        return true
      } catch {
        return false
      } finally {
        accepting = false
      }
    },

    async send(parent, onPrepared) {
      if (delegatedTo === undefined || parent?.type !== 'select') {
        throw new Error('Forwarding requires a linked delegate and a select request')
      }
      const expiresAt = parent.expiry == null ? undefined : new Date(parent.expiry)
      if (expiresAt && !(expiresAt.getTime() > Date.now())) {
        throw new Error('Forwarding request has expired or has an invalid deadline')
      }

      const { summary, description, rationale, category } = parent.action
      const requestId = randomUUID()
      const grant = { resolverUrl: pinnedResolver, requestId, delegatedTo }
      onPrepared?.(grant)
      const result = await client.sendRequest({
        requestId,
        userId: delegatedTo,
        type: 'select',
        action: { summary, description, rationale, category },
        options: parent.options.map(({ key, label }) => ({ key, label })),
        expiresAt,
      })
      if (!result.success || result.requestId !== requestId) {
        throw new Error('Forwarding request failed')
      }
      return grant
    },

    async poll(grant) {
      if (!matchesGrant(grant)) throw new Error('Forwarding grant does not match the linked delegate')

      const result = await client.getStatus(grant.requestId, delegatedTo, { requireDirect: true })
      if (result.success) {
        if (result.status === 'resolved' && result.attestation) return result.attestation
        if (['pending', 'expired', 'cancelled'].includes(result.status)) return null
      }
      throw new Error('Forwarding status failed')
    },

    async cancel(grant) {
      if (!matchesGrant(grant)) return
      try {
        await client.cancelRequest(grant.requestId, delegatedTo)
      } catch {
        // Home invalidates its grant independently of remote cancellation.
      }
    },
  }
}
