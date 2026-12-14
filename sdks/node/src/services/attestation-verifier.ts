import { createPublicKey, createVerify, verify as cryptoVerify } from 'node:crypto';
import type {
  AttestationEnvelope,
  DeviceAttestation,
  Jwk,
  JwkSet,
  ParticipationAttestation,
  SignatureInfo,
  VerificationResult,
} from '../domain/types.js';
import type { HttpClient } from '../infrastructure/http-client.js';
import type { MetadataDiscovery } from '../infrastructure/metadata-discovery.js';

export interface VerifyDeviceAttestationOptions {
  /** When true, a missing device proof is rejected instead of Resolver-only verification. */
  requireDevice?: boolean;
  /** Expected request ID the verified decision must be bound to. */
  expectedRequestId?: string;
}

/**
 * Verifies attestation envelope signatures using the Resolver's JWKS.
 */
export class AttestationVerifier {
  private readonly httpClient: HttpClient;
  private readonly discovery: MetadataDiscovery;

  constructor(httpClient: HttpClient, discovery: MetadataDiscovery) {
    this.httpClient = httpClient;
    this.discovery = discovery;
  }

  async verify(envelope: AttestationEnvelope, resolverBaseUrl: string): Promise<VerificationResult> {
    return this.verifyWithOptions(envelope, resolverBaseUrl, {});
  }

  async verifyDeviceAttestation(
    envelope: AttestationEnvelope,
    expectedRequestId: string,
    resolverBaseUrl: string,
  ): Promise<VerificationResult> {
    return this.verifyWithOptions(envelope, resolverBaseUrl, {
      requireDevice: true,
      expectedRequestId,
    });
  }

  private async verifyWithOptions(
    envelope: AttestationEnvelope,
    resolverBaseUrl: string,
    options: VerifyDeviceAttestationOptions,
  ): Promise<VerificationResult> {
    const jwks = await this.fetchJwks(resolverBaseUrl);
    if (jwks instanceof Error) {
      return { valid: false, error: jwks.message };
    }

    // System.Text.Json emits supplementary characters as two uppercase UTF-16
    // escapes. Older JS signers may instead have signed the literal UTF-8.
    const json = JSON.stringify(envelope.innerAttestation);
    const canonical = json.replace(/[\uD800-\uDFFF]/g, unit =>
      '\\u' + unit.charCodeAt(0).toString(16).toUpperCase(),
    );
    const check = (text: string) =>
      verifyResolverSignature(Buffer.from(text, 'utf8'), envelope.outerSignature, jwks);
    let legacy = check(canonical);
    if (!legacy.valid && !legacy.error && canonical !== json) {
      legacy = check(json);
    }
    if (legacy.error) {
      return { valid: false, error: legacy.error };
    }
    if (!legacy.valid) {
      return { valid: false, error: 'Signature verification failed' };
    }

    const deviceProof = envelope.deviceAttestation;
    if (!deviceProof) {
      if (options.requireDevice) {
        return { valid: false, error: 'Device attestation is required but missing' };
      }
      return { valid: true };
    }

    return this.verifyDeviceLayer(envelope, deviceProof, jwks, options.expectedRequestId);
  }

