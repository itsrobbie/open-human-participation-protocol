// Independent alternate resolver (interop fixture). Published docs
// only; Node built-ins; in memory.
import https from 'node:https'
import fs from 'node:fs'
import crypto from 'node:crypto'
import { pathToFileURL } from 'node:url'

// Canonical UTC with up to 7 fractional digits preserved (100ns ticks),
// trailing zeros trimmed, +00:00 offset. No precision loss beyond 7 digits.
export function canonicalUtc(input) {
  const s = input instanceof Date ? input.toISOString() : String(input)
  const match = /T\d{2}:\d{2}:\d{2}(?:\.(\d{1,7}))?(?:Z|[+-]\d{2}:\d{2})$/.exec(s)
  if (!match) throw new Error('Expected a timestamp with UTC offset')
  const seconds = new Date(s).toISOString().slice(0, 19)
  const fraction = (match[1] || '').replace(/0+$/, '')
  return seconds + (fraction ? '.' + fraction : '') + '+00:00'
}
const HEX32 = /^[0-9a-f]{32}$/i,
  DASHED = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
export const isChallengeId = (id) => typeof id === 'string' && (HEX32.test(id) || DASHED.test(id))
export const normalizeId = (id) => String(id).toLowerCase().replace(/-/g, '')
// Key id = RFC 7638 JWK thumbprint of the public key (stable across restarts).
export function publicKeyId(jwk) {
  return crypto
    .createHash('sha256')
    .update(JSON.stringify({ crv: jwk.crv, kty: jwk.kty, x: jwk.x, y: jwk.y }))
    .digest('base64url')
}
function exactFields(value, ...keys) {
  return value && Object.keys(value).length === keys.length && keys.every((key) => Object.hasOwn(value, key))
}

// Registration callback must be same-origin HTTPS on the requester origin.
export function resolveCallback(requesterOrigin, cb) {
  const base = new URL(requesterOrigin)
  if (base.protocol !== 'https:' || typeof cb !== 'string' || !cb)
    throw new Error('invalid registration callback')
  const url = new URL(cb, base)
  if (url.protocol !== 'https:' || url.origin !== base.origin)
    throw new Error('registrationCallback must be same-origin HTTPS')
  return url
}
const strictB64url = (s) =>
  typeof s === 'string' &&
  /^[A-Za-z0-9_-]+$/.test(s) &&
  Buffer.from(s, 'base64url').toString('base64url') === s
const signWith = (key, bytes) =>
  crypto.sign('sha256', bytes, { key, dsaEncoding: 'ieee-p1363' }).toString('base64url')
const verifyWith = (key, bytes, sig) => {
  try {
    return crypto.verify('sha256', bytes, { key, dsaEncoding: 'ieee-p1363' }, Buffer.from(sig, 'base64url'))
  } catch {
    return false
  }
}
const freshToken = () => crypto.randomBytes(32).toString('base64url')
// Resolver signatures cover compact model-order JSON. The raw device payload
// is signed separately and must never be canonicalised.
const canonicalBytes = (value) => Buffer.from(JSON.stringify(value).replace(
  /[\uD800-\uDFFF]/g, (unit) => '\\u' + unit.charCodeAt(0).toString(16).toUpperCase(),
))
const version = '1.0'
const decisionFields = { select: 'selectedOption', multiselect: 'selectedOptions', text: 'value' }
const offered = (request, answer) => request.options.some((option) => option.key === answer)
function validAnswer(request, answer) {
  if (request.type === 'select') return offered(request, answer)
  if (request.type === 'text') return typeof answer === 'string'
  return Array.isArray(answer) && answer.length > 0 &&
    new Set(answer).size === answer.length && answer.every((key) => offered(request, key))
}

