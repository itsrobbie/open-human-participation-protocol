import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import Ajv2020 from 'ajv/dist/2020.js'
import addFormats from 'ajv-formats'

const specification = new URL('../docs/04-specification/', import.meta.url)
const schema = JSON.parse(readFileSync(new URL('schemas/ohpp-1.0.schema.json', specification), 'utf8'))
const ajv = new Ajv2020({ allErrors: true, strict: true })
addFormats(ajv)
ajv.addSchema(schema, 'ohpp')

function check(message, valid, invalid) {
  const validate = ajv.getSchema('ohpp#/$defs/' + message)
  assert.ok(validate, 'Missing definition for ' + message)
  for (const [label, data] of Object.entries(valid)) {
    assert.equal(validate(data), true, label + ': ' + ajv.errorsText(validate.errors))
  }
  for (const [label, data] of Object.entries(invalid)) {
    assert.equal(validate(data), false, label)
  }
}

const requestId = '00000000-0000-4000-8000-000000000001'
const attestationId = '00000000-0000-4000-8000-000000000002'
const challengeId = '00000000000040008000000000000003'
const timestamp = '2026-01-01T12:00:00.000Z'
const requester = { appId: 'requester.example' }
const origin = 'https://resolver.example'
const options = [
  { key: 'blue', label: 'Blue' },
  { key: 'green', label: 'Green' },
]
const request = {
  id: requestId,
  version: '1.0',
  requester,
  validation: { userId: 'test-user' },
  action: { summary: 'Choose a colour' },
  createdAt: timestamp,
}
const choice = { ...request, type: 'select', options }

for (const type of ['select', 'multiselect', 'text', 'number', 'date', 'datetime', 'signature']) {
  test('ParticipationRequest option structure for ' + type, () => {
    const hasChoices = type === 'select' || type === 'multiselect'
    const message = { ...request, type }
    check('ParticipationRequest', hasChoices
      ? { 'two options': { ...message, options } }
      : { omitted: message, 'null options': { ...message, options: null } },
    hasChoices
      ? { missing: message, null: { ...message, options: null }, 'one option': { ...message, options: options.slice(0, 1) } }
      : { 'unexpected choices': { ...message, options } })
  })
}

test('ParticipationRequest identity, timestamps, action, and optional inputs', () => {
  const { createdAt, ...withoutCreatedAt } = choice
  check('ParticipationRequest', {
    'optional fields and unknown hints': {
      ...choice,
      optionalDisplayHint: { emphasis: 'low' },
      action: {
        summary: 's'.repeat(200), description: 'd'.repeat(2000), rationale: 'r'.repeat(500), category: 'c'.repeat(50),
      },
      options: [
        options[0],
        { ...options[1], freeText: true, placeholder: 'Describe it', validation: { required: true, min: 0, pattern: '^.*$' } },
      ],
      placeholder: null,
      masked: false,
      keyboard: 'email',
      inputValidation: { min: null, max: 40, pattern: null },
      expiry: '2026-01-01T13:00:00+00:00',
      transaction: { id: requestId, label: 'Colour samples' },
    },
    'nullable display fields and id-only transaction': {
      ...choice,
      action: { summary: 'Choose', description: null, rationale: null, category: null },
      masked: null,
      keyboard: null,
      inputValidation: null,
      expiry: null,
      transaction: { id: requestId },
    },
  }, {
    'missing creation time': withoutCreatedAt,
    'invalid calendar date': { ...choice, createdAt: '2026-02-30T12:00:00Z' },
    'noncanonical UUID': { ...choice, id: requestId.replaceAll('-', '') },
    'non-v4 UUID': { ...choice, id: requestId.replace('-4000-', '-1000-') },
    'unsupported type': { ...choice, type: 'unsupported' },
    'different profile version': { ...choice, version: '1.1' },
    'appId is a domain, not an origin': { ...choice, requester: { appId: origin } },
    'missing userId': { ...choice, validation: {} },
    'blank summary': { ...choice, action: { summary: '  ' } },
    'long summary': { ...choice, action: { summary: 's'.repeat(201) } },
    'long description': { ...choice, action: { ...choice.action, description: 'd'.repeat(2001) } },
    'long rationale': { ...choice, action: { ...choice.action, rationale: 'r'.repeat(501) } },
    'long category': { ...choice, action: { ...choice.action, category: 'c'.repeat(51) } },
    'long option label': { ...choice, options: [{ ...options[0], label: 'l'.repeat(101) }, options[1]] },
    'missing option key': { ...choice, options: [{ label: 'Blue' }, options[1]] },
    'non-boolean freeText': { ...choice, options: [{ ...options[0], freeText: 'yes' }, options[1]] },
    'invalid keyboard hint': { ...choice, keyboard: 'desktop' },
    'malformed regex': { ...choice, inputValidation: { pattern: '[' } },
    'non-numeric validation bound': { ...choice, inputValidation: { min: '1' } },
    'missing transaction ID': { ...choice, transaction: { label: 'Colour samples' } },
    'legacy wrapper alone': { payload: JSON.stringify(choice) },
    'mixed direct and legacy body': { ...choice, payload: JSON.stringify(choice) },
  })
})

