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

const owner = { username: 'owner', password: 'synthetic-owner' }
const delegate = { username: 'delegate', password: 'synthetic-delegate' }
const appId = 'requester.test'
const options = [{ key: 'blue', label: 'Blue' }, { key: 'green', label: 'Green' }]

async function fixture(withChoice = false) {
  let callback
  // Keep the synthetic callback token out of test output.
  const resolver = createAlternate(
    {
      origin: 'https://alternate.test', requesterId: appId, requesterOrigin: 'https://requester.test',
      ...owner, ...(withChoice ? { participationChoice: { automation: true, delegate } } : {}),
    },
    async (url, init) => {
      if (url.pathname === '/.well-known/ohpp/app-metadata')
        return Response.json({ appId, endpoints: { registrationCallback: '/callback' } })
      callback = JSON.parse(init.body)
      return new Response(null, { status: 204 })
    },
  )
  const call = (path, token, body, method = body === undefined ? 'GET' : 'POST') =>
    resolver({ path, token, body, method })
  const login = async (credentials) => (await call('/api/auth/login', undefined, credentials)).json.accessToken
  const ownerToken = await login(owner)
  const register = async () => {
    const challengePayload = Buffer.from(JSON.stringify({
      challengeId: crypto.randomUUID(), requesterAppId: appId,
      createdAt: new Date().toISOString(), expiresAt: new Date(Date.now() + 60_000).toISOString(),
    })).toString('base64url')
    assert.equal((await call('/api/registrations/process-challenge', ownerToken, { challengePayload })).status, 200)
    return callback
  }
  const { userId, accessToken } = await register()
  const metadata = (await call('/.well-known/ohpp/metadata')).json
  const question = (type = 'select', category = 'manual') => ({
    id: crypto.randomUUID(), version: '1.0', requester: { appId }, validation: { userId },
    action: { summary: 'Choose a colour', category }, type,
    ...(type === 'text' ? {} : { options }),
    createdAt: new Date().toISOString(),
  })
  const statusPath = (id) => new URL(metadata.endpoints.participate_status.replace('{requestId}', id)).pathname
  const submit = (q) => call(new URL(metadata.endpoints.participate).pathname, accessToken, q)
  const status = async (q) => (await call(statusPath(q.id), accessToken)).json
  const device = async () => {
    const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' })
    const { id, deviceToken } = (await call('/api/devices', ownerToken, { name: 'test' })).json
    assert.equal((await call('/api/devices/me/keys', deviceToken, {
      algorithm: 'ES256', publicKey: publicKey.export({ format: 'pem', type: 'spki' }),
    })).status, 200)
    return {
      inbox: async () => (await call('/api/devices/me/pending', deviceToken)).json,
      answer: async (q, decision) => {
        const timestamp = new Date().toISOString()
        const attestationPayload = JSON.stringify({
          id: crypto.randomUUID(), requestId: q.id, version: q.version, decision: { timestamp, ...decision },
          resolution: { method: 'direct', endpoint: { type: 'device', id } }, issuedAt: timestamp,
        })
        const deviceSignature = crypto.sign('sha256', Buffer.from(attestationPayload), {
          key: privateKey, dsaEncoding: 'ieee-p1363',
        }).toString('base64url')
        const result = await call('/api/devices/me/attestations', deviceToken, {
          requestId: q.id, attestationPayload, deviceSignature,
        })
        return { ...result, attestationPayload }
      },
    }
  }
  return { call, login, register, ownerToken, accessToken, question, statusPath, submit, status, device }
}

test('multiselect admits only a nonempty set of offered keys', async () => {
  const f = await fixture()
  const q = f.question('multiselect')
  assert.equal((await f.submit(q)).status, 200)
  const device = await f.device()
  for (const selectedOptions of [[], ['blue', 'blue'], ['blue', 'unknown']])
    assert.equal((await device.answer(q, { selectedOptions })).status, 400)
  const selectedOptions = ['blue', 'green']
  assert.equal((await device.answer(q, { selectedOptions })).status, 200)
  assert.deepEqual((await f.status(q)).attestation.innerAttestation.decision.selectedOptions, selectedOptions)
})

