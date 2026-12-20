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
      email: 'u@example.test',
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
  for (const body of [
    { username: 'u@example.test', password: 'p' },
    { email: 'u@example.test', username: 'u', password: 'p' },
  ]) {
    assert.equal((await req({ method: 'POST', path: '/api/auth/login', body })).status, 401)
  }
  const login = await req({
    method: 'POST',
    path: '/api/auth/login',
    body: { email: 'u@example.test', password: 'p' },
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

const owner = { email: 'owner@example.test', password: 'synthetic-owner' }
const delegate = { email: 'delegate@example.test', password: 'synthetic-delegate' }
const appId = 'requester.test'
const options = [{ key: 'blue', label: 'Blue' }, { key: 'green', label: 'Green' }]

async function fixture(withChoice = false, forwarding, requesterOrigins) {
  let callback
  // Keep the synthetic callback token out of test output.
  const resolver = createAlternate(
    {
      origin: 'https://alternate.test',
      ...(requesterOrigins ? { requesterOrigins } : { requesterId: appId, requesterOrigin: 'https://requester.test' }),
      ...owner, forwarding, ...(withChoice ? { participationChoice: { automation: true, delegate } } : {}),
    },
    async (url, init) => {
      const identity = requesterOrigins
        ? Object.keys(requesterOrigins).find((id) => requesterOrigins[id] === url.origin)
        : appId
      if (url.pathname === '/.well-known/ohpp/app-metadata')
        return Response.json({ appId: identity, endpoints: { registrationCallback: '/callback' } })
      assert.equal(url.origin, requesterOrigins?.[expectedApp] ?? 'https://requester.test')
      callback = JSON.parse(init.body)
      return new Response(null, { status: 204 })
    },
  )
  const call = (path, token, body, method = body === undefined ? 'GET' : 'POST') =>
    resolver({ path, token, body, method })
  const login = async (credentials) => (await call('/api/auth/login', undefined, credentials)).json.accessToken
  const ownerToken = await login(owner)
  let expectedApp
  const register = async (requesterAppId = appId, challengeId = crypto.randomUUID(), expectedStatus = 200) => {
    expectedApp = requesterAppId
    const challengePayload = Buffer.from(JSON.stringify({
      challengeId, requesterAppId,
      createdAt: new Date().toISOString(), expiresAt: new Date(Date.now() + 60_000).toISOString(),
    })).toString('base64url')
    assert.equal((await call('/api/registrations/process-challenge', ownerToken, { challengePayload })).status, expectedStatus)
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

const remoteResolver = 'https://delegate.test:8443'
const challengePath = '/api/forwarding/challenge'
const forwardPath = (q) => `/api/participation/${q.id}/forward`
const grantForwarding = (f, q) => f.call(forwardPath(q), f.ownerToken, {}, 'PUT')
const withdrawForwarding = (f, q) => f.call(forwardPath(q), f.ownerToken, undefined, 'DELETE')
const cancelParent = (f, q) => f.call(f.statusPath(q.id).replace(/\/status$/, '/cancel'), f.accessToken, {}, 'POST')
const remoteGrant = () => ({
  resolverUrl: remoteResolver, requestId: crypto.randomUUID(), delegatedTo: 'synthetic-remote-user',
})

function deferred() {
  let resolve
  const promise = new Promise((complete) => { resolve = complete })
  return { promise, resolve }
}

function stubForwarding(overrides) {
  return {
    metadata: { appId: 'alternate.test', endpoints: { registrationCallback: '/ohpp/registration-callback' } },
    challenge: () => Buffer.from('{}').toString('base64url'),
    accept: async () => false,
    send: async () => remoteGrant(),
    poll: async () => null,
    cancel: async () => {},
    ...overrides,
  }
}

function childReceipt(grant, timestamp = canonicalUtc(new Date())) {
  return {
    innerAttestation: {
      id: crypto.randomUUID(), requestId: grant.requestId, version: '1.0',
      decision: { selectedOption: 'blue', timestamp },
      resolution: { method: 'direct', endpoint: { type: 'browser', id: `web:${grant.delegatedTo}` } },
      signature: { algorithm: 'ES256', value: 'synthetic-browser-signature', keyId: `web:${grant.delegatedTo}` },
      issuedAt: timestamp,
    },
    outerSignature: { algorithm: 'ES256', value: 'synthetic-remote-signature', keyId: 'synthetic-remote-key' },
    issuedAt: canonicalUtc(new Date()),
  }
}

test('forwarding setup is opt-in and only the owner can create a challenge', async () => {
  const metadataPath = '/.well-known/ohpp/app-metadata'
  const callbackPath = '/ohpp/registration-callback'
  const disabled = await fixture()
  assert.equal((await disabled.call(challengePath, disabled.ownerToken, {})).status, 404)
  assert.equal((await disabled.call(metadataPath)).status, 404)
  assert.equal((await disabled.call(callbackPath, undefined, {})).status, 404)
  const rejected = { challengeId: crypto.randomUUID() }
  const accepted = { challengeId: crypto.randomUUID() }
  let challenges = 0
  const calls = []
  const forwarding = stubForwarding({
    challenge: () => { challenges++; return 'e30' },
    accept: async (body) => { calls.push(body); return body === accepted },
  })
  const f = await fixture(true, forwarding)
  assert.equal((await f.call(challengePath, await f.login(delegate), {})).status, 401)
  assert.equal(challenges, 0)
  assert.deepEqual(await f.call(challengePath, f.ownerToken, {}), { status: 200, json: { challengePayload: 'e30' } })
  assert.deepEqual((await f.call(metadataPath)).json, forwarding.metadata)
  assert.equal((await f.call(callbackPath, undefined, rejected)).status, 400)
  assert.equal((await f.call(callbackPath, undefined, accepted)).status, 200)
  assert.deepEqual(calls, [rejected, accepted])
})

test('only a pending unassigned select is forwarded, once, while local paths are excluded', async () => {
  const sending = deferred()
  const started = deferred()
  const child = remoteGrant()
  const sent = []
  const f = await fixture(true, stubForwarding({
    send: async (parent) => { sent.push(parent); started.resolve(); return sending.promise },
  }))
  const delegateToken = await f.login(delegate)
  const { id: delegateId } = (await f.call('/api/users/me', delegateToken, {})).json
  const q = { ...f.question(), expiry: new Date(Date.now() + 60_000).toISOString() }
  Object.assign(q.action, { description: 'A **sample** choice', rationale: 'For the demo' })
  await f.submit(q)
  assert.equal((await f.call(forwardPath(q), delegateToken, {}, 'PUT')).status, 401)
  assert.equal((await f.call(forwardPath(q), delegateToken, undefined, 'DELETE')).status, 401)
  const text = f.question('text')
  await f.submit(text)
  assert.equal((await grantForwarding(f, text)).status, 400)
  await f.call('/api/participation/rule', f.ownerToken, { appId, category: 'routine', selectedOption: 'blue' }, 'PUT')
  const automatic = f.question('select', 'routine')
  assert.equal((await f.submit(automatic)).json.status, 'resolved')
  assert.equal((await grantForwarding(f, automatic)).status, 409)
  const localPath = `/api/participation/${q.id}/delegate`
  assert.equal((await f.call(localPath, f.ownerToken, { delegateId }, 'PUT')).status, 200)
  assert.equal((await grantForwarding(f, q)).status, 409)
  await f.call(localPath, f.ownerToken, undefined, 'DELETE')
  assert.equal(sent.length, 0)
  const pending = grantForwarding(f, q)
  await Promise.race([started.promise, pending.then(() => assert.fail('grant ended before dispatch'))])
  const repeat = grantForwarding(f, q)
  const device = await f.device()
  assert.ok(!(await device.inbox()).some((item) => item.requestId === q.id))
  assert.equal((await device.answer(q, { selectedOption: 'blue' })).status, 400)
  assert.equal((await f.call(localPath, f.ownerToken, { delegateId }, 'PUT')).status, 409)
  sending.resolve(child)
  for (const result of [await pending, await repeat, await grantForwarding(f, q)])
    assert.deepEqual(result, { status: 200, json: child })
  assert.equal(sent.length, 1)
  assert.deepEqual(sent[0].action, q.action)
  assert.deepEqual(sent[0].options, q.options)
  assert.equal(sent[0].expiry, q.expiry)
  assert.equal(sent[0].validation, undefined)
  assert.equal(sent[0].requester, undefined)
})

test('uncertain send holds the slot until withdrawal, and cancellation during send disposes of the late child', async () => {
  const sending = deferred()
  const started = deferred()
  const uncertain = remoteGrant()
  const child = remoteGrant()
  const cancellations = []
  let attempts = 0
  let polls = 0
  const f = await fixture(false, stubForwarding({
    send: async (_parent, onPrepared) => {
      const first = ++attempts === 1
      onPrepared?.(first ? uncertain : child)
      if (first) throw new Error('synthetic uncertainty')
      started.resolve()
      return sending.promise
    },
    poll: async () => { polls++; return childReceipt(uncertain) },
    cancel: async (grant) => { cancellations.push(grant); throw new Error('synthetic cancellation failure') },
  }))
  const q = f.question()
  await f.submit(q)
  assert.equal((await grantForwarding(f, q)).status, 502)
  assert.equal((await grantForwarding(f, q)).status, 502)
  assert.equal(attempts, 1)
  assert.deepEqual(await f.status(q), { requestId: q.id, status: 'pending' })
  assert.equal(polls, 0)
  assert.equal((await withdrawForwarding(f, q)).status, 200)
  assert.deepEqual(cancellations, [uncertain])
  const device = await f.device()
  assert.deepEqual((await device.inbox()).map((item) => item.requestId), [q.id])
  const pending = grantForwarding(f, q)
  await Promise.race([started.promise, pending.then(() => assert.fail('grant ended before dispatch'))])
  assert.equal((await cancelParent(f, q)).status, 200)
  assert.deepEqual(cancellations, [uncertain])
  sending.resolve(child)
  assert.equal((await pending).status, 409)
  assert.deepEqual(cancellations, [uncertain, child])
  assert.equal(attempts, 2)
  assert.deepEqual(await f.status(q), { requestId: q.id, status: 'cancelled' })
})

test('withdrawal invalidates the old poll before reassigning a fresh child', async () => {
  const oldAnswer = deferred()
  const polling = deferred()
  const patches = [remoteGrant(), remoteGrant()]
  const cancellations = []
  const f = await fixture(false, stubForwarding({
    send: async () => patches.shift(),
    poll: async () => { polling.resolve(); return oldAnswer.promise },
    cancel: async (grant) => { cancellations.push(grant) },
  }))
  const q = f.question()
  await f.submit(q)
  const first = (await grantForwarding(f, q)).json
  const oldPoll = f.status(q)
  await Promise.race([polling.promise, oldPoll.then(() => assert.fail('status ended before poll'))])
  assert.equal((await withdrawForwarding(f, q)).status, 200)
  assert.deepEqual(cancellations, [first])
  const second = (await grantForwarding(f, q)).json
  assert.notEqual(second.requestId, first.requestId)
  oldAnswer.resolve(childReceipt(first))
  assert.deepEqual(await oldPoll, { requestId: q.id, status: 'pending' })
})

test('a child reply cannot win a poll that crosses the parent deadline or cancellation', async (t) => {
  t.mock.timers.enable({ apis: ['Date'], now: Date.UTC(2026, 11, 17) })
  for (const boundary of ['expiry', 'cancel']) {
    const answer = deferred()
    const polling = deferred()
    const cancellations = []
    const f = await fixture(false, stubForwarding({
      poll: async () => { polling.resolve(); return answer.promise },
      cancel: async (grant) => { cancellations.push(grant) },
    }))
    const q = { ...f.question(), expiry: new Date(Date.now() + 1000).toISOString() }
    await f.submit(q)
    const child = (await grantForwarding(f, q)).json
    const receipt = childReceipt(child)
    const status = f.status(q)
    await Promise.race([polling.promise, status.then(() => assert.fail('status ended before poll'))])
    if (boundary === 'expiry') t.mock.timers.tick(1000)
    else assert.equal((await cancelParent(f, q)).status, 200)
    answer.resolve(receipt)
    assert.deepEqual(await status, { requestId: q.id, status: boundary === 'expiry' ? 'expired' : 'cancelled' })
    assert.deepEqual(cancellations, [child])
  }
})

test('Alternate accepts only a bound direct browser select and signs the exact child receipt once', async (t) => {
  t.mock.timers.enable({ apis: ['Date'], now: Date.UTC(2026, 11, 17) })
  let childReply = null
  let polls = 0
  const f = await fixture(false, stubForwarding({
    poll: async () => {
      polls++
      if (childReply instanceof Error) throw childReply
      return childReply
    },
  }))
  const q = f.question()
  await f.submit(q)
  const { json: grant, status } = await grantForwarding(f, q)
  assert.equal(status, 200)
  t.mock.timers.tick(1000)
  const pending = { requestId: q.id, status: 'pending' }
  assert.deepEqual(await f.status(q), pending)
  childReply = new Error('synthetic poll failure')
  assert.deepEqual(await f.status(q), pending)
  const invalid = [
    (e) => { e.innerAttestation.requestId = crypto.randomUUID() },
    (e) => { e.innerAttestation.version = '1.1' },
    (e) => { e.innerAttestation.resolution.method = 'auto-approved' },
    (e) => { e.innerAttestation.resolution.method = 'delegated' },
    (e) => { e.innerAttestation.resolution.endpoint.type = 'device' },
    (e) => { e.innerAttestation.resolution.endpoint.id = 'web:different-user' },
    (e) => { e.innerAttestation.resolution.forwarded = { profile: 'ohpp-cross-provider-1' } },
    (e) => { e.deviceAttestation = {} },
    (e) => { e.innerAttestation.decision.selectedOption = 'unoffered' },
    (e) => { e.innerAttestation.decision.value = 'ambiguous' },
    (e) => { e.innerAttestation.decision.selectedOptions = [] },
    (e) => { e.innerAttestation.decision.extra = null },
    (e) => { e.innerAttestation.issuedAt = '2026-01-01T00:00:00Z' },
    (e) => { e.outerSignature.algorithm = 'EdDSA' },
  ]
  for (const change of invalid) {
    childReply = childReceipt(grant)
    change(childReply)
    assert.deepEqual(await f.status(q), pending)
  }
  for (const timestamp of [new Date(Date.parse(q.createdAt) - 1), new Date(q.createdAt), new Date(Date.now() + 1000)]) {
    childReply = childReceipt(grant, timestamp.toISOString())
    assert.deepEqual(await f.status(q), pending)
  }
  const { publicKey, privateKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' })
  const remoteKey = publicKey.export({ format: 'jwk' })
  const receipt = childReceipt(grant, '2026-12-17T00:00:00.1234567+00:00')
  Object.assign(receipt.innerAttestation.decision, { selectedOptions: null, value: null })
  receipt.outerSignature = {
    algorithm: 'ES256', keyId: publicKeyId(remoteKey),
    value: crypto.sign('sha256', Buffer.from(JSON.stringify(receipt.innerAttestation)), {
      key: privateKey, dsaEncoding: 'ieee-p1363',
    }).toString('base64url'),
  }
  const firstAnswer = deferred()
  const secondAnswer = deferred()
  childReply = firstAnswer.promise
  const firstStatus = f.status(q)
  childReply = secondAnswer.promise
  const secondStatus = f.status(q)
  firstAnswer.resolve(receipt)
  const result = await firstStatus
  secondAnswer.resolve(receipt)
  assert.deepEqual(await secondStatus, result)
  const pollCount = polls
  assert.deepEqual(await f.status(q), result)
  assert.equal(polls, pollCount)
  assert.equal(result.status, 'resolved')
  assert.equal(result.selectedOption, 'blue')
  const { innerAttestation: inner, outerSignature } = result.attestation
  assert.equal(inner.requestId, q.id)
  assert.equal(inner.version, q.version)
  assert.deepEqual(inner.decision, receipt.innerAttestation.decision)
  assert.equal(inner.issuedAt, inner.decision.timestamp)
  assert.deepEqual(inner.resolution, {
    method: 'delegated', endpoint: receipt.innerAttestation.resolution.endpoint, delegatedTo: grant.delegatedTo,
    forwarded: { profile: 'ohpp-cross-provider-1', resolver: remoteResolver, requestId: grant.requestId, attestation: receipt },
  })
  assert.equal(result.attestation.deviceAttestation, undefined)
  const [homeKey] = (await f.call('/keys')).json.keys
  assert.notEqual(homeKey.kid, receipt.outerSignature.keyId)
  const { signature, ...signedFields } = inner
  assert.ok(verify(JSON.stringify(signedFields), homeKey, signature.value))
  assert.ok(verify(JSON.stringify(inner), homeKey, outerSignature.value))
  assert.ok(verify(JSON.stringify(inner.resolution.forwarded.attestation.innerAttestation), remoteKey, receipt.outerSignature.value))
})

test('multiple requesters share one CLI enrollment while registrations and rules stay app-bound', async () => {
  const other = 'other.test'
  const f = await fixture(true, undefined, { [appId]: 'https://first:8443', [other]: 'https://second:8443' })
  const cli = await f.device()
  await f.register('constructor', crypto.randomUUID(), 400)
  const challengeId = crypto.randomUUID()
  const second = await f.register(other, challengeId)
  await f.register(appId, challengeId)
  const rule = { appId, category: 'routine', selectedOption: 'green' }
  assert.equal((await f.call('/api/participation/rule', f.ownerToken, rule, 'PUT')).status, 200)
  const a = f.question()
  const b = { ...f.question('select', 'routine'), requester: { appId: other } }
  assert.equal((await f.submit(b)).status, 400)
  assert.equal((await f.call('/questions', second.accessToken, a)).status, 400)
  assert.equal((await f.submit(a)).json.status, 'pending')
  assert.equal((await f.call('/questions', second.accessToken, b)).json.status, 'pending')
  assert.equal((await f.submit(f.question('select', 'routine'))).json.status, 'resolved')
  assert.deepEqual((await cli.inbox()).map((q) => [q.requestId, q.appId]), [[a.id, appId], [b.id, other]])
  assert.equal((await cli.answer(b, { selectedOption: 'blue' })).status, 200)
  assert.equal((await f.call(f.statusPath(b.id), f.accessToken)).status, 404)
  assert.equal((await f.call(f.statusPath(b.id), second.accessToken)).json.selectedOption, 'blue')
  const relink = await f.register(other)
  assert.equal((await f.call(f.statusPath(b.id), relink.accessToken)).status, 404)
  assert.equal((await f.call('/questions', relink.accessToken, { ...b, id: crypto.randomUUID() })).status, 200)
})

test('multiple requester configuration requires distinct exact HTTPS origins', () => {
  for (const requesterOrigins of [
    null, {}, ['https://first'], { [appId]: 'http://first' }, { [appId]: 'https://first/path' },
    { [appId]: 'https://first', 'other.test': 'https://first' },
  ]) {
    assert.throws(() => createAlternate({ origin: 'https://alternate.test', ...owner, requesterOrigins }))
  }
})