  private verifyDeviceLayer(
    envelope: AttestationEnvelope,
    deviceProof: DeviceAttestation,
    jwks: JwkSet,
    expectedRequestId?: string,
  ): VerificationResult {
    let signedInnerBytes: Buffer;
    let payloadBytes: Buffer;
    let signedInner: unknown;
    try {
      signedInnerBytes = strictBase64urlDecode(deviceProof.signedInner);
      signedInner = JSON.parse(signedInnerBytes.toString('utf-8')) as unknown;
    } catch {
      return { valid: false, error: 'Device attestation signedInner is invalid' };
    }

    if (deviceProof.outerSignature.keyId !== envelope.outerSignature.keyId) {
      return { valid: false, error: 'Device attestation Resolver key does not match envelope Resolver key' };
    }

    const resolver = verifyResolverSignature(signedInnerBytes, deviceProof.outerSignature, jwks);
    if (resolver.error) {
      return { valid: false, error: resolver.error };
    }
    if (!resolver.valid) {
      return { valid: false, error: 'Device attestation Resolver signature verification failed' };
    }

    if (!isRecord(signedInner) || Object.keys(signedInner).length !== 3) {
      return { valid: false, error: 'Device attestation signedInner shape is invalid' };
    }
    const payload = signedInner.payload;
    const deviceSignature = signedInner.signature as SignatureInfo | undefined;
    const publicKeyJwk = signedInner.publicKeyJwk as Jwk | undefined;
    if (
      typeof payload !== 'string' ||
      !isRecord(deviceSignature) ||
      !isRecord(publicKeyJwk) ||
      typeof deviceSignature.algorithm !== 'string' ||
      typeof deviceSignature.value !== 'string' ||
      typeof deviceSignature.keyId !== 'string' ||
      publicKeyJwk.kty !== 'EC' ||
      publicKeyJwk.crv !== 'P-256' ||
      typeof publicKeyJwk.kid !== 'string' ||
      typeof publicKeyJwk.x !== 'string' ||
      typeof publicKeyJwk.y !== 'string' ||
      publicKeyJwk.alg !== 'ES256' ||
      publicKeyJwk.use !== 'sig'
    ) {
      return { valid: false, error: 'Device attestation signedInner shape is invalid' };
    }
    if (deviceSignature.algorithm !== 'ES256') {
      return { valid: false, error: 'Device attestation signature algorithm is unsupported' };
    }
    if (
      envelope.innerAttestation.signature.algorithm !== deviceSignature.algorithm ||
      envelope.innerAttestation.signature.value !== deviceSignature.value ||
      envelope.innerAttestation.signature.keyId !== deviceSignature.keyId
    ) {
      return { valid: false, error: 'Device attestation inner signature linkage is invalid' };
    }
    let linkageOk =
      deviceSignature.keyId === publicKeyJwk.kid &&
      publicKeyJwk.kid === envelope.innerAttestation.resolution.endpoint.id;
    if (linkageOk) {
      try {
        linkageOk =
          strictBase64urlDecode(publicKeyJwk.x).length === 32 &&
          strictBase64urlDecode(publicKeyJwk.y).length === 32;
      } catch {
        linkageOk = false;
      }
    }
    if (!linkageOk) {
      return { valid: false, error: 'Device attestation key linkage is invalid' };
    }

    try {
      payloadBytes = strictBase64urlDecode(payload);
    } catch {
      return { valid: false, error: 'Device attestation payload is invalid' };
    }

    let devicePayload: unknown;
    try {
      devicePayload = JSON.parse(payloadBytes.toString('utf-8')) as unknown;
    } catch {
      return { valid: false, error: 'Device attestation payload is invalid' };
    }
    if (!isRecord(devicePayload)) {
      return { valid: false, error: 'Device attestation payload is invalid' };
    }

    const mismatch = findFieldMismatch(envelope.innerAttestation, devicePayload);
    if (mismatch) {
      return { valid: false, error: `Device attestation field mismatch: ${mismatch}` };
    }
    if (expectedRequestId !== undefined && devicePayload.requestId !== expectedRequestId) {
      return { valid: false, error: 'Device attestation requestId does not match expected request' };
    }

    let deviceSignatureBytes: Buffer;
    try {
      deviceSignatureBytes = strictBase64urlDecode(deviceSignature.value);
    } catch {
      return { valid: false, error: 'Device attestation signature is invalid' };
    }
    if (deviceSignatureBytes.length !== 64) {
      return { valid: false, error: 'Device attestation signature is invalid' };
    }
    if (!verifyES256(payloadBytes, deviceSignatureBytes, publicKeyJwk)) {
      return { valid: false, error: 'Device attestation signature verification failed' };
    }

    return { valid: true };
  }

  private async fetchJwks(resolverBaseUrl: string): Promise<JwkSet | Error> {
    const metadata = await this.discovery.getMetadata(resolverBaseUrl);
    if (!metadata) {
      return new Error('Could not discover Resolver metadata');
    }
    const jwksResponse = await this.httpClient.get(metadata.endpoints.keys);
    if (!jwksResponse.ok) {
      return new Error('Could not fetch Resolver JWKS');
    }
    try {
      const jwks = JSON.parse(jwksResponse.body) as JwkSet;
      if (!Array.isArray(jwks.keys)) {
        return new Error('Could not parse JWKS response');
      }
      return jwks;
    } catch {
      return new Error('Could not parse JWKS response');
    }
  }
}