test('text inbox preserves request metadata and signed evidence preserves original UTF-8 bytes', async () => {
  const f = await fixture()
  const q = f.question('text')
  Object.assign(q.action, { description: 'A **short** label', rationale: 'For a sample' })
  Object.assign(q, {
    transaction: { id: crypto.randomUUID(), label: 'Sample' }, placeholder: 'Label', masked: true,
    keyboard: 'default', inputValidation: { required: true },
  })
  assert.equal((await f.submit(q)).status, 200)
  const device = await f.device()
  const [item] = await device.inbox()
  for (const key of ['type', 'transaction', 'placeholder', 'masked', 'keyboard', 'inputValidation'])
    assert.deepEqual(item[key], q[key])
  for (const key of ['summary', 'description', 'rationale', 'category'])
    assert.deepEqual(item[key], q.action[key])
  assert.equal((await device.answer(q, { value: 42 })).status, 400)
  const answer = await device.answer(q, { value: 'café' })
  assert.equal(answer.status, 200)
  const { attestation } = await f.status(q)
  assert.equal(attestation.innerAttestation.decision.value, 'café')
  const proof = JSON.parse(Buffer.from(attestation.deviceAttestation.signedInner, 'base64url').toString('utf8'))
  assert.equal(Buffer.from(proof.payload, 'base64url').toString('utf8'), answer.attestationPayload)
})

test('automation is opt-in, limited to the owner rule scope and removable', async () => {
  const path = '/api/participation/rule'
  const rule = { appId, category: 'routine', selectedOption: 'green' }
  const regular = await fixture()
  assert.equal((await regular.call(path, regular.ownerToken, rule, 'PUT')).status, 404)
  const f = await fixture(true)
  const delegateToken = await f.login(delegate)
  assert.equal((await f.call(path, f.ownerToken, rule, 'PUT')).status, 200)
  assert.equal((await f.call(path, delegateToken, undefined, 'DELETE')).status, 401)
  const other = f.question()
  assert.equal((await f.submit(other)).json.status, 'pending')
  const unavailable = { ...f.question('select', 'routine'), options: [options[0], { key: 'red', label: 'Red' }] }
  assert.equal((await f.submit(unavailable)).json.status, 'pending')
  const q = f.question('select', 'routine')
  await f.submit(q)
  const { attestation } = await f.status(q)
  assert.deepEqual(attestation.innerAttestation.decision.selectedOption, rule.selectedOption)
  assert.equal(attestation.innerAttestation.resolution.method, 'auto-approved')
  assert.match(attestation.innerAttestation.resolution.autoApproveRule, /routine/)
  assert.equal(attestation.deviceAttestation, undefined)
  assert.equal((await f.call(path, f.ownerToken, undefined, 'DELETE')).status, 200)
  assert.equal((await f.submit(f.question('select', 'routine'))).json.status, 'pending')
})

test('only the distinct authorised delegate can answer a granted select request', async () => {
  const f = await fixture(true)
  const token = await f.login(delegate)
  const { id: delegateId } = (await f.call('/api/users/me', token, {})).json
  const q = f.question()
  await f.submit(q)
  const path = '/api/participation/' + q.id
  const grant = () => f.call(path + '/delegate', f.ownerToken, { delegateId }, 'PUT')
  const answer = (actor, selectedOption = 'blue') => f.call(path + '/answer', actor, { selectedOption })
  assert.equal((await answer(token)).status, 404)
  assert.equal((await f.call(path + '/delegate', token, { delegateId }, 'PUT')).status, 401)
  assert.equal((await grant()).status, 200)
  const device = await f.device()
  assert.deepEqual(await device.inbox(), [])
  assert.equal((await device.answer(q, { selectedOption: 'blue' })).status, 400)
  assert.equal((await answer(f.ownerToken)).status, 401)
  assert.equal((await answer(token, 'unknown')).status, 400)
  assert.equal((await f.call(path + '/delegate', f.ownerToken, undefined, 'DELETE')).status, 200)
  assert.equal((await answer(token)).status, 404)
  assert.equal((await grant()).status, 200)
  assert.equal((await answer(token)).status, 200)
  const { attestation } = await f.status(q)
  const { resolution, decision } = attestation.innerAttestation
  assert.equal(resolution.method, 'delegated')
  assert.equal(resolution.delegatedTo, delegateId)
  assert.equal(resolution.delegatedAttestation.resolution.method, 'direct')
  assert.deepEqual(resolution.delegatedAttestation.decision, decision)
  assert.equal(attestation.deviceAttestation, undefined)
})

test('cancellation uses the discovered final segment and remains registration-bound', async () => {
  const f = await fixture()
  const q = f.question()
  await f.submit(q)
  const path = f.statusPath(q.id).replace(/\/status$/, '/cancel')
  const foreign = await f.register()
  assert.equal((await f.call(path, foreign.accessToken, undefined, 'POST')).status, 404)
  assert.equal((await f.call(path, f.accessToken, undefined, 'POST')).status, 200)
  assert.equal((await f.status(q)).status, 'cancelled')
  assert.equal((await f.call(path, f.accessToken, undefined, 'POST')).status, 409)
})