const signature = { algorithm: 'ES256', keyId: 'synthetic-resolver-key', value: 'A'.repeat(86) }
const decision = { selectedOption: 'blue', timestamp }
const direct = {
  id: attestationId,
  requestId,
  version: '1.0',
  decision,
  resolution: { method: 'direct', endpoint: { type: 'vendor-defined', id: 'opaque-endpoint' } },
  signature: { algorithm: 'ES256', keyId: 'opaque-endpoint', value: 'synthetic-marker' },
  issuedAt: timestamp,
}
const automatic = {
  ...direct,
  resolution: { ...direct.resolution, method: 'auto-approved', autoApproveRule: 'Choose the usual colour' },
}
const delegated = {
  ...direct,
  resolution: {
    ...direct.resolution,
    method: 'delegated',
    delegatedTo: 'test-delegate',
    delegatedAttestation: {
      ...direct,
      resolution: { method: 'direct', endpoint: { type: 'browser', id: 'web:test-delegate' } },
    },
    delegatedSignature: signature,
  },
}
const envelope = { innerAttestation: direct, outerSignature: signature, issuedAt: timestamp }

test('ParticipationAttestation reports typed decision fields and an opaque endpoint', () => {
  check('ParticipationAttestation', {
    'single choice': direct,
    'multiple choices': { ...direct, decision: { timestamp, selectedOptions: ['blue', 'green'] } },
    'scalar input': { ...direct, decision: { timestamp, value: 'café' } },
    'empty text remains a string': { ...direct, decision: { timestamp, value: '' } },
    'free-text choice': { ...direct, decision: { ...decision, value: 'light blue', selectedOptions: null } },
  }, {
    'missing decision': { ...direct, decision: { timestamp } },
    'invalid time': { ...direct, decision: { selectedOption: 'blue', timestamp: 'today' } },
    'empty multiselect': { ...direct, decision: { timestamp, selectedOptions: [] } },
    'mixed single and multi choice': { ...direct, decision: { ...decision, selectedOptions: ['green'] } },
    'number input uses a string on the wire': { ...direct, decision: { timestamp, value: 42 } },
    'blank endpoint': { ...direct, resolution: { method: 'direct', endpoint: { type: ' ', id: 'test' } } },
    'missing signature block': { ...direct, signature: null },
  })
})

