import assert from 'node:assert/strict'
import { test } from 'node:test'
import { createForwarding } from './forwarding.mjs'

const appId = 'alternate.demo.test'
const origin = 'https://alternate:8443'
const resolverUrl = 'https://resolver:8443'
const delegatedTo = 'delegate-fixture'
const requestId = '493b79f3-26e4-4614-9eb7-d73479c14737'
const grant = { resolverUrl, requestId, delegatedTo }

function fixture() {
  const calls = []
  let challengeNumber = 0
  const controls = {
    expiry: '2100-01-01T00:00:00.000Z',
    onSend: () => {},
    status: { success: true, status: 'pending' },
  }
  const sdk = {
    InMemoryCredentialStore: class {
      async store(credentials) {
        this.credentials = credentials
      }
    },
    CallbackHandler: class {
      constructor(store) {
        this.store = store
      }

      async handleCallback(json) {
        const credentials = JSON.parse(json)
        calls.push(['callback', credentials])
        await this.store.store(credentials)
        return credentials
      }
    },
    ChallengeGenerator: class {
      constructor(options) {
        this.appId = options.appId
      }

      createChallenge() {
        return {
          challengeId: `challenge-${++challengeNumber}`,
          requesterAppId: this.appId,
          expiresAt: controls.expiry,
        }
      }

      static encodeChallenge(challenge) {
        return Buffer.from(JSON.stringify(challenge)).toString('base64url')
      }
    },
    OhppRequesterClient: class {
      constructor(options) {
        this.options = options
        assert.equal(options.appId, appId)
        assert.equal(options.baseUrl, origin)
        assert.equal(options.resolverUrl, resolverUrl)
        calls.push(['config', options.pinResolverOrigin])
        assert.equal(options.callbackPath, '/ohpp/registration-callback')
      }

      async sendRequest(params) {
        assert.equal(this.options.credentialStore.credentials.userId, params.userId)
        calls.push(['send', params])
        controls.onSend(params)
        return { success: true, requestId: params.requestId }
      }

      async getStatus(...args) {
        calls.push(['poll', ...args])
        return controls.status
      }

      async cancelRequest(...args) {
        calls.push(['cancel', ...args])
        throw new Error('fixture unavailable')
      }
    },
  }

  const forwarding = createForwarding({ origin, resolverUrl, appId, sdk })
  const [, pinned] = calls.shift()

  function issue() {
    const challenge = JSON.parse(Buffer.from(forwarding.challenge(), 'base64url'))
    assert.equal(challenge.requesterAppId, appId)
    return {
      challengeId: challenge.challengeId,
      resolverBaseUrl: resolverUrl,
      userId: delegatedTo,
      accessToken: 'synthetic-token',
      registrationId: 'c7e219cc-27eb-4c13-af4a-07308867bb7d',
      createdAt: '2026-12-17T00:00:00.0000000+00:00',
    }
  }

  return { forwarding, calls, controls, issue, pinned }
}

test('registration accepts one current Reference callback at the pinned origin', async () => {
  const { forwarding, calls, controls, issue } = fixture()
  assert.equal(forwarding.metadata.appId, appId)
  assert.ok(forwarding.metadata.name)
  assert.equal(forwarding.metadata.version, '1.0')
  assert.equal(forwarding.metadata.endpoints.registrationCallback, '/ohpp/registration-callback')

  controls.expiry = '2000-01-01T00:00:00.000Z'
  assert.equal(await forwarding.accept(issue()), false)
  controls.expiry = '2100-01-01T00:00:00.000Z'
  const superseded = issue()
  const callback = issue()
  const replacement = { ...callback, userId: 'different-fixture' }

  assert.equal(await forwarding.accept(superseded), false)
  assert.equal(await forwarding.accept({ ...callback, resolverBaseUrl: 'https://other.test' }), false)
  assert.equal(await forwarding.accept({ ...callback, accessToken: '' }), false)
  assert.deepEqual(await Promise.all([forwarding.accept(callback), forwarding.accept(replacement)]),
    [true, false])
  assert.equal(await forwarding.accept(callback), false)
  assert.throws(() => forwarding.challenge())
  assert.deepEqual(calls, [['callback', callback]])
})

test('the forwarding client pins its configured Resolver origin', () => {
  assert.equal(fixture().pinned, true)
})

test('send maps only the select question, choices, expiry and linked delegate', async () => {
  const { forwarding, calls, controls, issue } = fixture()
  const action = {
    summary: 'Pick a day',
    description: 'Delivery window',
    rationale: 'Choose an available day',
    category: 'booking',
  }
  const options = [{ key: 'fri', label: 'Friday' }, { key: 'sat', label: 'Saturday' }]
  const parent = {
    id: 'parent-fixture',
    type: 'select',
    action: { ...action, privateNote: 'fixture-only' },
    options,
    expiry: '2100-02-01T00:00:00.000Z',
    validation: { userId: 'parent-user-fixture' },
    requester: { appId: 'requester.test' },
    accessToken: 'parent-token-fixture',
  }

  await assert.rejects(forwarding.send(parent))
  assert.equal(await forwarding.accept(issue()), true)
  let prepared
  controls.onSend = ({ requestId }) => {
    assert.match(requestId, /^[0-9a-f-]{36}$/)
    assert.deepEqual(prepared, { resolverUrl, requestId, delegatedTo })
  }
  assert.deepEqual(await forwarding.send(parent, (binding) => { prepared = binding }), prepared)
  assert.deepEqual(calls.slice(1), [['send', {
    requestId: prepared.requestId,
    type: 'select',
    action,
    options,
    expiresAt: new Date(parent.expiry),
    userId: delegatedTo,
  }]])
  const first = prepared.requestId
  await forwarding.send(parent, (binding) => { prepared = binding })
  assert.notEqual(prepared.requestId, first)
})

test('poll and cancel call the SDK only for the pinned binding', async () => {
  const { forwarding, calls, controls, issue } = fixture()
  assert.equal(await forwarding.accept(issue()), true)
  await assert.rejects(forwarding.poll({ ...grant, delegatedTo: 'different-fixture' }))
  await forwarding.cancel({ ...grant, resolverUrl: 'https://other.test' })
  assert.equal(calls.length, 1)

  assert.equal(await forwarding.poll(grant), null)
  controls.status = { success: false, status: 'resolved' }
  await assert.rejects(forwarding.poll(grant))
  controls.status = { success: true, status: 'resolved' }
  await assert.rejects(forwarding.poll(grant))
  const attestation = { signedFixture: true }
  controls.status = { success: true, status: 'resolved', attestation, selectedOption: 'projection' }
  assert.equal(await forwarding.poll(grant), attestation)
  await forwarding.cancel(grant)
  const poll = ['poll', requestId, delegatedTo, { requireDirect: true }]
  assert.deepEqual(calls.slice(1), [poll, poll, poll, poll, ['cancel', requestId, delegatedTo]])
})
