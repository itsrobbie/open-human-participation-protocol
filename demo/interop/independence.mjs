// One-shot TLS smoke for the isolated cross-provider demonstration.
import { createHash } from 'node:crypto'
import { once } from 'node:events'
import { readFileSync } from 'node:fs'
import { createServer } from 'node:https'
import { setTimeout as delay } from 'node:timers/promises'

const home = 'https://alternate:8443'
const remote = 'https://resolver:8443'
const baseUrl = 'https://requester:8443'
const appId = 'requester.demo.test'
const forwardingAppId = 'alternate.demo.test'
const callbackPath = '/ohpp/registration-callback'
const registrationPath = '/api/registrations/process-challenge'

class SmokeFailure extends Error {
  constructor(message, status) {
    super(message)
    this.status = status
  }
}

function check(condition, message) {
  if (!condition) throw new SmokeFailure(message)
}

async function call(url, { step, method = 'GET', token, body }) {
  const headers = {}
  if (token) headers.authorization = 'Bearer ' + token
  if (body !== undefined) headers['content-type'] = 'application/json'
  let response
  try {
    response = await fetch(url, {
      method, headers, body: JSON.stringify(body), redirect: 'error',
      signal: AbortSignal.timeout(8000),
    })
  } catch {
    throw new SmokeFailure(step + ' failed to connect or timed out', 0)
  }
  if (!response.ok) throw new SmokeFailure(step + ' returned HTTP ' + response.status, response.status)
  const text = await response.text()
  try {
    return text ? JSON.parse(text) : undefined
  } catch {
    throw new SmokeFailure(step + ' returned invalid JSON')
  }
}

async function waitFor(read, timeout, message) {
  const deadline = Date.now() + timeout
  do {
    const result = await read()
    if (result) return result
    await delay(250)
  } while (Date.now() < deadline)
  throw new SmokeFailure(message)
}

async function signIn(origin, email, password, label) {
  // Reference can return 401 while its identity broker starts.
  return waitFor(async () => {
    try {
      const result = await call(origin + '/api/auth/login', {
        step: label + ' sign-in', method: 'POST', body: { email, password },
      })
      check(typeof result?.accessToken === 'string' && result.accessToken, label + ' session missing')
      return result.accessToken
    } catch (error) {
      if (error.status === 0 || error.status >= 500 || (origin === remote && error.status === 401))
        return null
      throw error
    }
  }, 60_000, label + ' sign-in did not become ready')
}

async function signingKeys(origin, metadataPath) {
  const metadata = await call(origin + metadataPath, { step: 'Resolver metadata' })
  check(typeof metadata?.endpoints?.keys === 'string', 'Resolver key endpoint missing')
  const url = new URL(metadata.endpoints.keys, origin)
  check(url.origin === origin, 'Resolver key endpoint origin mismatch')
  const { keys } = await call(url, { step: 'Resolver public keys' })
  check(Array.isArray(keys), 'Resolver public key set missing')
  return keys
}

function fingerprint(keys, signature) {
  const key = keys.find(item => item.kid === signature?.keyId)
  check(signature?.algorithm === 'ES256' && key?.kty === 'EC' && key.crv === 'P-256' &&
    key.x && key.y, 'Verified receipt signer missing from its Resolver key set')
  const { crv, kty, x, y } = key
  return createHash('sha256').update(JSON.stringify({ crv, kty, x, y })).digest('base64url')
}

