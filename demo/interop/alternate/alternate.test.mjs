import test from 'node:test'
import assert from 'node:assert/strict'
import crypto from 'node:crypto'
import {
  createAlternate,
  canonicalUtc,
  isChallengeId,
  normalizeId,
  publicKeyId,
  resolveCallback,
} from './alternate.mjs'

test('canonicalUtc preserves up to 7 digits, trims zeros, converts offsets', () => {
  assert.equal(canonicalUtc('2026-01-02T03:04:05.1234567Z'), '2026-01-02T03:04:05.1234567+00:00')
  assert.equal(canonicalUtc('2026-01-02T03:04:05.1234000Z'), '2026-01-02T03:04:05.1234+00:00')
  assert.equal(canonicalUtc('2026-01-02T03:04:05.0000001Z'), '2026-01-02T03:04:05.0000001+00:00')
  assert.equal(canonicalUtc('2026-01-02T03:04:05Z'), '2026-01-02T03:04:05+00:00')
  assert.equal(canonicalUtc('2026-01-02T05:04:05+02:00'), '2026-01-02T03:04:05+00:00')
  assert.equal(canonicalUtc(new Date('2026-01-02T03:04:05.120Z')), '2026-01-02T03:04:05.12+00:00')
  assert.throws(() => canonicalUtc('not-a-date'))
})
test('challenge ids accept dashed UUID and 32 hex digits', () => {
  assert.ok(isChallengeId('123e4567-e89b-12d3-a456-426614174000'))
  assert.ok(isChallengeId('123E4567E89B12D3A456426614174000'))
  assert.ok(!isChallengeId('123e4567e89b12d3'))
  assert.ok(!isChallengeId('zz'))
  assert.ok(!isChallengeId(42))
  assert.equal(normalizeId('123E4567-E89B-12D3-A456-426614174000'), '123e4567e89b12d3a456426614174000')
})
test('publicKeyId is derived from the public key', () => {
  const { publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' })
  const jwk = publicKey.export({ format: 'jwk' })
  assert.equal(publicKeyId(jwk), publicKeyId({ ...jwk, d: 'ignored' }))
  assert.match(publicKeyId(jwk), /^[A-Za-z0-9_-]{43}$/)
})
test('registration callback must be same-origin HTTPS', () => {
  assert.equal(resolveCallback('https://insurance.test:8443', '/cb').href, 'https://insurance.test:8443/cb')
  assert.throws(() => resolveCallback('http://insurance.test:8443', '/cb'))
  assert.throws(() => resolveCallback('https://insurance.test:8443', 'https://evil.test/cb'))
  assert.throws(() => resolveCallback('https://insurance.test:8443', ''))
})

const verify = (bytes, jwk, sigB64) =>
  crypto.verify(
    'sha256',
    Buffer.isBuffer(bytes) ? bytes : Buffer.from(bytes, 'utf8'),
    { key: crypto.createPublicKey({ key: jwk, format: 'jwk' }), dsaEncoding: 'ieee-p1363' },
    Buffer.from(sigB64, 'base64url'),
  )

test('registration binds the response and its signatures to the enrolled endpoint', async () => {
  const RID = 'service.test'
  const { publicKey, privateKey: devicePriv } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' })
  const devicePubPem = publicKey.export({ format: 'pem', type: 'spki' })
  let callbackBody
  const req = createAlternate(
    {
      origin: 'https://alternate.test',
      requesterId: RID,
      requesterOrigin: 'https://service.test',
      username: 'u',
      password: 'p',
    },
    async (url, init) => {
      if (url.pathname === '/.well-known/ohpp/app-metadata')
        return Response.json({ appId: RID, endpoints: { registrationCallback: '/cb' } })
      assert.equal(url.href, 'https://service.test/cb')
      callbackBody = JSON.parse(init.body)
      return new Response(null, { status: 204 })
    },
  )
  const login = await req({
    method: 'POST',
    path: '/api/auth/login',
    body: { username: 'u', password: 'p' },
  })
  assert.equal(login.status, 200)
  const session = login.json.accessToken
  const userId = (await req({ method: 'POST', path: '/api/users/me', token: session, body: {} })).json.id
  const dev = await req({
    method: 'POST',
    path: '/api/devices',
    token: session,
    body: { name: 'cli', deviceType: 'cli' },
  })
  assert.equal(dev.status, 201)
  const deviceId = dev.json.id,
    deviceToken = dev.json.deviceToken
  assert.equal(
    (
      await req({
        method: 'POST',
        path: '/api/devices/me/keys',
        token: deviceToken,
        body: { publicKey: devicePubPem, algorithm: 'ES256' },
      })
    ).status,
    200,
  )
  assert.equal(
    (
      await req({
        method: 'POST',
        path: '/api/devices/me/keys',
        token: deviceToken,
        body: { publicKey: devicePubPem, algorithm: 'ES256' },
      })
    ).status,
    409,
    'enrolled key cannot be overwritten',
  )

  const challenge = {
    challengeId: crypto.randomUUID().replace(/-/g, ''),
    requesterAppId: RID,
    expiresAt: new Date(Date.now() + 300000).toISOString(),
    createdAt: new Date().toISOString(),
  }
  const payload = Buffer.from(JSON.stringify(challenge)).toString('base64url')
  assert.equal(
    (
      await req({
        method: 'POST',
        path: '/api/registrations/process-challenge',
        body: { challengePayload: payload },
      })
    ).status,
    401,
    'identity Bearer required',
  )
  const reg = await req({
    method: 'POST',
    path: '/api/registrations/process-challenge',
    token: session,
    body: { challengePayload: payload },
  })
  assert.equal(reg.status, 200)
  assert.equal(reg.json.accessToken, undefined, 'token never returned to client')
  assert.equal(callbackBody.challengeId, challenge.challengeId)
  assert.ok(callbackBody.accessToken)
  assert.equal(callbackBody.userId, userId)
  const regToken = callbackBody.accessToken

  const id = crypto.randomUUID()
  const mkReq = {
    id,
    version: '1.0',
    requester: { appId: RID },
    validation: { userId },
    type: 'select',
    action: { summary: 'Approve?' },
    options: [
      { key: 'approve', label: 'Approve' },
      { key: 'decline', label: 'Decline' },
    ],
    expiry: new Date(Date.now() + 300000).toISOString(),
    createdAt: new Date().toISOString(),
  }
  assert.equal((await req({ method: 'POST', path: '/questions', token: regToken, body: mkReq })).status, 200)
  assert.equal((await req({ path: `/responses/${id}/status`, token: 'wrong' })).status, 401)

  const ts = new Date().toISOString()
  const obj = {
    id: crypto.randomUUID(),
    requestId: id,
    version: '1.0',
    decision: { selectedOption: 'approve', timestamp: ts },
    resolution: { method: 'direct', endpoint: { type: 'device', id: deviceId } },
    issuedAt: ts,
  }
  // A correctly signed but ambiguous decision must leave the request pending.
  const conflicting = JSON.stringify({ ...obj, decision: { ...obj.decision, value: 'decline' } })
  const otherSignature = crypto
    .sign('sha256', Buffer.from(conflicting), { key: devicePriv, dsaEncoding: 'ieee-p1363' })
    .toString('base64url')
  assert.equal(
    (
      await req({
        method: 'POST',
        path: '/api/devices/me/attestations',
        token: deviceToken,
        body: { requestId: id, attestationPayload: conflicting, deviceSignature: otherSignature },
      })
    ).status,
    400,
  )
  const s = JSON.stringify(obj)
  const sig = crypto
    .sign('sha256', Buffer.from(s, 'utf8'), { key: devicePriv, dsaEncoding: 'ieee-p1363' })
    .toString('base64url')
  assert.equal(
    (
      await req({
        method: 'POST',
        path: '/api/devices/me/attestations',
        token: deviceToken,
        body: { requestId: id, attestationPayload: s, deviceSignature: sig },
      })
    ).status,
    200,
  )

  const status = await req({ path: `/responses/${id}/status`, token: regToken })
  assert.equal(status.status, 200)
  assert.equal(status.json.status, 'resolved')
  const env = status.json.attestation
  const jwks = await req({ path: '/keys' })
  const resolverJwk = jwks.json.keys.find((k) => k.kid === env.outerSignature.keyId)
  assert.equal(resolverJwk.kid, publicKeyId(resolverJwk))
  assert.ok(verify(JSON.stringify(env.innerAttestation), resolverJwk, env.outerSignature.value))
  assert.match(env.innerAttestation.issuedAt, /\+00:00$/)
  const signedInner = JSON.parse(Buffer.from(env.deviceAttestation.signedInner, 'base64url').toString('utf8'))
  assert.ok(
    verify(
      Buffer.from(env.deviceAttestation.signedInner, 'base64url'),
      resolverJwk,
      env.deviceAttestation.outerSignature.value,
    ),
  )
  assert.ok(
    verify(
      Buffer.from(signedInner.payload, 'base64url'),
      signedInner.publicKeyJwk,
      signedInner.signature.value,
    ),
  )
  assert.equal(env.innerAttestation.signature.keyId, signedInner.publicKeyJwk.kid)
  assert.equal(signedInner.publicKeyJwk.kid, deviceId, 'enrolled endpoint must identify the device key')
})