test('ParticipationAttestation resolution metadata is consistent with its reported method', () => {
  check('ParticipationAttestation', {
    'direct with null method fields and unknown optional metadata': {
      ...direct,
      resolution: {
        ...direct.resolution,
        autoApproveRule: null,
        delegatedTo: null,
        delegatedAttestation: null,
        delegatedSignature: null,
        displayHint: 'console',
      },
    },
    automated: automatic,
    'one-hop delegated': delegated,
  }, {
    'canonical schema rejects a legacy spelling': { ...automatic, resolution: { ...automatic.resolution, method: 'autoApproved' } },
    'unknown method': { ...direct, resolution: { ...direct.resolution, method: 'unknown' } },
    'direct with rule': { ...direct, resolution: { ...direct.resolution, autoApproveRule: 'test rule' } },
    'direct with delegate': { ...direct, resolution: { ...direct.resolution, delegatedTo: 'test-delegate' } },
    'automatic without rule': { ...automatic, resolution: { ...automatic.resolution, autoApproveRule: ' ' } },
    'automatic with delegated evidence': {
      ...automatic, resolution: { ...automatic.resolution, delegatedSignature: signature },
    },
    'delegation without delegate': { ...delegated, resolution: { ...delegated.resolution, delegatedTo: null } },
    'delegation without nested attestation': {
      ...delegated, resolution: { ...delegated.resolution, delegatedAttestation: null },
    },
    'delegation without a valid signature shape': {
      ...delegated, resolution: { ...delegated.resolution, delegatedSignature: { ...signature, value: 'AA' } },
    },
    'delegation with automated nesting': {
      ...delegated, resolution: { ...delegated.resolution, delegatedAttestation: automatic },
    },
    'delegation nesting requires browser endpoint shape': {
      ...delegated, resolution: { ...delegated.resolution, delegatedAttestation: direct },
    },
    'delegation with rule': {
      ...delegated, resolution: { ...delegated.resolution, autoApproveRule: 'test rule' },
    },
  })
})

test('AttestationEnvelope requires ES256 and admits optional direct-device proof', () => {
  const example = JSON.parse(readFileSync(new URL('examples/device-attestation.json', specification), 'utf8'))
  const { deviceAttestation, innerAttestation } = example.attestation
  check('AttestationEnvelope', {
    'outer-only': envelope,
    'explicit null proof': { ...envelope, deviceAttestation: null },
    'public example shape': example.attestation,
  }, {
    'missing Resolver signature': { ...envelope, outerSignature: null },
    'different signature profile': { ...envelope, outerSignature: { ...signature, algorithm: 'EdDSA' } },
    'wrong signature length': { ...envelope, outerSignature: { ...signature, value: 'AA' } },
    'invalid base64url': {
      ...example.attestation, deviceAttestation: { ...deviceAttestation, signedInner: 'not+base64=' },
    },
    'non-device endpoint with device evidence': { ...envelope, deviceAttestation },
    'direct-device proof with an inner marker': {
      ...example.attestation, innerAttestation: { ...innerAttestation, signature: direct.signature },
    },
    'automated with device evidence': { ...envelope, innerAttestation: automatic, deviceAttestation },
  })
})

test('StatusResponse requires signed evidence for resolved status and permits unsigned projections', () => {
  const resolved = { requestId, status: 'resolved', attestation: envelope, selectedOption: 'green' }
  check('StatusResponse', {
    resolved,
    'reference form without echoed id': { status: 'resolved', attestation: envelope },
    pending: { requestId, status: 'pending', attestation: null },
    expired: { requestId, status: 'expired' },
    cancelled: { status: 'cancelled' },
  }, {
    'resolved without envelope': { requestId, status: 'resolved', selectedOption: 'blue' },
    'non-resolved with envelope': { ...resolved, status: 'pending' },
    'unknown status': { ...resolved, status: 'unknown' },
    'malformed request id': { ...resolved, requestId: 'other-id' },
  })
})

const childId = '00000000-0000-4000-8000-000000000003'
const delegate = '00000000-0000-4000-8000-000000000004'
const browser = { type: 'browser', id: 'web:' + delegate }
const child = {
  ...envelope,
  innerAttestation: {
    ...direct,
    id: '00000000-0000-4000-8000-000000000005',
    requestId: childId,
    resolution: { method: 'direct', endpoint: browser },
    signature: { algorithm: 'ES256', keyId: browser.id, value: 'identity-provider-authenticated' },
  },
  outerSignature: { ...signature, keyId: 'synthetic-remote-key' },
}
const forwarded = {
  profile: 'ohpp-cross-provider-1',
  resolver: 'https://resolver:8443',
  requestId: childId,
  attestation: child,
}
const crossProvider = {
  ...envelope,
  innerAttestation: {
    ...direct,
    resolution: { method: 'delegated', endpoint: browser, delegatedTo: delegate, forwarded },
  },
}