async function journey(client, homeUser, remoteToken, delegate, ownerToken, metadataPath) {
  const [homeKeys, remoteKeys] = await Promise.all([
    signingKeys(home, metadataPath), signingKeys(remote, metadataPath),
  ])
  const summary = 'Choose a slot for the synthetic workshop'
  const options = [{ key: 'morning', label: 'Morning' }, { key: 'afternoon', label: 'Afternoon' }]
  const expiresAt = new Date(Date.now() + 120_000)
  const sent = await client.sendRequest({
    userId: homeUser, type: 'select', action: { summary }, options, expiresAt,
  })
  check(sent.success && sent.requestId, 'Original Requester could not submit the select')
  const parentId = sent.requestId
  const forwardUrl = home + '/api/participation/' + encodeURIComponent(parentId) + '/forward'
  async function grant() {
    const receipt = await call(forwardUrl, { step: 'Grant forwarding', method: 'PUT', token: ownerToken, body: {} })
    check(receipt?.resolverUrl === remote && receipt.delegatedTo === delegate &&
      typeof receipt.requestId === 'string' && receipt.requestId && receipt.requestId !== parentId,
    'Forwarding grant did not bind a separate child and the linked Reference account')
    return { resolverUrl: remote, requestId: receipt.requestId, delegatedTo: receipt.delegatedTo }
  }

  const withdrawn = await grant()
  await call(forwardUrl, { step: 'Withdraw forwarding', method: 'DELETE', token: ownerToken })
  const waiting = await client.getStatus(parentId, homeUser)
  check(waiting.success && waiting.status === 'pending', 'Parent did not stay pending after withdrawal')
  const active = await grant()
  check(active.requestId !== withdrawn.requestId, 'Regrant reused the withdrawn child')

  const child = await waitFor(async () => {
    const inbox = await call(remote + '/api/web-approvals/pending', { step: 'Reference Portal inbox', token: remoteToken })
    return inbox.find(item => item.id === active.requestId)
  }, 15_000, 'Forwarded child did not reach the Reference Portal inbox')
  check(child.appId === forwardingAppId && child.type === 'select' && child.actionSummary === summary &&
    Date.parse(child.expiresAt) === expiresAt.getTime() && child.options?.length === options.length &&
    options.every(({ key, label }, index) => child.options[index]?.key === key && child.options[index]?.label === label),
  'Reference Portal did not receive the original question, choices and deadline')

  const selectedOption = 'afternoon'
  await call(remote + '/api/web-approvals/' + encodeURIComponent(active.requestId) + '/resolve', {
    step: 'Reference Portal browser answer', method: 'POST', token: remoteToken, body: { selectedOption },
  })

  const bookings = []
  async function refreshBooking() {
    const result = await client.getStatus(parentId, homeUser, { crossProvider: active })
    check(result.success, 'Requester SDK could not verify the parent status')
    if (result.status === 'pending') return
    check(result.status === 'resolved' && result.selectedOption === selectedOption &&
      options.some(option => option.key === result.selectedOption),
      'Requester did not receive the offered browser choice')
    const envelope = result.attestation
    const { requestId, resolution, decision } = envelope.innerAttestation
    const { forwarded } = resolution
    const childEnvelope = forwarded?.attestation
    const childResult = childEnvelope?.innerAttestation
    check(requestId === parentId && resolution.method === 'delegated' && resolution.delegatedTo === delegate &&
      forwarded?.profile === 'ohpp-cross-provider-1' && forwarded.resolver === remote &&
      forwarded.requestId === active.requestId && childResult?.requestId === active.requestId &&
      childResult.resolution.method === 'direct' && childResult.resolution.endpoint.type === 'browser' &&
      childResult.resolution.endpoint.id === 'web:' + delegate,
      'Verified parent receipt did not retain the expected browser provenance')
    check(Date.parse(decision.timestamp) < expiresAt.getTime() && Date.now() < expiresAt.getTime(),
      'Verified choice arrived outside the Requester deadline')
    const homeKey = fingerprint(homeKeys, envelope.outerSignature)
    const remoteKey = fingerprint(remoteKeys, childEnvelope.outerSignature)
    check(homeKey !== remoteKey, 'Both receipts used the same public signing key')
    if (!bookings.some(booking => booking.requestId === requestId))
      bookings.push({ requestId, slot: result.selectedOption })
    return { signature: envelope.outerSignature.value, homeKey, remoteKey }
  }

  const receipt = await waitFor(refreshBooking, 15_000, 'Parent did not resolve after the browser answer')
  const repeated = await refreshBooking()
  check(repeated?.signature === receipt.signature && bookings.length === 1 && bookings[0].slot === selectedOption,
    'Re-reading the parent did not preserve one booking and one receipt')
  console.log('Withdrawal left the parent pending. Regrant delivered the original question and choices.')
  console.log('The Requester verified the signed browser provenance and booked one ' + selectedOption + ' slot.')
  console.log('Parent ' + parentId + ' via ' + home + ' (JWK ' + receipt.homeKey + ')')
  console.log('Child ' + active.requestId + ' via ' + remote + ' (JWK ' + receipt.remoteKey + ')')
}