function configuredOrigins(requesterOrigins, requesterId, requesterOrigin) {
  if (requesterOrigins === undefined) {
    if (!requesterId || !requesterOrigin) throw new Error('requesterId and requesterOrigin are required')
    resolveCallback(requesterOrigin, '/')
    return new Map([[requesterId, requesterOrigin]])
  }
  if (!requesterOrigins || typeof requesterOrigins !== 'object' || Array.isArray(requesterOrigins))
    throw new Error('requesterOrigins must be an object')
  const origins = new Map(Object.entries(requesterOrigins))
  if (!origins.size || new Set(origins.values()).size !== origins.size)
    throw new Error('distinct requester origins required')
  for (const [appId, value] of origins) {
    if (!appId || /\s/.test(appId) || typeof value !== 'string' ||
        !value.startsWith('https://') || new URL(value).origin !== value)
      throw new Error('expected app ID and exact HTTPS origin')
  }
  return origins
}

export function createAlternate(
  { origin, requesterId, requesterOrigin, requesterOrigins, email, password, participationChoice, forwarding },
  request = fetch,
) {
  const validEmail = (value) => typeof value === 'string' && /^[^@\s]+@[^@\s]+$/.test(value)
  if (!origin || !validEmail(email) || !password)
    throw new Error('origin, email and password are required')
  if (new URL(origin).protocol !== 'https:') throw new Error('origin must be HTTPS')
  const origins = configuredOrigins(requesterOrigins, requesterId, requesterOrigin)
  const delegate = participationChoice?.delegate
  if (delegate && (!validEmail(delegate.email) || !delegate.password || delegate.email === email))
    throw new Error('participationChoice requires separate delegate credentials')
  const { publicKey, privateKey: resolverPriv } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' })
  const raw = publicKey.export({ format: 'jwk' })
  const resolverJwk = {
    kid: publicKeyId(raw),
    kty: 'EC',
    crv: 'P-256',
    use: 'sig',
    alg: 'ES256',
    x: raw.x,
    y: raw.y,
  }
  const userId = crypto.randomUUID(),
    sessionToken = freshToken(),
    delegateId = delegate && crypto.randomUUID(),
    delegateToken = delegate && freshToken()
  let rule
  const registrations = new Map() // app and normalized challenge ID; published only after callback 2xx
  const devices = new Map(),
    requests = new Map() // deviceToken -> device; canonical requestId -> record (+registrationId)
  const secretEq = (a, b) => {
    const x = Buffer.from(String(a)),
      y = Buffer.from(String(b))
    return x.length === y.length && crypto.timingSafeEqual(x, y)
  }
  const byRegistration = (token) => [...registrations.values()].find((r) => r.accessToken === token)
  const expire = (rec, now = Date.now()) => {
    if (rec.status === 'pending' && rec.expiry && Date.parse(rec.expiry) <= now) {
      rec.status = 'expired'
      invalidateForward(rec)
    }
  }

  async function cancelForward(grant) {
    try {
      await forwarding.cancel(grant)
    } catch {
      // Remote cleanup cannot change the local withdrawal or cancellation.
    }
  }
  function invalidateForward(rec) {
    const grant = rec.forward?.grant ?? rec.forward?.cleanup
    delete rec.forward
    if (grant) void cancelForward(grant)
  }
  function readForwardGrant(result, parentId) {
    const { resolverUrl, requestId, delegatedTo } = result
    const remote = URL.canParse(resolverUrl) && new URL(resolverUrl)
    if (remote && remote.protocol === 'https:' && remote.origin === resolverUrl &&
        remote.origin !== new URL(origin).origin && typeof requestId === 'string' &&
        DASHED.test(requestId) && requestId.toLowerCase() !== parentId &&
        typeof delegatedTo === 'string' && delegatedTo.trim()) {
      return { resolverUrl, requestId, delegatedTo }
    }
  }
  async function sendForward(rec, slot) {
    const { id, version, type, action, options, createdAt, expiry } = rec.request
    const { summary, description, rationale, category } = action
    let prepared
    let grant
    try {
      const result = await forwarding.send({
        id, version, type, createdAt, expiry,
        action: { summary, description, rationale, category },
        options: options.map(({ key, label }) => ({ key, label })),
      }, (binding) => { prepared = readForwardGrant(binding, rec.id) })
      grant = readForwardGrant(result, rec.id)
    } catch {
      // A failed response may follow a successful send. Keep the slot until withdrawal.
    }
    expire(rec)
    if (rec.forward === slot) {
      if (grant) slot.grant = grant
      else slot.cleanup = prepared
    } else if (grant ?? prepared) {
      // The child may only have reached the Resolver after local withdrawal.
      void cancelForward(grant ?? prepared)
    }
  }
  async function pollForward(rec) {
    const slot = rec.forward
    const grant = slot?.grant
    if (!grant) return
    let child
    try {
      // The adapter verifies the remote signature using its configured binding.
      child = await forwarding.poll(grant)
    } catch {
      // The requester can poll again while the grant is active.
    }
    const now = Date.now()
    expire(rec, now)
    if (rec.status !== 'pending' || rec.forward !== slot || !child) return
    const { requestId, version, decision, resolution, issuedAt } = child.innerAttestation ?? {}
    if (child.outerSignature?.algorithm !== 'ES256' || child.deviceAttestation != null ||
        typeof requestId !== 'string' || requestId.toLowerCase() !== grant.requestId.toLowerCase() ||
        version !== rec.request.version || !decision ||
        !Object.keys(decision).every((key) => key === 'selectedOption' || key === 'timestamp' ||
          ((key === 'selectedOptions' || key === 'value') && decision[key] === null)) ||
        !exactFields(resolution, 'method', 'endpoint') || resolution.method !== 'direct' ||
        !exactFields(resolution.endpoint, 'type', 'id') || resolution.endpoint.type !== 'browser' ||
        resolution.endpoint.id !== `web:${grant.delegatedTo}` || !offered(rec.request, decision.selectedOption) ||
        typeof decision.timestamp !== 'string' || issuedAt !== decision.timestamp) return
    const timestamp = Date.parse(decision.timestamp)
    if (!Number.isFinite(timestamp) || timestamp <= Date.parse(rec.request.createdAt) || timestamp > now) return

    resolve(rec, attestation(rec, decision, {
      method: 'delegated', endpoint: resolution.endpoint, delegatedTo: grant.delegatedTo,
      forwarded: {
        profile: 'ohpp-cross-provider-1', resolver: grant.resolverUrl, requestId: grant.requestId, attestation: child,
      },
    }))
    delete rec.forward
  }

  function resolverSignature(bytes) {
    return { algorithm: 'ES256', value: signWith(resolverPriv, bytes), keyId: resolverJwk.kid }
  }
  function attestation(rec, decision, resolution, deviceSignature, id = crypto.randomUUID()) {
    const fields = { id, requestId: rec.id, version: rec.request.version, decision, resolution }
    const issuedAt = decision.timestamp
    const signature = deviceSignature ?? resolverSignature(canonicalBytes({ ...fields, issuedAt }))
    return { ...fields, signature, issuedAt }
  }
  function resolve(rec, innerAttestation, signedInnerBytes) {
    rec.envelope = {
      innerAttestation,
      outerSignature: resolverSignature(canonicalBytes(innerAttestation)),
      issuedAt: innerAttestation.issuedAt,
      ...(signedInnerBytes && {
        deviceAttestation: {
          signedInner: signedInnerBytes.toString('base64url'),
          outerSignature: resolverSignature(signedInnerBytes),
        },
      }),
    }
    rec.status = 'resolved'
  }
  function inboxItem(rec) {
    const { type, options, action, transaction, placeholder, masked, keyboard, inputValidation } = rec.request
    const { summary, description, rationale, category } = action
    return {
      requestId: rec.id, appId: rec.appId, summary, description, rationale, category, type, options,
      expiry: rec.expiry, receivedAt: rec.receivedAt, transaction, placeholder, masked, keyboard, inputValidation,
    }
  }

  const reply = (status, json) => ({ status, json })
  function httpsRequest(url, { method = 'GET', body } = {}) {
    return request(url, {
      method,
      redirect: 'error',
      signal: AbortSignal.timeout(5000),
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
    })
  }

  return async function handle({ method = 'GET', path: p, token, body: input }) {
    try {
      if (method === 'GET' && p === '/.well-known/ohpp/metadata')
        return reply(200, {
          name: 'Alternate Resolver (interop fixture)',
          protocolVersion: { min: version, max: version },
          endpoints: {
            participate: `${origin}/questions`,
            participate_status: `${origin}/responses/{requestId}/status`,
            keys: `${origin}/keys`,
            federation: null,
          },
        })
      if (method === 'GET' && p === '/keys') return reply(200, { keys: [resolverJwk] })

      if (forwarding && method === 'GET' && p === '/.well-known/ohpp/app-metadata')
        return reply(200, forwarding.metadata)
      if (forwarding && method === 'POST' && p === '/ohpp/registration-callback')
        return (await forwarding.accept(input)) === true ? reply(200, { ok: true }) : reply(400, { error: 'invalid callback' })
      if (forwarding && method === 'POST' && p === '/api/forwarding/challenge') {
        if (token !== sessionToken) return reply(401, { error: 'owner required' })
        return reply(200, { challengePayload: forwarding.challenge() })
      }

      if (method === 'POST' && p === '/api/auth/login') {
        const body = input
        if (!body || Object.keys(body).length !== 2 || typeof body.password !== 'string')
          return reply(401, { error: 'invalid credentials' })
        if (body.email === email && secretEq(body.password ?? '', password))
          return reply(200, { accessToken: sessionToken, userId })
        if (delegate && body.email === delegate.email && secretEq(body.password ?? '', delegate.password))
          return reply(200, { accessToken: delegateToken, userId: delegateId })
        return reply(401, { error: 'invalid credentials' })
      }
      if (method === 'POST' && p === '/api/users/me') {
        if (delegate && token === delegateToken)
          return reply(200, { id: delegateId, userId: delegateId, email: delegate.email })
        if (token !== sessionToken) return reply(401, { error: 'unauthorized' })

        return reply(200, { id: userId, userId, email })
      }
      if (method === 'POST' && p === '/api/devices') {
        if (token !== sessionToken) return reply(401, { error: 'unauthorized' })
        const body = input,
          id = crypto.randomUUID(),
          deviceToken = freshToken()
        devices.set(deviceToken, { id, publicKey: null, kid: null, publicKeyJwk: null })
        return reply(201, { id, name: body.name || 'device', deviceToken })
      }
      if (method === 'POST' && p === '/api/devices/me/keys') {
        const dev = devices.get(token)
        if (!dev) return reply(401, { error: 'unauthorized' })
        const body = input
        let pub, jwk
        if (body.algorithm !== 'ES256' || typeof body.publicKey !== 'string')
          return reply(400, { error: 'ES256 PEM publicKey required' })
        try {
          pub = crypto.createPublicKey(body.publicKey)
          jwk = pub.export({ format: 'jwk' })
        } catch {
          return reply(400, { error: 'invalid public key' })
        }
        if (pub.asymmetricKeyType !== 'ec' || pub.asymmetricKeyDetails?.namedCurve !== 'prime256v1')
          return reply(400, { error: 'P-256 key required' })
        if (dev.publicKey) return reply(409, { error: 'device key already enrolled' })
        dev.publicKey = pub
        dev.kid = dev.id
        dev.publicKeyJwk = {
          kid: dev.kid,
          kty: 'EC',
          crv: 'P-256',
          use: 'sig',
          alg: 'ES256',
          x: jwk.x,
          y: jwk.y,
        }
        return reply(200, { ok: true })
      }

      // Registration: identity Bearer required; token only via callback, never
      // in this response; published only after the callback returns 2xx.
      if (method === 'POST' && p === '/api/registrations/process-challenge') {
        if (token !== sessionToken) return reply(401, { error: 'unauthorized' })
        const body = input
        if (!strictB64url(body.challengePayload))
          return reply(400, { error: 'challengePayload must be base64url JSON' })
        let challenge
        try {
          challenge = JSON.parse(Buffer.from(body.challengePayload, 'base64url').toString('utf8'))
        } catch {
          return reply(400, { error: 'malformed challenge' })
        }
        if (!isChallengeId(challenge.challengeId))
          return reply(400, { error: 'challengeId must be a UUID or 32 hex digits' })
        const appId = challenge.requesterAppId
        const requesterOrigin = origins.get(appId)
        if (!requesterOrigin)
          return reply(400, { error: 'unexpected requesterAppId' })
        const exp = Date.parse(challenge.expiresAt || '')
        if (!Number.isFinite(exp) || exp <= Date.now()) return reply(400, { error: 'challenge expired' })
        if (!Number.isFinite(Date.parse(challenge.createdAt || '')))
          return reply(400, { error: 'createdAt required' })
        const key = appId + ':' + normalizeId(challenge.challengeId)
        if (registrations.has(key)) return reply(409, { error: 'already registered' })
        let meta, callbackUrl
        try {
          const mr = await httpsRequest(new URL('/.well-known/ohpp/app-metadata', requesterOrigin))
          if (mr.status < 200 || mr.status >= 300) throw new Error('metadata status')
          meta = await mr.json()
          callbackUrl = resolveCallback(requesterOrigin, meta.endpoints?.registrationCallback)
        } catch {
          return reply(400, { error: 'requester app-metadata unavailable or callback invalid' })
        }
        if (meta.appId !== appId)
          return reply(400, { error: 'app-metadata appId mismatch' })
        const record = { appId, id: crypto.randomUUID(), accessToken: freshToken() }
        const callbackBody = {
          challengeId: challenge.challengeId,
          resolverBaseUrl: origin,
          userId,
          accessToken: record.accessToken,
          registrationId: record.id,
          createdAt: canonicalUtc(new Date()),
        }
        try {
          const cb = await httpsRequest(callbackUrl, { method: 'POST', body: callbackBody })
          if (cb.status < 200 || cb.status >= 300)
            return reply(502, { error: 'registration callback failed' })
        } catch {
          return reply(502, { error: 'registration callback failed' })
        }
        registrations.set(key, record)
        return reply(200, { status: 'registered' })
      }

      // These controls are private to this provider. The public request cannot
      // set a rule, grant authority, or submit a delegate answer.
      const forwardMatch = forwarding && p.match(/^\/api\/participation\/([^/]+)\/forward$/)
      if (forwardMatch && ['PUT', 'DELETE'].includes(method)) {
        if (token !== sessionToken) return reply(401, { error: 'owner required' })
        const rec = requests.get(forwardMatch[1])
        if (!rec) return reply(404, { error: 'not found' })
        expire(rec)
        if (rec.status !== 'pending') return reply(409, { error: 'request is not pending' })
        if (method === 'DELETE') {
          invalidateForward(rec)
          return reply(200, { ok: true })
        }
        if (rec.request.type !== 'select') return reply(400, { error: 'select request required' })
        if (rec.delegatedTo) return reply(409, { error: 'request already assigned' })
        if (!rec.forward) {
          const slot = {}
          rec.forward = slot
          slot.sending = sendForward(rec, slot)
        }
        const slot = rec.forward
        await slot.sending
        expire(rec)
        if (rec.forward !== slot) return reply(409, { error: 'grant is no longer active' })
        if (!slot.grant) return reply(502, { error: 'forwarding could not be confirmed' })
        return reply(200, slot.grant)
      }

      if (participationChoice?.automation === true && p === '/api/participation/rule' &&
          ['PUT', 'DELETE'].includes(method)) {
        if (token !== sessionToken) return reply(401, { error: 'owner required' })
        if (method === 'DELETE') {
          rule = undefined
        } else {
          const { appId, category, selectedOption } = input
          if (!origins.has(appId) || typeof category !== 'string' || !category.trim() ||
              category.length > 50 || typeof selectedOption !== 'string' || !/^[a-zA-Z0-9_-]+$/.test(selectedOption))
            return reply(400, { error: 'requester, category and choice key required' })
          rule = { appId, id: crypto.randomUUID(), category, selectedOption }
        }
        return reply(200, { ok: true })
      }

      if (delegate && method === 'GET' && p === '/api/participation/delegated') {
        if (token !== delegateToken) return reply(401, { error: 'delegate required' })
        for (const rec of requests.values()) expire(rec)
        return reply(200, [...requests.values()]
          .filter((rec) => rec.status === 'pending' && rec.delegatedTo === delegateId)
          .map(inboxItem))
      }

      const choiceMatch = delegate && p.match(/^\/api\/participation\/([^/]+)\/(delegate|answer)$/)
      if (choiceMatch) {
        const [, id, action] = choiceMatch
        const grant = action === 'delegate' && ['PUT', 'DELETE'].includes(method)
        const answer = action === 'answer' && method === 'POST'
        if (!grant && !answer) return reply(404, { error: 'not found' })
        if (token !== (grant ? sessionToken : delegateToken))
          return reply(401, { error: grant ? 'owner required' : 'delegate required' })
        const rec = requests.get(id)
        if (!rec || (answer && rec.delegatedTo !== delegateId))
          return reply(404, { error: 'not found' })
        const now = new Date()
        expire(rec, now.getTime())
        if (rec.status !== 'pending') return reply(409, { error: 'request is not pending' })
        if (grant) {
          if (method === 'PUT' && rec.forward) return reply(409, { error: 'request already assigned' })
          if (method === 'PUT' && (input?.delegateId !== delegateId || rec.request.type !== 'select'))
            return reply(400, { error: 'select request and local delegate required' })
          rec.delegatedTo = method === 'PUT' ? delegateId : undefined
          return reply(200, { ok: true })
        }

        const selectedOption = input?.selectedOption
        if (!offered(rec.request, selectedOption) || now.getTime() < Date.parse(rec.request.createdAt))
          return reply(400, { error: 'offered select option and live request required' })
        const decision = { selectedOption, timestamp: canonicalUtc(now) }
        const endpoint = { type: 'browser', id: 'web:' + rec.delegatedTo }
        const nested = attestation(rec, decision, { method: 'direct', endpoint })
        resolve(rec, attestation(rec, decision, {
          method: 'delegated', endpoint, delegatedTo: rec.delegatedTo,
          delegatedAttestation: nested, delegatedSignature: resolverSignature(canonicalBytes(nested)),
        }))
        return reply(200, { ok: true })
      }

      const statusMatch = p.match(/^\/responses\/([^/]+)\/(status|cancel)$/)
      if (statusMatch && (statusMatch[2] === 'status' ? method === 'GET' : method === 'POST')) {
        const reg = byRegistration(token)
        if (!reg) return reply(401, { error: 'unauthorized' })
        const rec = requests.get(decodeURIComponent(statusMatch[1]).toLowerCase())
        if (!rec || rec.registrationId !== reg.id || rec.appId !== reg.appId) return reply(404, { error: 'not found' })
        expire(rec)
        if (statusMatch[2] === 'cancel') {
          if (rec.status !== 'pending') return reply(409, { error: 'request is not pending' })
          rec.status = 'cancelled'
          invalidateForward(rec)
          return reply(200, { status: rec.status })
        }
        if (rec.forward?.grant) await pollForward(rec)
        const out = { requestId: rec.id, status: rec.status }
        if (rec.status === 'resolved') {
          out.attestation = rec.envelope
          const field = decisionFields[rec.request.type]
          out[field] = rec.envelope.innerAttestation.decision[field]
        }
        return reply(200, out)
      }

      if (method === 'POST' && p === '/questions') {
        const reg = byRegistration(token)
        if (!reg) return reply(401, { error: 'unauthorized' })
        let body = input
        if (body && typeof body === 'object' && 'payload' in body) {
          if (Object.keys(body).length !== 1 || typeof body.payload !== 'string')
            return reply(400, { error: 'ambiguous payload wrapper' })
          try {
            body = JSON.parse(body.payload)
          } catch {
            return reply(400, { error: 'malformed payload' })
          }
        }
        const fail = (m) => reply(400, { error: m })
        if (!body.id || !DASHED.test(body.id)) return fail('id must be a UUID')
        if (
          body.version !== version ||
          body.requester?.appId !== reg.appId ||
          body.validation?.userId !== userId
        )
          return fail('unexpected requester or user')
        if (requests.has(body.id.toLowerCase())) return reply(409, { error: 'duplicate id' })
        if (typeof body.type !== 'string' || !Object.hasOwn(decisionFields, body.type))
          return fail('unsupported request type')
        if (
          typeof body.action?.summary !== 'string' ||
          !body.action.summary ||
          body.action.summary.length > 200
        )
          return fail('action.summary required (max 200)')
        if (body.type === 'text') {
          if (body.options != null) return fail('text does not accept options')
        } else {
          if (!Array.isArray(body.options) || body.options.length < 2)
            return fail('choice requires at least 2 options')
          const seen = new Set()
          for (const o of body.options) {
            if (
              typeof o?.key !== 'string' ||
              !/^[a-zA-Z0-9_-]+$/.test(o.key) ||
              typeof o.label !== 'string' ||
              !o.label || o.freeText || seen.has(o.key)
            )
              return fail('invalid or duplicate simple option')
            seen.add(o.key)
          }
        }
        const now = new Date()
        if (
          (body.expiry != null && !(Date.parse(body.expiry) > now.getTime())) ||
          !Number.isFinite(Date.parse(body.createdAt || ''))
        )
          return fail('invalid expiry or createdAt')
        const id = body.id.toLowerCase()
        const rec = {
          id,
          appId: reg.appId,
          registrationId: reg.id,
          request: structuredClone(body),
          status: 'pending',
          expiry: body.expiry || null,
          receivedAt: canonicalUtc(now),
        }
        if (rule?.appId === reg.appId && body.type === 'select' && body.action.category === rule.category &&
            offered(body, rule.selectedOption) && now.getTime() >= Date.parse(body.createdAt)) {
          const decision = { selectedOption: rule.selectedOption, timestamp: rec.receivedAt }
          resolve(rec, attestation(rec, decision, {
            method: 'auto-approved',
            endpoint: { type: 'rule', id: rule.id },
            autoApproveRule: `Select ${rule.selectedOption} for ${rule.appId} category ${rule.category}`,
          }))
        }
        requests.set(id, rec)
        return reply(200, { requestId: id, status: rec.status })
      }

      if (method === 'GET' && p === '/api/devices/me/pending') {
        const dev = devices.get(token)
        if (!dev) return reply(401, { error: 'unauthorized' })
        for (const rec of requests.values()) expire(rec)
        return reply(200, [...requests.values()]
          .filter((rec) => rec.status === 'pending' && !rec.delegatedTo && !rec.forward)
          .map(inboxItem))
      }

      if (method === 'POST' && p === '/api/devices/me/attestations') {
        const dev = devices.get(token)
        if (!dev) return reply(401, { error: 'unauthorized' })
        if (!dev.publicKey) return reply(400, { error: 'device key not enrolled' })
        const body = input,
          fail = (m) => reply(400, { error: m })
        if (
          typeof body.attestationPayload !== 'string' ||
          typeof body.deviceSignature !== 'string' ||
          !body.requestId
        )
          return fail('requestId, attestationPayload and deviceSignature required')
        if (
          !strictB64url(body.deviceSignature) ||
          Buffer.from(body.deviceSignature, 'base64url').length !== 64
        )
          return fail('ES256 signature must be 64-byte P1363')
        let payload
        try {
          payload = JSON.parse(body.attestationPayload)
        } catch {
          return fail('attestationPayload is not JSON')
        }
        const payloadBytes = Buffer.from(body.attestationPayload, 'utf8')
        if (!verifyWith(dev.publicKey, payloadBytes, body.deviceSignature))
          return fail('device signature verification failed')
        const rec = requests.get(String(body.requestId).toLowerCase())
        if (!rec) return reply(404, { error: 'request not found' })
        if (rec.status !== 'pending' || rec.delegatedTo) return fail('request is not available to this device')
        expire(rec)
        if (rec.status === 'expired') return fail('request expired')
        if (rec.forward) return fail('request is not available to this device')
        const field = decisionFields[rec.request.type]
        if (
          !exactFields(payload, 'id', 'requestId', 'version', 'decision', 'resolution', 'issuedAt') ||
          !exactFields(payload.decision, field, 'timestamp') ||
          !exactFields(payload.resolution, 'method', 'endpoint') ||
          !exactFields(payload.resolution.endpoint, 'type', 'id') ||
          !DASHED.test(payload.id) ||
          payload.decision.timestamp !== payload.issuedAt
        )
          return fail('invalid direct payload')
        if (payload.requestId !== rec.id) return fail('requestId mismatch')
        if (payload.version !== rec.request.version) return fail('version mismatch')
        if (payload.resolution?.method !== 'direct') return fail('direct method required')
        if (payload.resolution.endpoint?.type !== 'device' || payload.resolution.endpoint?.id !== dev.id)
          return fail('endpoint must name the enrolled device')
        const answer = payload.decision[field]
        if (!validAnswer(rec.request, answer)) return fail('invalid answer for request type')
        const tsMs = Date.parse(payload.decision?.timestamp || ''),
          issMs = Date.parse(payload.issuedAt || '')
        if (!Number.isFinite(tsMs) || !Number.isFinite(issMs))
          return fail('decision.timestamp and issuedAt required')
        if (
          tsMs > Date.now() + 30000 ||
          tsMs < Date.parse(rec.request.createdAt) ||
          (rec.expiry && tsMs > Date.parse(rec.expiry))
        )
          return fail('decision outside request validity interval')
        let timestamp
        try {
          timestamp = canonicalUtc(payload.issuedAt)
        } catch {
          return fail('timestamps must be ISO UTC')
        }
        const signature = { algorithm: 'ES256', value: body.deviceSignature, keyId: dev.kid }
        const inner = attestation(rec, { [field]: answer, timestamp },
          { method: 'direct', endpoint: { type: 'device', id: dev.id } }, signature, payload.id)
        const signedInnerBytes = Buffer.from(JSON.stringify({
          payload: payloadBytes.toString('base64url'),
          signature,
          publicKeyJwk: dev.publicKeyJwk,
        }))
        resolve(rec, inner, signedInnerBytes)
        return reply(200, { ok: true, requestId: rec.id, status: 'resolved' })
      }
      return reply(404, { error: 'not found' })
    } catch {
      return reply(400, { error: 'bad request' })
    }
  }
}