function verifyResolverSignature(
  payload: Buffer,
  signature: SignatureInfo,
  jwks: JwkSet,
): { valid: boolean; error?: string } {
  const { keyId, algorithm, value } = signature;
  const matchingKey = jwks.keys.find((k) => k.kid === keyId);
  if (!matchingKey) {
    return { valid: false, error: `Key '${keyId}' not found in Resolver JWKS` };
  }
  if (algorithm !== 'ES256' && algorithm !== 'EdDSA') {
    return { valid: false, error: `Unsupported signature algorithm '${algorithm}'` };
  }
  if (algorithm === 'ES256' && (matchingKey.kty !== 'EC' || matchingKey.crv !== 'P-256')) {
    return { valid: false, error: 'Key type mismatch for algorithm' };
  }
  if (algorithm === 'EdDSA' && (matchingKey.kty !== 'OKP' || matchingKey.crv !== 'Ed25519')) {
    return { valid: false, error: 'Key type mismatch for algorithm' };
  }
  let signatureBytes: Buffer;
  try {
    signatureBytes = strictBase64urlDecode(value);
  } catch {
    return { valid: false, error: 'Signature is not valid base64url' };
  }
  const valid =
    algorithm === 'ES256'
      ? verifyES256(payload, signatureBytes, matchingKey)
      : verifyEdDSA(payload, signatureBytes, matchingKey);
  return { valid };
}

function verifyES256(payload: Buffer, signature: Buffer, key: Jwk): boolean {
  if (!key.x || !key.y || signature.length !== 64) return false;
  try {
    const keyObject = createPublicKey({
      key: { kty: 'EC', crv: 'P-256', x: key.x, y: key.y },
      format: 'jwk',
    });
    const verifier = createVerify('SHA256');
    verifier.update(payload);
    return verifier.verify({ key: keyObject, dsaEncoding: 'ieee-p1363' }, signature);
  } catch {
    return false;
  }
}

function verifyEdDSA(payload: Buffer, signature: Buffer, key: Jwk): boolean {
  if (!key.x) return false;
  try {
    const keyObject = createPublicKey({
      key: { kty: 'OKP', crv: 'Ed25519', x: key.x },
      format: 'jwk',
    });
    return cryptoVerify(null, payload, keyObject, signature);
  } catch {
    return false;
  }
}

function strictBase64urlDecode(encoded: string): Buffer {
  if (
    typeof encoded !== 'string' ||
    encoded.length === 0 ||
    !/^[A-Za-z0-9_-]+$/.test(encoded)
  ) {
    throw new Error('invalid base64url');
  }
  const decoded = Buffer.from(encoded, 'base64url');
  if (decoded.toString('base64url') !== encoded) {
    throw new Error('invalid base64url');
  }
  return decoded;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function findFieldMismatch(
  inner: ParticipationAttestation,
  devicePayload: Record<string, unknown>,
): string | undefined {
  if (devicePayload.id !== inner.id) return 'id';
  if (devicePayload.requestId !== inner.requestId) return 'requestId';
  if (devicePayload.version !== inner.version) return 'version';
  if (!sameInstant(devicePayload.issuedAt, inner.issuedAt)) return 'issuedAt';

  const decision = devicePayload.decision;
  if (!isRecord(decision) || !sameInstant(decision.timestamp, inner.decision.timestamp)) {
    return 'decision.timestamp';
  }
  if (!sameDecisionValue(decision.selectedOption, inner.decision.selectedOption)) {
    return 'decision.selectedOption';
  }
  if (!sameDecisionValue(decision.selectedOptions, inner.decision.selectedOptions)) {
    return 'decision.selectedOptions';
  }
  if (!sameDecisionValue(decision.value, inner.decision.value)) {
    return 'decision.value';
  }

  const resolution = devicePayload.resolution;
  if (!isRecord(resolution) || resolution.method !== inner.resolution.method) {
    return 'resolution.method';
  }
  const endpoint = resolution.endpoint;
  if (
    !isRecord(endpoint) ||
    endpoint.type !== inner.resolution.endpoint.type ||
    endpoint.id !== inner.resolution.endpoint.id
  ) {
    return 'resolution.endpoint';
  }
  return undefined;
}

function sameInstant(a: unknown, b: string): boolean {
  if (typeof a !== 'string') return false;
  const aTime = Date.parse(a);
  const bTime = Date.parse(b);
  return Number.isFinite(aTime) && Number.isFinite(bTime) && aTime === bTime;
}

function sameDecisionValue(a: unknown, b: unknown): boolean {
  if (a === undefined && b === undefined) return true;
  if (Array.isArray(a) && Array.isArray(b)) {
    return a.length === b.length && a.every((value, index) => value === b[index]);
  }
  return a === b;
}