test('The baseline reserves forwarded evidence for an opt-in profile', () => {
  check('StatusResponse', {}, {
    'cross-provider envelope in baseline status': { status: 'resolved', attestation: crossProvider },
  })
})

for (const baseline of [direct, automatic, delegated]) {
  test('Baseline rejects forwarded mixed with ' + baseline.resolution.method, () => {
    check('ParticipationAttestation', {}, {
      'forwarded conflicts with the baseline method': {
        ...baseline,
        resolution: { ...baseline.resolution, forwarded },
      },
    })
  })
}

test('CrossProviderEnvelope describes a single forwarded browser choice', () => {
  const parentResolution = crossProvider.innerAttestation.resolution
  const withResolution = changes => ({
    ...crossProvider,
    innerAttestation: { ...crossProvider.innerAttestation, resolution: { ...parentResolution, ...changes } },
  })
  const withForwarded = changes => withResolution({ forwarded: { ...forwarded, ...changes } })
  const withChild = changes => withForwarded({ attestation: { ...child, ...changes } })
  const withChildInner = changes => withChild({ innerAttestation: { ...child.innerAttestation, ...changes } })
  const childResolution = child.innerAttestation.resolution

  check('CrossProviderEnvelope', { 'forwarded .NET browser shape': crossProvider }, {
    'baseline direct': envelope,
    'baseline delegation': { ...envelope, innerAttestation: delegated },
    'direct with forwarding': withResolution({ method: 'direct' }),
    'forwarded without delegate': withResolution({ delegatedTo: undefined }),
    'unsupported profile': withForwarded({ profile: 'ohpp-cross-provider-2' }),
    'missing forwarded request id': withForwarded({ requestId: undefined }),
    'resolver uses HTTP': withForwarded({ resolver: 'http://resolver:8443' }),
    'resolver is a URL with a path': withForwarded({ resolver: forwarded.resolver + '/status' }),
    'resolver contains credentials': withForwarded({ resolver: 'https://user@resolver:8443' }),
    'extra forward hop': withChildInner({ resolution: { ...childResolution, forwarded } }),
    'delegated child': withChild({ innerAttestation: delegated }),
    'automatic child': withChildInner({
      resolution: { ...childResolution, method: 'auto-approved', autoApproveRule: 'Choose blue' },
    }),
    'child endpoint is a device': withChildInner({
      resolution: { ...childResolution, endpoint: { ...browser, type: 'device' } },
    }),
    'child endpoint lacks web prefix': withChildInner({
      resolution: { ...childResolution, endpoint: { ...browser, id: delegate } },
    }),
    'child lacks signed attestation id': withChildInner({ id: undefined }),
    'child lacks signed request id': withChildInner({ requestId: undefined }),
    'child lacks outer signature': withChild({ outerSignature: undefined }),
    'child outer signature is not ES256': withChild({ outerSignature: { ...signature, algorithm: 'EdDSA' } }),
    'child decision is multiselect': withChildInner({ decision: { selectedOptions: ['blue'], timestamp } }),
    'child includes free text': withChildInner({ decision: { ...decision, value: 'light blue' } }),
    'parent decision is text': {
      ...crossProvider,
      innerAttestation: { ...crossProvider.innerAttestation, decision: { value: 'blue', timestamp } },
    },
    'same-provider inner mixed with forwarding': withResolution({ delegatedAttestation: delegated.resolution.delegatedAttestation }),
    'same-provider signature mixed with forwarding': withResolution({ delegatedSignature: signature }),
    'rule mixed with forwarding': withResolution({ autoApproveRule: 'Choose blue' }),
    'parent device evidence': { ...crossProvider, deviceAttestation: { signedInner: 'AA', outerSignature: signature } },
  })
})

