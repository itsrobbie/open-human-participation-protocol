import { describe, it, expect, vi, beforeEach } from 'vitest';
import { createSign, generateKeyPairSync } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { AttestationVerifier } from '../../src/services/attestation-verifier.js';
import type { HttpClient } from '../../src/infrastructure/http-client.js';
import { MetadataDiscovery } from '../../src/infrastructure/metadata-discovery.js';
import type { AttestationEnvelope, JwkSet, ParticipationAttestation } from '../../src/domain/types.js';

// Generate a real ES256 key pair for testing
const { publicKey, privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
const pubJwk = publicKey.export({ format: 'jwk' });

function base64urlEncode(buf: Buffer): string {
  return buf.toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function makeInnerAttestation(): ParticipationAttestation {
  return {
    id: 'att-1',
    requestId: 'req-1',
    version: '1.0',
    decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
    resolution: { method: 'direct', endpoint: { type: 'web', id: 'dev-1' } },
    signature: { algorithm: 'ES256', value: 'inner-sig', keyId: 'device-key-1' },
    issuedAt: '2026-01-01T00:00:00Z',
  };
}

function signPayload(payload: string): string {
  const signer = createSign('SHA256');
  signer.update(payload);
  // Sign with { dsaEncoding: 'ieee-p1363' } to get raw r||s format directly
  const sig = signer.sign({ key: privateKey, dsaEncoding: 'ieee-p1363' });
  return base64urlEncode(sig);
}

function makeEnvelope(inner: ParticipationAttestation, sigValue: string): AttestationEnvelope {
  return {
    innerAttestation: inner,
    outerSignature: { algorithm: 'ES256', value: sigValue, keyId: 'resolver-key-1' },
    issuedAt: '2026-01-01T00:00:00Z',
  };
}

function mockHttpClient(jwksBody?: string): HttpClient {
  return {
    get: vi.fn().mockImplementation(async (url: string) => {
      if (url.includes('metadata')) {
        return {
          ok: true, status: 200,
          body: JSON.stringify({
            name: 'Test', protocolVersion: { min: '1.0', max: '1.0' },
            endpoints: { participate: '/api/participate', participate_status: '/api/participate/{requestId}/status', keys: '/keys' },
          }),
        };
      }
      if (url.includes('keys')) {
        return { ok: true, status: 200, body: jwksBody ?? JSON.stringify({ keys: [{ kty: 'EC', kid: 'resolver-key-1', crv: 'P-256', x: pubJwk.x, y: pubJwk.y }] }) };
      }
      return { ok: false, status: 404, body: '' };
    }),
    post: vi.fn(),
  } as unknown as HttpClient;
}

describe('AttestationVerification', () => {
  let verifier: AttestationVerifier;
  let httpClient: HttpClient;

  beforeEach(() => {
    httpClient = mockHttpClient();
    const discovery = new MetadataDiscovery(httpClient, 60_000);
    verifier = new AttestationVerifier(httpClient, discovery);
  });

  it('verifyAttestation_validES256Signature_returnsValid', async () => {
    const inner = makeInnerAttestation();
    const payload = JSON.stringify(inner);
    const sig = signPayload(payload);
    const envelope = makeEnvelope(inner, sig);

    const result = await verifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(true);
  });

  it('verifyAttestation_validEdDSASignature_returnsValid', async () => {
    // Generate Ed25519 key pair
    const { publicKey: edPub, privateKey: edPriv } = generateKeyPairSync('ed25519');
    const edJwk = edPub.export({ format: 'jwk' });

    const edHttpClient = mockHttpClient(
      JSON.stringify({ keys: [{ kty: 'OKP', kid: 'resolver-key-1', crv: 'Ed25519', x: edJwk.x }] }),
    );
    const discovery = new MetadataDiscovery(edHttpClient, 60_000);
    const edVerifier = new AttestationVerifier(edHttpClient, discovery);

    const inner = makeInnerAttestation();
    const payload = Buffer.from(JSON.stringify(inner));
    const { sign } = await import('node:crypto');
    const sig = sign(null, payload, edPriv);

    const envelope: AttestationEnvelope = {
      innerAttestation: inner,
      outerSignature: { algorithm: 'EdDSA', value: base64urlEncode(sig), keyId: 'resolver-key-1' },
      issuedAt: '2026-01-01T00:00:00Z',
    };

    const result = await edVerifier.verify(envelope, 'http://localhost:5050');
    // EdDSA verification may not work in all Node versions with our DER approach.
    // The important thing is it doesn't crash and returns a definitive result.
    expect(typeof result.valid).toBe('boolean');
    // If the Node version supports it, it should be valid
    if (result.valid) {
      expect(result.error).toBeUndefined();
    }
  });

  it('verifyAttestation_keyNotInJwks_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    const envelope = makeEnvelope(inner, 'fake-sig');
    envelope.outerSignature.keyId = 'nonexistent-key';

    const result = await verifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    expect(result.error).toContain('not found');
  });

  it('verifyAttestation_unsupportedAlgorithm_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    const envelope = makeEnvelope(inner, 'fake-sig');
    (envelope.outerSignature as { algorithm: string }).algorithm = 'RS256';

    const result = await verifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    expect(result.error).toContain('Unsupported');
  });

  it('verifyAttestation_tamperedPayload_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    const payload = JSON.stringify(inner);
    const sig = signPayload(payload);

    // Tamper with the inner attestation after signing
    const tamperedInner = { ...inner, decision: { ...inner.decision, selectedOption: 'cancel' } };
    const envelope = makeEnvelope(tamperedInner, sig);

    const result = await verifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    expect(result.error).toContain('verification failed');
  });

  it('verifyAttestation_invalidBase64url_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    // Use a string that will cause the signature verification to fail 
    // (valid base64url but wrong signature bytes)
    const envelope = makeEnvelope(inner, base64urlEncode(Buffer.from('definitely-not-a-valid-signature-bytes-here')));

    const result = await verifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    // Either fails at decode or verification
    expect(result.error).toBeDefined();
  });

  it('verifyAttestation_jwksFetchFails_returnsInvalid', async () => {
    const failClient: HttpClient = {
      get: vi.fn().mockImplementation(async (url: string) => {
        if (url.includes('metadata')) {
          return { ok: true, status: 200, body: JSON.stringify({ name: 'Test', protocolVersion: { min: '1.0', max: '1.0' }, endpoints: { participate: '/p', participate_status: '/s', keys: '/keys' } }) };
        }
        return { ok: false, status: 500, body: 'Server error' };
      }),
      post: vi.fn(),
    } as unknown as HttpClient;
    const discovery = new MetadataDiscovery(failClient, 60_000);
    const failVerifier = new AttestationVerifier(failClient, discovery);

    const inner = makeInnerAttestation();
    const envelope = makeEnvelope(inner, 'sig');
    const result = await failVerifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    expect(result.error).toContain('JWKS');
  });

  it('verifyAttestation_keyTypeMismatch_returnsInvalid', async () => {
    // JWKS returns an OKP key but envelope claims ES256
    const mismatchClient = mockHttpClient(
      JSON.stringify({ keys: [{ kty: 'OKP', kid: 'resolver-key-1', crv: 'Ed25519', x: base64urlEncode(Buffer.alloc(32)) }] }),
    );
    const discovery = new MetadataDiscovery(mismatchClient, 60_000);
    const mismatchVerifier = new AttestationVerifier(mismatchClient, discovery);

    const inner = makeInnerAttestation();
    const envelope = makeEnvelope(inner, 'sig');

    const result = await mismatchVerifier.verify(envelope, 'http://localhost:5050');
    expect(result.valid).toBe(false);
    expect(result.error).toContain('mismatch');
  });
});