async function readBody(req) {
  const chunks = []
  let length = 0
  for await (const chunk of req) {
    length += chunk.length
    if (length > 1_000_000) throw new Error('Request too large')
    chunks.push(chunk)
  }
  return length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : undefined
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const {
    ORIGIN, REQUESTER_ID, REQUESTER_ORIGIN, REQUESTER_ORIGINS, DEMO_EMAIL, DEMO_PASSWORD, TLS_CERT, TLS_KEY,
    FORWARD_RESOLVER, FORWARD_APP_ID, OHPP_SDK_URL,
  } = process.env
  let forwarding
  if (FORWARD_RESOLVER) {
    const { createForwarding } = await import('./forwarding.mjs')
    const sdk = await import(OHPP_SDK_URL)
    forwarding = createForwarding({ origin: ORIGIN, resolverUrl: FORWARD_RESOLVER, appId: FORWARD_APP_ID, sdk })
  }
  const handle = createAlternate({
    origin: ORIGIN,
    requesterId: REQUESTER_ID,
    requesterOrigin: REQUESTER_ORIGIN,
    requesterOrigins: REQUESTER_ORIGINS === undefined ? undefined : JSON.parse(REQUESTER_ORIGINS),
    email: DEMO_EMAIL,
    password: DEMO_PASSWORD,
    forwarding,
  })
  https
    .createServer({ cert: fs.readFileSync(TLS_CERT), key: fs.readFileSync(TLS_KEY) }, async (req, res) => {
      try {
        const { status, json } = await handle({
          method: req.method,
          path: new URL(req.url, ORIGIN).pathname,
          token: /^Bearer (\S+)$/i.exec(req.headers.authorization || '')?.[1],
          body: await readBody(req),
        })
        res.writeHead(status, { 'content-type': 'application/json' })
        res.end(JSON.stringify(json))
      } catch {
        res.writeHead(400)
        res.end()
      }
    })
    .listen(8443)
}
