import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { generateKeyPairSync, randomUUID, sign } from 'node:crypto'
import { createAlternate } from './alternate.mjs'

async function capture() {
  const requester = JSON.parse(readFileSync(new URL('./requester-metadata.json', import.meta.url), 'utf8'))
  const { appId } = requester
  const requesterOrigin = 'https://' + appId
  const resolverOrigin = 'https://alternate.test'
  const owner = { email: 'owner@example.test', password: randomUUID() }
  const delegate = { email: 'delegate@example.test', password: randomUUID() }
  const timestamp = () => new Date().toISOString()
  const expiresSoon = () => new Date(Date.now() + 60_000).toISOString()
  const challenge = {
    challengeId: randomUUID(), requesterAppId: appId, createdAt: timestamp(), expiresAt: expiresSoon(),
  }
  let registration
  const handle = createAlternate({
    origin: resolverOrigin, requesterId: appId, requesterOrigin,
    ...owner, participationChoice: { automation: true, delegate },
  }, async (url, { method, body }) => {
    if (url.origin !== requesterOrigin) return new Response(null, { status: 404 })
    if (method === 'GET' && url.pathname === '/.well-known/ohpp/app-metadata')
      return Response.json(requester)
    if (method === 'POST' && url.pathname === requester.endpoints.registrationCallback) {
      const response = JSON.parse(body)
      if (registration || response.challengeId !== challenge.challengeId || response.resolverBaseUrl !== resolverOrigin)
        return new Response(null, { status: 400 })
      registration = response
      return new Response(null, { status: 204 })
    }
    return new Response(null, { status: 404 })
  })

  const call = async (endpoint, token, body, method = body === undefined ? 'GET' : 'POST', expected = 200) => {
    const url = new URL(endpoint, resolverOrigin)
    assert.equal(url.origin, resolverOrigin)
    const result = await handle({ path: url.pathname, method, token, body })
    assert.equal(result.status, expected, method + ' ' + url.pathname)
    return result.json
  }

  const { accessToken: ownerToken } = await call('/api/auth/login', undefined, owner)
  const { accessToken: delegateToken } = await call('/api/auth/login', undefined, delegate)
  const { id: ownerId } = await call('/api/users/me', ownerToken, {})
  const { id: delegateId } = await call('/api/users/me', delegateToken, {})
  assert.notEqual(ownerId, delegateId)

  await call('/api/registrations/process-challenge', ownerToken, {
    challengePayload: Buffer.from(JSON.stringify(challenge)).toString('base64url'),
  })
  assert.ok(registration && registration.userId === ownerId && registration.accessToken, 'fresh registration')
  const { endpoints } = await call(new URL('/.well-known/ohpp/metadata', registration.resolverBaseUrl))
  const jwks = await call(endpoints.keys)
  const options = [{ key: 'blue', label: 'Blue' }, { key: 'green', label: 'Green' }]

  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' })
  const { id: deviceId, deviceToken } = await call('/api/devices', ownerToken,
    { name: 'Synthetic conformance signer', deviceType: 'cli' }, 'POST', 201)
  await call('/api/devices/me/keys', deviceToken, {
    publicKey: publicKey.export({ format: 'pem', type: 'spki' }), algorithm: 'ES256',
  })

  const cases = []
  const record = async (name, type, summary, category, answer) => {
    const request = {
      id: randomUUID(), version: '1.0', requester: { appId }, validation: { userId: registration.userId },
      action: { summary, category }, type, ...(type === 'text' ? {} : { options }),
      // Model a request sent one second earlier. In-process replies can take less than 1 ms.
      createdAt: new Date(Date.now() - 1000).toISOString(), expiry: expiresSoon(),
    }
    const submitted = await call(endpoints.participate, registration.accessToken, request)
    assert.equal(submitted.requestId, request.id)
    if (answer) await answer(request)
    const status = await call(
      endpoints.participate_status.replace('{requestId}', request.id), registration.accessToken,
    )
    assert.equal(status.status, 'resolved', name)
    cases.push({ name, request, status })
  }
  const deviceAnswer = (decision) => async (request) => {
    const pending = await call('/api/devices/me/pending', deviceToken)
    const question = pending.find((item) => item.requestId === request.id)
    assert.ok(question && question.type === request.type, 'request in device inbox')
    const issuedAt = timestamp()
    const attestationPayload = JSON.stringify({
      id: randomUUID(), requestId: question.requestId, version: request.version,
      decision: { ...decision, timestamp: issuedAt },
      resolution: { method: 'direct', endpoint: { type: 'device', id: deviceId } }, issuedAt,
    })
    const deviceSignature = sign('sha256', Buffer.from(attestationPayload), {
      key: privateKey, dsaEncoding: 'ieee-p1363',
    }).toString('base64url')
    await call('/api/devices/me/attestations', deviceToken, {
      requestId: question.requestId, attestationPayload, deviceSignature,
    })
  }
  await record('direct-select', 'select', 'Choose a colour', 'manual', deviceAnswer({ selectedOption: 'blue' }))
  await record('direct-multiselect', 'multiselect', 'Choose colours', 'manual',
    deviceAnswer({ selectedOptions: ['blue', 'green'] }))
  await record('direct-text', 'text', 'Name a meeting place', 'manual', deviceAnswer({ value: 'café' }))

  const rulePath = '/api/participation/rule'
  await call(rulePath, ownerToken, { appId, category: 'routine', selectedOption: 'green' }, 'PUT')
  await record('automatic-select', 'select', 'Choose a routine colour', 'routine')
  await call(rulePath, ownerToken, undefined, 'DELETE')

  await record('delegated-select', 'select', 'Choose a shared colour', 'shared', async (request) => {
    const path = '/api/participation/' + request.id
    await call(path + '/delegate', ownerToken, { delegateId }, 'PUT')
    const inbox = await call('/api/participation/delegated', delegateToken)
    const question = inbox.find((item) => item.requestId === request.id)
    assert.ok(question, 'request in delegate inbox')
    await call('/api/participation/' + question.requestId + '/answer', delegateToken, { selectedOption: 'blue' })
  })
  return { jwks, cases }
}

process.stdout.write(JSON.stringify(await capture(), null, 2) + '\n')