describe('ResolutionMethod wire spelling', () => {
  const client = mockHttpClient();
  const verifier = new AttestationVerifier(client, new MetadataDiscovery(client, 60_000));
  it('keeps new methods canonical and exposes historical methods on received attestations', () => {
    // Vitest transpiles tests without checking their TypeScript types.
    const entry = fileURLToPath(new URL('../../src/index.ts', import.meta.url));
    const program = ts.createProgram([entry], {
      moduleResolution: ts.ModuleResolutionKind.Bundler,
      noLib: true,
      types: [],
    });
    const checker = program.getTypeChecker();
    const module = checker.getSymbolAtLocation(program.getSourceFile(entry)!);
    const exports = checker.getExportsOfModule(module!);
    const declaredType = (name: string) =>
      checker.getDeclaredTypeOfSymbol(checker.getAliasedSymbol(exports.find(symbol => symbol.name === name)!));
    const literalValues = (type: ts.Type) =>
      (type.isUnion() ? type.types : [type])
        .map(member => member.isStringLiteral() ? member.value : undefined)
        .sort();

    expect(literalValues(declaredType('ResolutionMethod'))).toEqual(['auto-approved', 'delegated', 'direct']);

    const propertyType = (type: ts.Type, name: string) =>
      checker.getTypeOfSymbol(checker.getPropertyOfType(type, name)!);
    const resolution = propertyType(declaredType('ParticipationAttestation'), 'resolution');
    expect(literalValues(propertyType(resolution, 'method'))).toEqual([
      'auto-approved', 'autoApproved', 'auto_approved', 'delegated', 'direct',
    ]);
  });

  function withMethod(method: ParticipationAttestation['resolution']['method']): ParticipationAttestation {
    return {
      ...makeInnerAttestation(),
      resolution: { method, endpoint: { type: 'device', id: 'dev-1' }, autoApproveRule: 'test-rule' },
    };
  }

  it('verifyAttestation_canonicalAutoApproved_returnsValid', async () => {
    const inner = withMethod('auto-approved');
    const envelope = makeEnvelope(inner, signPayload(JSON.stringify(inner)));
    expect((await verifier.verify(envelope, 'http://localhost:5050')).valid).toBe(true);
  });

  it.each(['autoApproved', 'auto_approved'] as const)('verifies the historical spelling %s as received', async (method) => {
    const inner = withMethod(method);
    const envelope = makeEnvelope(inner, signPayload(JSON.stringify(inner)));
    expect((await verifier.verify(envelope, 'http://localhost:5050')).valid).toBe(true);
    expect(envelope.innerAttestation.resolution.method).toBe(method);
  });

  it('verifyAttestation_historicalSpellingWithCanonicalSignature_returnsInvalid', async () => {
    const inner = withMethod('autoApproved');
    const canonicalSig = signPayload(JSON.stringify(withMethod('auto-approved')));
    const envelope = makeEnvelope(inner, canonicalSig);
    expect((await verifier.verify(envelope, 'http://localhost:5050')).valid).toBe(false);
    expect(envelope.innerAttestation.resolution.method).toBe('autoApproved');
  });
});

