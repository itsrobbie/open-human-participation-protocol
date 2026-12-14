// Independent alternate resolver (select-only interop fixture). Published docs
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

export function createAlternate(
  { origin, requesterId, requesterOrigin, username, password },
  request = fetch,
) {
  if (!origin || !requesterId || !requesterOrigin || !username || !password)
    throw new Error('origin, requesterId, requesterOrigin, username and password are required')
  if (new URL(origin).protocol !== 'https:') throw new Error('origin must be HTTPS')
  resolveCallback(requesterOrigin, '/') // validates HTTPS origin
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
    sessionToken = freshToken()
  const registrations = new Map() // normalizeId(challengeId) -> {id, accessToken}; published only after callback 2xx
  const devices = new Map(),
    requests = new Map() // deviceToken -> device; canonical requestId -> record (+registrationId)
  const secretEq = (a, b) => {
    const x = Buffer.from(String(a)),
      y = Buffer.from(String(b))
    return x.length === y.length && crypto.timingSafeEqual(x, y)
  }
  const byRegistration = (token) => [...registrations.values()].find((r) => r.accessToken === token)
  const expire = (rec) => {
    if (rec.status === 'pending' && rec.expiry && Date.parse(rec.expiry) <= Date.now()) rec.status = 'expired'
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
          protocolVersion: { min: '1.0', max: '1.0' },
          endpoints: {
            participate: `${origin}/questions`,
            participate_status: `${origin}/responses/{requestId}/status`,
            keys: `${origin}/keys`,
            federation: null,
          },
        })
      if (method === 'GET' && p === '/keys') return reply(200, { keys: [resolverJwk] })

      if (method === 'POST' && p === '/api/auth/login') {
        const body = input
        return body.username === username && secretEq(body.password ?? '', password)
          ? reply(200, { accessToken: sessionToken })
          : reply(401, { error: 'invalid credentials' })
      }
      if (method === 'POST' && p === '/api/users/me') {
        if (token !== sessionToken) return reply(401, { error: 'unauthorized' })

        return reply(200, { id: userId, userId, username })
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
        if (challenge.requesterAppId !== requesterId)
          return reply(400, { error: 'unexpected requesterAppId' })
        const exp = Date.parse(challenge.expiresAt || '')
        if (!Number.isFinite(exp) || exp <= Date.now()) return reply(400, { error: 'challenge expired' })
        if (!Number.isFinite(Date.parse(challenge.createdAt || '')))
          return reply(400, { error: 'createdAt required' })
        const key = normalizeId(challenge.challengeId)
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
        if (meta.appId !== requesterId || meta.appId !== challenge.requesterAppId)
          return reply(400, { error: 'app-metadata appId mismatch' })
        const record = { id: crypto.randomUUID(), accessToken: freshToken() }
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

      const statusMatch = p.match(/^\/responses\/([^/]+)\/status$/)
      if (method === 'GET' && statusMatch) {
        const reg = byRegistration(token)
        if (!reg) return reply(401, { error: 'unauthorized' })
        const rec = requests.get(decodeURIComponent(statusMatch[1]).toLowerCase())
        if (!rec || rec.registrationId !== reg.id) return reply(404, { error: 'not found' }) // bound to requesting registration
        expire(rec)
        const out = { requestId: rec.id, status: rec.status }
        if (rec.status === 'resolved') {
          out.attestation = rec.envelope
          out.selectedOption = rec.envelope.innerAttestation.decision.selectedOption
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
        if (requests.has(body.id.toLowerCase())) return reply(409, { error: 'duplicate id' })
        if (
          body.version !== '1.0' ||
          body.requester?.appId !== requesterId ||
          body.validation?.userId !== userId
        )
          return fail('unexpected requester or user')
        if (body.type !== 'select' || !Array.isArray(body.options) || body.options.some((o) => o.freeText))
          return fail('select-only fixture')
        if (
          typeof body.action?.summary !== 'string' ||
          !body.action.summary ||
          body.action.summary.length > 200
        )
          return fail('action.summary required (max 200)')
        if (!Array.isArray(body.options) || body.options.length < 2)
          return fail('select requires at least 2 options')
        const seen = new Set()
        for (const o of body.options) {
          if (
            typeof o.key !== 'string' ||
            !/^[a-zA-Z0-9_-]+$/.test(o.key) ||
            typeof o.label !== 'string' ||
            !o.label ||
            seen.has(o.key)
          )
            return fail('invalid or duplicate option')
          seen.add(o.key)
        }
        if (
          (body.expiry && !(Date.parse(body.expiry) > Date.now())) ||
          !Number.isFinite(Date.parse(body.createdAt || ''))
        )
          return fail('invalid expiry or createdAt')
        const id = body.id.toLowerCase()
        requests.set(id, {
          id,
          registrationId: reg.id,
          status: 'pending',
          summary: body.action.summary,
          options: body.options.map((o) => ({ key: o.key, label: o.label })),
          expiry: body.expiry || null,
          receivedAt: canonicalUtc(new Date()),
          createdAt: body.createdAt,
          envelope: null,
        })
        return reply(200, { requestId: id, status: 'pending' })
      }

      if (method === 'GET' && p === '/api/devices/me/pending') {
        const dev = devices.get(token)
        if (!dev) return reply(401, { error: 'unauthorized' })
        for (const rec of requests.values()) expire(rec)
        return reply(
          200,
          [...requests.values()]
            .filter((r) => r.status === 'pending')
            .map((r) => ({
              requestId: r.id,
              appId: requesterId,
              summary: r.summary,
              type: 'select',
              options: r.options,
              expiry: r.expiry,
              receivedAt: r.receivedAt,
            })),
        )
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
        if (rec.status !== 'pending') return fail('request is not pending')
        if (rec.expiry && Date.parse(rec.expiry) <= Date.now()) {
          rec.status = 'expired'
          return fail('request expired')
        }
        if (
          !exactFields(payload, 'id', 'requestId', 'version', 'decision', 'resolution', 'issuedAt') ||
          !exactFields(payload.decision, 'selectedOption', 'timestamp') ||
          !exactFields(payload.resolution, 'method', 'endpoint') ||
          !exactFields(payload.resolution.endpoint, 'type', 'id') ||
          !DASHED.test(payload.id) ||
          payload.decision.timestamp !== payload.issuedAt
        )
          return fail('invalid direct select payload')
        if (payload.requestId !== rec.id) return fail('requestId mismatch')
        if (payload.version !== '1.0') return fail('version must be 1.0')
        if (payload.resolution?.method !== 'direct') return fail('direct method required')
        if (payload.resolution.endpoint?.type !== 'device' || payload.resolution.endpoint?.id !== dev.id)
          return fail('endpoint must name the enrolled device')
        const sel = payload.decision?.selectedOption
        if (!rec.options.some((o) => o.key === sel)) return fail('selectedOption is not an allowed option')
        const tsMs = Date.parse(payload.decision?.timestamp || ''),
          issMs = Date.parse(payload.issuedAt || '')
        if (!Number.isFinite(tsMs) || !Number.isFinite(issMs))
          return fail('decision.timestamp and issuedAt required')
        if (
          tsMs > Date.now() + 30000 ||
          tsMs < Date.parse(rec.createdAt) ||
          (rec.expiry && tsMs > Date.parse(rec.expiry))
        )
          return fail('decision outside request validity interval')
        let decisionTs, issuedAt
        try {
          decisionTs = canonicalUtc(payload.decision.timestamp)
          issuedAt = canonicalUtc(payload.issuedAt)
        } catch {
          return fail('timestamps must be ISO UTC')
        }
        // Build the model in wire order. Only the compact inner copy is reserialized.
        // Preserve the original device bytes in signedInner.
        const inner = {
          id: payload.id,
          requestId: rec.id,
          version: '1.0',
          decision: { selectedOption: sel, timestamp: decisionTs },
          resolution: { method: 'direct', endpoint: { type: 'device', id: dev.id } },
          signature: { algorithm: 'ES256', value: body.deviceSignature, keyId: dev.kid },
          issuedAt,
        }
        const signedInnerBytes = Buffer.from(
          JSON.stringify({
            payload: payloadBytes.toString('base64url'),
            signature: { algorithm: 'ES256', value: body.deviceSignature, keyId: dev.kid },
            publicKeyJwk: dev.publicKeyJwk,
          }),
          'utf8',
        )
        rec.status = 'resolved'
        rec.envelope = {
          innerAttestation: inner,
          outerSignature: {
            algorithm: 'ES256',
            keyId: resolverJwk.kid,
            value: signWith(resolverPriv, Buffer.from(JSON.stringify(inner), 'utf8')),
          },
          issuedAt,
          deviceAttestation: {
            signedInner: signedInnerBytes.toString('base64url'),
            outerSignature: {
              algorithm: 'ES256',
              keyId: resolverJwk.kid,
              value: signWith(resolverPriv, signedInnerBytes),
            },
          },
        }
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
  const { ORIGIN, REQUESTER_ID, REQUESTER_ORIGIN, DEMO_USERNAME, DEMO_PASSWORD, TLS_CERT, TLS_KEY } =
    process.env
  const handle = createAlternate({
    origin: ORIGIN,
    requesterId: REQUESTER_ID,
    requesterOrigin: REQUESTER_ORIGIN,
    username: DEMO_USERNAME,
    password: DEMO_PASSWORD,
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