async function main() {
  const { OHPP_SDK_URL, TLS_CERT, TLS_KEY, NODE_EXTRA_CA_CERTS } = process.env
  check(OHPP_SDK_URL?.startsWith('file:') && TLS_CERT && TLS_KEY && NODE_EXTRA_CA_CERTS,
    'Set the public SDK file URL, Requester TLS certificate and key, and trusted CA')
  const { OhppRequesterClient, CallbackHandler, ChallengeGenerator, InMemoryCredentialStore,
    WELL_KNOWN_APP_METADATA_PATH, WELL_KNOWN_METADATA_PATH } = await import(OHPP_SDK_URL)
  const appName = 'Synthetic Workshop Requester'
  const metadata = { appId, name: appName, version: '1.0', endpoints: { registrationCallback: callbackPath } }
  const credentialStore = new InMemoryCredentialStore()
  const client = new OhppRequesterClient({ appId, appName, baseUrl, callbackPath, resolverUrl: home, credentialStore })
  const callback = new CallbackHandler(credentialStore)
  const server = createServer({ cert: readFileSync(TLS_CERT), key: readFileSync(TLS_KEY) })
  let challenge
  let registration
  server.on('request', async (req, res) => {
    if (req.method === 'GET' && req.url === WELL_KNOWN_APP_METADATA_PATH) {
      res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(metadata))
      return
    }
    if (req.method !== 'POST' || req.url !== callbackPath) {
      res.writeHead(404).end()
      return
    }
    try {
      let text = ''
      for await (const chunk of req.setEncoding('utf8')) {
        text += chunk
        if (text.length > 16_384) throw new Error()
      }
      const body = JSON.parse(text)
      if (!challenge || body.challengeId !== challenge.challengeId || body.resolverBaseUrl !== home ||
          Date.parse(challenge.expiresAt) <= Date.now()) {
        res.writeHead(400).end()
        return
      }
      challenge = undefined
      registration = await callback.handleCallback(text)
      res.writeHead(registration ? 204 : 400).end()
    } catch {
      res.writeHead(400).end()
    }
  })
  try {
    server.listen(8443)
    await once(server, 'listening')
    const [ownerToken, remoteToken] = await Promise.all([
      signIn(home, 'guest@example.test', 'guest', 'Alternate owner'), signIn(remote, 'demo@ohpp.dev', 'demo', 'Reference delegate'),
    ])
    challenge = new ChallengeGenerator({ appId }).createChallenge()
    await call(home + registrationPath, {
      step: 'Link original Requester', method: 'POST', token: ownerToken,
      body: { challengePayload: ChallengeGenerator.encodeChallenge(challenge) },
    })
    check(registration?.userId, 'Original Requester did not receive a valid registration callback')
    const profile = await call(remote + '/api/users/me', {
      step: 'Reference delegate profile', method: 'POST', token: remoteToken,
    })
    check(typeof profile?.id === 'string' && profile.id, 'Reference delegate profile ID missing')
    const link = await call(home + '/api/forwarding/challenge', {
      step: 'Create forwarding link challenge', method: 'POST', token: ownerToken, body: {},
    })
    check(typeof link?.challengePayload === 'string' && link.challengePayload, 'Forwarding challenge missing')
    await call(remote + registrationPath, {
      step: 'Link Alternate to Reference', method: 'POST', token: remoteToken,
      body: { challengePayload: link.challengePayload },
    })
    await journey(client, registration.userId, remoteToken, profile.id, ownerToken, WELL_KNOWN_METADATA_PATH)
  } finally {
    server.close()
  }
}

main().catch(error => {
  // HTTP response bodies, credentials and raw exceptions stay off the CLI.
  console.error('Independence smoke failed. ' + (error instanceof SmokeFailure ? error.message : 'Unexpected setup or response error'))
  process.exitCode = 1
})