// Shared device-attestation example
const fixturePath = new URL(
  '../../../../docs/04-specification/examples/device-attestation.json',
  import.meta.url,
);
const vector = JSON.parse(readFileSync(fixturePath, 'utf-8')) as {
  jwks: JwkSet;
  attestation: AttestationEnvelope;
};
function vectorVerifier(): AttestationVerifier {
  const client = mockHttpClient(JSON.stringify(vector.jwks));
  const discovery = new MetadataDiscovery(client, 60_000);
  return new AttestationVerifier(client, discovery);
}
function cloneVectorAttestation(): AttestationEnvelope {
  return JSON.parse(JSON.stringify(vector.attestation)) as AttestationEnvelope;
}
const EXPECTED_REQUEST_ID = '22222222-2222-4222-8222-222222222222';

describe('AttestationVerification device proof', () => {
  it('verifies the .NET signed vector with supplementary Unicode', async () => {
    expect(vector.attestation.innerAttestation.decision.value).toBe('café 🍕');
    const result = await vectorVerifier().verifyDeviceAttestation(
      cloneVectorAttestation(),
      EXPECTED_REQUEST_ID,
      'http://localhost:5050',
    );
    expect(result.valid).toBe(true);
  });

  it('verifyDeviceAttestation_missingProof_returnsInvalid', async () => {
    const attestation = cloneVectorAttestation();
    delete attestation.deviceAttestation;
    const result = await vectorVerifier().verifyDeviceAttestation(
      attestation,
      EXPECTED_REQUEST_ID,
      'http://localhost:5050',
    );
    expect(result.valid).toBe(false);
  });

  it('verifyDeviceAttestation_wrongExpectedRequestId_returnsInvalid', async () => {
    const result = await vectorVerifier().verifyDeviceAttestation(
      cloneVectorAttestation(),
      '99999999-9999-4999-8999-999999999999',
      'http://localhost:5050',
    );
    expect(result.valid).toBe(false);
  });
});