test('PublicKeySet describes public ES256 keys', () => {
  const ec = {
    kty: 'EC', kid: 'synthetic-resolver-key', alg: 'ES256', use: 'sig', crv: 'P-256',
    x: 'A'.repeat(43), y: 'A'.repeat(43),
  }
  check('PublicKeySet', {
    'rotating keys': { keys: [ec, { ...ec, kid: 'synthetic-retired-key', key_ops: ['verify'] }] },
  }, {
    'missing keys': {},
    'missing coordinate': { keys: [{ ...ec, y: null }] },
    'private key material': { keys: [{ ...ec, d: 'A'.repeat(43) }] },
    'wrong curve': { keys: [{ ...ec, crv: 'P-384' }] },
    'not a signature key': { keys: [{ ...ec, use: 'enc' }] },
    'wrong coordinate width': { keys: [{ ...ec, x: 'AA' }] },
  })
})

test('ServiceMetadata supports discovered paths and canonical advertised versions', () => {
  const metadata = {
    name: 'Example Resolver',
    protocolVersion: { min: '1.0', max: '1.12' },
    endpoints: {
      participate: origin + '/questions',
      participate_status: origin + '/replies/{requestId}/status',
      keys: origin + '/keys',
      federation: null,
      providerHint: 'a sample',
    },
  }
  check('ServiceMetadata', {
    metadata,
    'relative endpoints': {
      ...metadata, endpoints: { participate: '/questions', participate_status: '/replies/{requestId}/status', keys: '/keys' },
    },
    'largest canonical minor': { ...metadata, protocolVersion: { min: '1.0', max: '1.2147483647' } },
  }, {
    'leading zero in minor': { ...metadata, protocolVersion: { min: '1.00', max: '1.2' } },
    'unsupported major': { ...metadata, protocolVersion: { min: '1.0', max: '2.0' } },
    'minor overflow': { ...metadata, protocolVersion: { min: '1.0', max: '1.2147483648' } },
    'missing placeholder': { ...metadata, endpoints: { ...metadata.endpoints, participate_status: '/replies/status' } },
    'missing keys URL': {
      ...metadata, endpoints: { participate: '/questions', participate_status: '/replies/{requestId}/status' },
    },
  })
})

test('RequesterAppMetadata carries a path for the registration callback on the app domain', () => {
  const fixture = new URL('../demo/interop/alternate/requester-metadata.json', import.meta.url)
  const metadata = JSON.parse(readFileSync(fixture, 'utf8'))
  check('RequesterAppMetadata', {
    metadata,
    'optional icon and future metadata': { ...metadata, icon: null, endpoints: { ...metadata.endpoints, futurePath: '/future' } },
  }, {
    'callback on another origin': { ...metadata, endpoints: { registrationCallback: origin + '/callback' } },
    'network-path reference': { ...metadata, endpoints: { registrationCallback: '//resolver.example/callback' } },
  })
})

test('RegistrationChallenge accepts canonical and published compact challenge UUIDs', () => {
  const challenge = {
    challengeId,
    requesterAppId: requester.appId,
    expiresAt: '2026-01-01T12:05:00Z',
    createdAt: timestamp,
  }
  check('RegistrationChallenge', {
    compact: challenge,
    hyphenated: { ...challenge, challengeId: requestId },
  }, {
    'invalid UUID': { ...challenge, challengeId: 'non-uuid' },
    'missing expiry': { ...challenge, expiresAt: null },
    'invalid appId': { ...challenge, requesterAppId: 'requester.example/callback' },
  })
})

test('RegistrationResponse returns an opaque binding and a Resolver URL', () => {
  const response = {
    challengeId, resolverBaseUrl: origin, userId: 'test-user', accessToken: 'synthetic-token',
    registrationId: attestationId, createdAt: timestamp,
  }
  check('RegistrationResponse', { response }, {
    'relative Resolver URL': { ...response, resolverBaseUrl: '/resolver' },
    'blank token': { ...response, accessToken: ' ' },
    'missing user': { ...response, userId: null },
  })
})