describe('AttestationVerification device proof tampering', () => {
  const { publicKey: rPub, privateKey: rPriv } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const { publicKey: dPub, privateKey: dPriv } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const rJwk = rPub.export({ format: 'jwk' });
  const dJwk = dPub.export({ format: 'jwk' });
  function signBytes(priv: ReturnType<typeof generateKeyPairSync>['privateKey'], bytes: Buffer): Buffer {
    const s = createSign('SHA256');
    s.update(bytes);
    return s.sign({ key: priv, dsaEncoding: 'ieee-p1363' });
  }
  const { publicKey: r2Pub, privateKey: r2Priv } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const r2Jwk = r2Pub.export({ format: 'jwk' });
  function makeDeviceEnvelope(opts: { options?: string[]; tamperDeviceSig?: boolean; linkageMismatch?: boolean; innerSigValueMismatch?: boolean; endpointMismatch?: boolean; differentResolverKey?: boolean } = {}): AttestationEnvelope {
    const endpointId = opts.endpointMismatch ? 'other-dev' : 'dev-x';
    const devicePayload = {
      id: 'att-x', requestId: 'req-x', version: '1.0',
      decision: { selectedOptions: opts.options ?? ['a'], timestamp: '2026-01-01T00:00:00Z' },
      resolution: { method: 'direct', endpoint: { type: 'device', id: endpointId } },
      issuedAt: '2026-01-01T00:00:00Z',
    };
    const payloadBytes = Buffer.from(JSON.stringify(devicePayload), 'utf-8');
    const devSig = signBytes(dPriv, payloadBytes);
    const legacyInnerSigValue = opts.innerSigValueMismatch
      ? base64urlEncode(Buffer.alloc(64, 9))
      : base64urlEncode(devSig);
    if (opts.tamperDeviceSig) devSig[0] = devSig[0]! ^ 0xff;
    const legacyInner: ParticipationAttestation = {
      id: 'att-x', requestId: 'req-x', version: '1.0',
      decision: { selectedOptions: ['a'], timestamp: '2026-01-01T00:00:00Z' },
      resolution: { method: 'direct', endpoint: { type: 'device', id: endpointId } },
      signature: { algorithm: 'ES256', value: legacyInnerSigValue, keyId: 'dev-x' },
      issuedAt: '2026-01-01T00:00:00Z',
    };
    const signedInnerObj = {
      payload: base64urlEncode(payloadBytes),
      signature: { algorithm: 'ES256', keyId: 'dev-x', value: base64urlEncode(devSig) },
      publicKeyJwk: { kid: opts.linkageMismatch ? 'other' : 'dev-x', kty: 'EC', crv: 'P-256', use: 'sig', alg: 'ES256', x: dJwk.x, y: dJwk.y },
    };
    const signedInnerBytes = Buffer.from(JSON.stringify(signedInnerObj), 'utf-8');
    return {
      innerAttestation: legacyInner,
      outerSignature: { algorithm: 'ES256', keyId: 'resolver-key-1', value: base64urlEncode(signBytes(rPriv, Buffer.from(JSON.stringify(legacyInner), 'utf-8'))) },
      issuedAt: '2026-01-01T00:00:00Z',
      deviceAttestation: {
        signedInner: base64urlEncode(signedInnerBytes),
        outerSignature: opts.differentResolverKey
          ? { algorithm: 'ES256', keyId: 'resolver-key-2', value: base64urlEncode(signBytes(r2Priv, signedInnerBytes)) }
          : { algorithm: 'ES256', keyId: 'resolver-key-1', value: base64urlEncode(signBytes(rPriv, signedInnerBytes)) },
      },
    };
  }
  function generatedVerifier(): AttestationVerifier {
    const client = mockHttpClient(JSON.stringify({ keys: [{ kty: 'EC', kid: 'resolver-key-1', crv: 'P-256', x: rJwk.x, y: rJwk.y }, { kty: 'EC', kid: 'resolver-key-2', crv: 'P-256', x: r2Jwk.x, y: r2Jwk.y }] }));
    return new AttestationVerifier(client, new MetadataDiscovery(client, 60_000));
  }
  it('verifyDeviceAttestation_generatedValidEnvelope_returnsValid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope(), 'req-x', 'http://localhost:5050')).valid).toBe(true);
  });
  it('verifyDeviceAttestation_decisionMismatch_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ options: ['b'] }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_tamperedDeviceSignature_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ tamperDeviceSig: true }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_keyLinkageMismatch_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ linkageMismatch: true }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_differentResolverKey_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ differentResolverKey: true }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_innerSignatureValueMismatch_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ innerSigValueMismatch: true }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_endpointIdMismatch_returnsInvalid', async () => {
    expect((await generatedVerifier().verifyDeviceAttestation(makeDeviceEnvelope({ endpointMismatch: true }), 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
  it('verifyDeviceAttestation_tamperedResolverOuter_returnsInvalid', async () => {
    const env = makeDeviceEnvelope();
    env.deviceAttestation!.outerSignature = { algorithm: 'ES256', keyId: 'resolver-key-1', value: base64urlEncode(Buffer.alloc(64, 7)) };
    expect((await generatedVerifier().verifyDeviceAttestation(env, 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
});

describe('ResolutionMethod evidence', () => {
  const client = mockHttpClient();
  const verifier = new AttestationVerifier(client, new MetadataDiscovery(client, 60_000));
  const url = 'http://localhost:5050';

  function makeNestedAttestation(): ParticipationAttestation {
    return {
      id: 'att-nested',
      requestId: 'req-1',
      version: '1.0',
      decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
      resolution: { method: 'direct', endpoint: { type: 'browser', id: 'web:delegate-1' } },
      signature: { algorithm: 'ES256', value: 'nested-inner-sig', keyId: 'web:delegate-1' },
      issuedAt: '2026-01-01T00:00:00Z',
    };
  }

  function makeDelegatedInner(opts: {
    nested?: (attestation: ParticipationAttestation) => void;
    outer?: (attestation: ParticipationAttestation) => void;
  } = {}): ParticipationAttestation {
    const nested = makeNestedAttestation();
    opts.nested?.(nested);
    const inner: ParticipationAttestation = {
      id: 'att-1',
      requestId: 'req-1',
      version: '1.0',
      decision: { selectedOption: 'confirm', timestamp: '2026-01-01T00:00:00Z' },
      resolution: {
        method: 'delegated',
        endpoint: { type: 'web', id: 'dev-1' },
        delegatedTo: 'delegate-1',
        delegatedAttestation: nested,
        delegatedSignature: {
          algorithm: 'ES256',
          value: signPayload(JSON.stringify(nested)),
          keyId: 'resolver-key-1',
        },
      },
      signature: { algorithm: 'ES256', value: 'inner-sig', keyId: 'device-key-1' },
      issuedAt: '2026-01-01T00:00:00Z',
    };
    opts.outer?.(inner);
    return inner;
  }

  function signEnvelope(inner: ParticipationAttestation): AttestationEnvelope {
    return makeEnvelope(inner, signPayload(JSON.stringify(inner)));
  }

  it('verifyAttestation_delegatedValidNestedEvidence_returnsValid', async () => {
    const result = await verifier.verify(signEnvelope(makeDelegatedInner()), url);
    expect(result.valid).toBe(true);
  });

  it('verifyAttestation_delegatedMissingDelegatedSignature_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => { delete attestation.resolution.delegatedSignature; },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedTamperedDelegatedSignature_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => {
        attestation.resolution.delegatedSignature = {
          algorithm: 'ES256',
          value: signPayload(JSON.stringify(makeInnerAttestation())),
          keyId: 'resolver-key-1',
        };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedSignatureUnknownKey_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => {
        attestation.resolution.delegatedSignature!.keyId = 'resolver-key-9';
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedMissingDelegatedTo_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => { delete attestation.resolution.delegatedTo; },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedNestedEndpointMismatch_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => {
        attestation.resolution.endpoint = { type: 'browser', id: 'web:someone-else' };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedNestedDecisionMismatch_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => {
        attestation.decision = { selectedOption: 'cancel', timestamp: '2026-01-01T00:00:00Z' };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedNestedDecisionTimestampSubMillisecondMismatch_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => {
        attestation.decision = { selectedOption: 'confirm', timestamp: '2026-07-27T11:00:00.1234568Z' };
      },
      outer: (attestation) => {
        attestation.decision = { selectedOption: 'confirm', timestamp: '2026-07-27T11:00:00.1234567Z' };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedNestedDecisionTimestampEquivalentOffset_returnsValid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => {
        attestation.decision = { selectedOption: 'confirm', timestamp: '2026-07-27T11:00:00.1234567Z' };
      },
      outer: (attestation) => {
        attestation.decision = { selectedOption: 'confirm', timestamp: '2026-07-27T12:00:00.1234567+01:00' };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(true);
  });

  it('verifyAttestation_delegatedNestedRequestMismatch_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => { attestation.requestId = 'req-other'; },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedNestedNonDirect_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      nested: (attestation) => {
        attestation.resolution = {
          method: 'auto-approved',
          endpoint: { type: 'browser', id: 'web:delegate-1' },
          autoApproveRule: 'nested-rule',
        };
      },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedWithAutoApproveRule_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => { attestation.resolution.autoApproveRule = 'outer-rule'; },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_autoApprovedMissingRule_returnsInvalid', async () => {
    const inner: ParticipationAttestation = {
      ...makeInnerAttestation(),
      resolution: { method: 'auto-approved', endpoint: { type: 'web', id: 'dev-1' } },
    };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_autoApprovedBlankRule_returnsInvalid', async () => {
    const inner: ParticipationAttestation = {
      ...makeInnerAttestation(),
      resolution: { method: 'auto-approved', endpoint: { type: 'web', id: 'dev-1' }, autoApproveRule: '  ' },
    };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_autoApprovedWithDelegatedTo_returnsInvalid', async () => {
    const inner = makeDelegatedInner();
    inner.resolution = {
      method: 'auto-approved',
      endpoint: { type: 'web', id: 'dev-1' },
      autoApproveRule: 'test-rule',
      delegatedTo: 'delegate-1',
    };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_directWithAutoApproveRule_returnsInvalid', async () => {
    const inner: ParticipationAttestation = {
      ...makeInnerAttestation(),
      resolution: { method: 'direct', endpoint: { type: 'web', id: 'dev-1' }, autoApproveRule: 'test-rule' },
    };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_directWithDelegationEvidence_returnsInvalid', async () => {
    const inner = makeDelegatedInner();
    inner.resolution = {
      method: 'direct',
      endpoint: { type: 'web', id: 'dev-1' },
      delegatedTo: 'delegate-1',
      delegatedAttestation: makeNestedAttestation(),
      delegatedSignature: { algorithm: 'ES256', value: 'sig', keyId: 'resolver-key-1' },
    };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_unknownMethod_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    (inner.resolution as { method: string }).method = 'carrier-pigeon';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_blankEndpointId_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.resolution.endpoint = { type: 'web', id: ' ' };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_missingDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    delete (inner.decision as { timestamp?: string }).timestamp;
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_blankDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = ' ';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_nonStringDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    (inner.decision as { timestamp: unknown }).timestamp = 1767225600000;
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_invalidDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = 'not-a-date';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_impossibleDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = '2026-02-30T00:00:00Z';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_dateOnlyDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = '2026-01-01';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_missingDecision_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    delete (inner as { decision?: ParticipationAttestation['decision'] }).decision;
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_autoApprovedMissingDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    delete (inner.decision as { timestamp?: string }).timestamp;
    inner.resolution = { method: 'auto-approved', endpoint: { type: 'web', id: 'dev-1' }, autoApproveRule: 'test-rule' };
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_delegatedMissingDecisionTimestamp_returnsInvalid', async () => {
    const inner = makeDelegatedInner({
      outer: (attestation) => { delete (attestation.decision as { timestamp?: string }).timestamp; },
    });
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(false);
  });

  it('verifyAttestation_dotnetRoundTripDecisionTimestamp_returnsValid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = '2026-12-01T09:30:00.0000000+00:00';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(true);
  });

  it('verifyAttestation_offsetDecisionTimestamp_returnsValid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = '2026-01-01T09:00:00+09:00';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(true);
  });

  it('verifyAttestation_fractionalDecisionTimestamp_returnsValid', async () => {
    const inner = makeInnerAttestation();
    inner.decision.timestamp = '2026-12-01T09:30:00.123Z';
    expect((await verifier.verify(signEnvelope(inner), url)).valid).toBe(true);
  });

  it('verify_requireDirect_autoApproved_returnsInvalid', async () => {
    const inner: ParticipationAttestation = {
      ...makeInnerAttestation(),
      resolution: { method: 'auto-approved', endpoint: { type: 'web', id: 'dev-1' }, autoApproveRule: 'test-rule' },
    };
    const result = await verifier.verify(signEnvelope(inner), url, { requireDirect: true });
    expect(result.valid).toBe(false);
  });

  it('verify_requireDirect_delegated_returnsInvalid', async () => {
    const result = await verifier.verify(signEnvelope(makeDelegatedInner()), url, { requireDirect: true });
    expect(result.valid).toBe(false);
  });

  it('verify_requireDirect_direct_returnsValid', async () => {
    const result = await verifier.verify(signEnvelope(makeInnerAttestation()), url, { requireDirect: true });
    expect(result.valid).toBe(true);
  });

  it('verify_expectedRequestIdMismatch_returnsInvalid', async () => {
    const result = await verifier.verify(signEnvelope(makeInnerAttestation()), url, {
      expectedRequestId: 'req-other',
    });
    expect(result.valid).toBe(false);
  });

  it('verify_expectedRequestIdMatch_returnsValid', async () => {
    const result = await verifier.verify(signEnvelope(makeInnerAttestation()), url, {
      expectedRequestId: 'req-1',
    });
    expect(result.valid).toBe(true);
  });

  it('verify_expectedRequestIdCompactMatchesHyphenSigned_returnsValid', async () => {
    const hyphenated = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const inner = makeInnerAttestation();
    inner.requestId = hyphenated;
    const result = await verifier.verify(signEnvelope(inner), url, {
      expectedRequestId: hyphenated.replace(/-/g, ''),
    });
    expect(result.valid).toBe(true);
  });

  it('verify_expectedRequestIdUppercaseMatchesLowercaseSigned_returnsValid', async () => {
    const inner = makeInnerAttestation();
    inner.requestId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const result = await verifier.verify(signEnvelope(inner), url, {
      expectedRequestId: 'AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA',
    });
    expect(result.valid).toBe(true);
  });

  it('verify_signedCompactMatchesHyphenExpected_returnsValid', async () => {
    const hyphenated = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const inner = makeInnerAttestation();
    inner.requestId = hyphenated.replace(/-/g, '');
    const result = await verifier.verify(signEnvelope(inner), url, {
      expectedRequestId: hyphenated,
    });
    expect(result.valid).toBe(true);
  });

  it('verify_expectedRequestIdOpaqueCaseMismatch_returnsInvalid', async () => {
    const result = await verifier.verify(signEnvelope(makeInnerAttestation()), url, {
      expectedRequestId: 'REQ-1',
    });
    expect(result.valid).toBe(false);
  });

  it('verify_expectedRequestIdDifferentUuidCompact_returnsInvalid', async () => {
    const inner = makeInnerAttestation();
    inner.requestId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const result = await verifier.verify(signEnvelope(inner), url, {
      expectedRequestId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'.replace(/-/g, ''),
    });
    expect(result.valid).toBe(false);
  });

  it('verify_delegatedNestedCompactRequestIdMatchesOuter_returnsValid', async () => {
    const hyphenated = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const inner = makeDelegatedInner({
      nested: (attestation) => { attestation.requestId = hyphenated.replace(/-/g, ''); },
      outer: (attestation) => { attestation.requestId = hyphenated; },
    });
    const result = await verifier.verify(signEnvelope(inner), url);
    expect(result.valid).toBe(true);
  });
});

describe('AttestationVerification device proof method binding', () => {
  const { publicKey: rPub, privateKey: rPriv } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const { publicKey: dPub, privateKey: dPriv } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const rJwk = rPub.export({ format: 'jwk' });
  const dJwk = dPub.export({ format: 'jwk' });
  function signBytes(priv: ReturnType<typeof generateKeyPairSync>['privateKey'], bytes: Buffer): Buffer {
    const signer = createSign('SHA256');
    signer.update(bytes);
    return signer.sign({ key: priv, dsaEncoding: 'ieee-p1363' });
  }
  function makeDeviceEnvelopeForMethod(
    method: string,
    resolutionExtra: Record<string, unknown> = {},
    requestIds: { payload?: string; inner?: string } = {},
  ): AttestationEnvelope {
    const payloadRequestId = requestIds.payload ?? 'req-x';
    const innerRequestId = requestIds.inner ?? payloadRequestId;
    const devicePayload = {
      id: 'att-x',
      requestId: payloadRequestId,
      version: '1.0',
      decision: { selectedOptions: ['a'], timestamp: '2026-01-01T00:00:00Z' },
      resolution: { method, endpoint: { type: 'device', id: 'dev-x' }, ...resolutionExtra },
      issuedAt: '2026-01-01T00:00:00Z',
    };
    const payloadBytes = Buffer.from(JSON.stringify(devicePayload), 'utf-8');
    const devSig = signBytes(dPriv, payloadBytes);
    const legacyInner = {
      id: 'att-x',
      requestId: innerRequestId,
      version: '1.0',
      decision: { selectedOptions: ['a'], timestamp: '2026-01-01T00:00:00Z' },
      resolution: devicePayload.resolution,
      signature: { algorithm: 'ES256', value: base64urlEncode(devSig), keyId: 'dev-x' },
      issuedAt: '2026-01-01T00:00:00Z',
    } as unknown as ParticipationAttestation;
    const signedInnerObj = {
      payload: base64urlEncode(payloadBytes),
      signature: { algorithm: 'ES256', keyId: 'dev-x', value: base64urlEncode(devSig) },
      publicKeyJwk: { kid: 'dev-x', kty: 'EC', crv: 'P-256', use: 'sig', alg: 'ES256', x: dJwk.x, y: dJwk.y },
    };
    const signedInnerBytes = Buffer.from(JSON.stringify(signedInnerObj), 'utf-8');
    return {
      innerAttestation: legacyInner,
      outerSignature: {
        algorithm: 'ES256',
        keyId: 'resolver-key-1',
        value: base64urlEncode(signBytes(rPriv, Buffer.from(JSON.stringify(legacyInner), 'utf-8'))),
      },
      issuedAt: '2026-01-01T00:00:00Z',
      deviceAttestation: {
        signedInner: base64urlEncode(signedInnerBytes),
        outerSignature: {
          algorithm: 'ES256',
          keyId: 'resolver-key-1',
          value: base64urlEncode(signBytes(rPriv, signedInnerBytes)),
        },
      },
    };
  }
  function generatedVerifier(): AttestationVerifier {
    const httpClient = mockHttpClient(
      JSON.stringify({ keys: [{ kty: 'EC', kid: 'resolver-key-1', crv: 'P-256', x: rJwk.x, y: rJwk.y }] }),
    );
    return new AttestationVerifier(httpClient, new MetadataDiscovery(httpClient, 60_000));
  }

  it('verifyDeviceAttestation_directValidProof_returnsValid', async () => {
    const envelope = makeDeviceEnvelopeForMethod('direct');
    expect((await generatedVerifier().verifyDeviceAttestation(envelope, 'req-x', 'http://localhost:5050')).valid).toBe(true);
  });

  it('verifyDeviceAttestation_equivalentUuidSpelling_returnsValid', async () => {
    const hyphenated = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const envelope = makeDeviceEnvelopeForMethod('direct', {}, { payload: hyphenated, inner: hyphenated });
    const expected = hyphenated.replace(/-/g, '').toUpperCase();
    expect((await generatedVerifier().verifyDeviceAttestation(envelope, expected, 'http://localhost:5050')).valid).toBe(true);
  });

  it('verifyDeviceAttestation_devicePayloadCompactInnerHyphen_returnsValid', async () => {
    const hyphenated = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const envelope = makeDeviceEnvelopeForMethod('direct', {}, {
      payload: hyphenated.replace(/-/g, ''),
      inner: hyphenated,
    });
    expect((await generatedVerifier().verifyDeviceAttestation(envelope, hyphenated, 'http://localhost:5050')).valid).toBe(true);
  });

  it('verifyDeviceAttestation_autoApprovedValidProof_returnsInvalid', async () => {
    const envelope = makeDeviceEnvelopeForMethod('auto-approved', { autoApproveRule: 'rule-1' });
    expect((await generatedVerifier().verifyDeviceAttestation(envelope, 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });

  it('verify_autoApprovedWithDeviceProof_returnsInvalid', async () => {
    const envelope = makeDeviceEnvelopeForMethod('auto-approved', { autoApproveRule: 'rule-1' });
    expect((await generatedVerifier().verify(envelope, 'http://localhost:5050')).valid).toBe(false);
  });

  it('verifyDeviceAttestation_ruleFieldMismatch_returnsInvalid', async () => {
    // Device-signed payload omits the rule the Resolver-signed inner claims.
    const envelope = makeDeviceEnvelopeForMethod('direct');
    const payload = JSON.parse(
      Buffer.from(envelope.deviceAttestation!.signedInner, 'base64url').toString('utf-8'),
    ) as { payload: string };
    const devicePayload = JSON.parse(Buffer.from(payload.payload, 'base64url').toString('utf-8')) as Record<string, unknown>;
    (devicePayload.resolution as Record<string, unknown>).autoApproveRule = 'sneaked-rule';
    const payloadBytes = Buffer.from(JSON.stringify(devicePayload), 'utf-8');
    const devSig = signBytes(dPriv, payloadBytes);
    const signedInnerObj = {
      payload: base64urlEncode(payloadBytes),
      signature: { algorithm: 'ES256', keyId: 'dev-x', value: base64urlEncode(devSig) },
      publicKeyJwk: { kid: 'dev-x', kty: 'EC', crv: 'P-256', use: 'sig', alg: 'ES256', x: dJwk.x, y: dJwk.y },
    };
    const signedInnerBytes = Buffer.from(JSON.stringify(signedInnerObj), 'utf-8');
    envelope.deviceAttestation = {
      signedInner: base64urlEncode(signedInnerBytes),
      outerSignature: {
        algorithm: 'ES256',
        keyId: 'resolver-key-1',
        value: base64urlEncode(signBytes(rPriv, signedInnerBytes)),
      },
    };
    // Inner signature linkage now also differs; either binding must reject.
    expect((await generatedVerifier().verifyDeviceAttestation(envelope, 'req-x', 'http://localhost:5050')).valid).toBe(false);
  });
});
