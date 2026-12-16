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
import { requestIdsMatch } from './request-id.js';
import type { HttpClient } from '../infrastructure/http-client.js';
import type { MetadataDiscovery } from '../infrastructure/metadata-discovery.js';

export interface VerifyDeviceAttestationOptions {
  /** When true, a missing device proof is rejected instead of Resolver-only verification. */
  requireDevice?: boolean;
  /** Expected request ID the verified decision must be bound to. */
  expectedRequestId?: string;
}

export interface CrossProviderVerification {
  /** Independently admitted HTTPS origin of the forwarding destination. */
  resolverUrl: string;
  /** Child request ID retained from the forwarding grant. */
  requestId: string;
  /** Account ID bound to the forwarding grant. */
  delegatedTo: string;
}

export interface VerifyOptions {
  /**
   * When true, only a direct resolution satisfies verification. Automated
   * (auto-approved, including historical spellings) and delegated results
   * are rejected even when their evidence is otherwise valid.
   */
  requireDirect?: boolean;
  /** Expected request ID the attested decision must be bound to. */
  expectedRequestId?: string;
  /** When supplied, accept only the pinned cross-provider select profile. */
  crossProvider?: CrossProviderVerification;
}

type CanonicalResolutionMethod = 'direct' | 'auto-approved' | 'delegated';

/**
 * Verifies attestation envelope signatures using the Resolver's JWKS.
 */
export class AttestationVerifier {
  private readonly httpClient: HttpClient;
  private readonly discovery: MetadataDiscovery;

  constructor(
    httpClient: HttpClient,
    discovery: MetadataDiscovery,
    private readonly pinResolverOrigin = false,
  ) {
    this.httpClient = httpClient;
    this.discovery = discovery;
  }

  async verify(
    envelope: AttestationEnvelope,
    resolverBaseUrl: string,
    options: VerifyOptions = {},
  ): Promise<VerificationResult> {
    return this.verifyWithOptions(envelope, resolverBaseUrl, {
      requireDirect: options.requireDirect,
      crossProvider: options.crossProvider,
      expectedRequestId: options.expectedRequestId,
    });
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
    options: VerifyDeviceAttestationOptions & VerifyOptions,
  ): Promise<VerificationResult> {
    if (!isEnvelope(envelope)) {
      return { valid: false, error: 'Attestation envelope is invalid' };
    }

    if (options.crossProvider !== undefined) {
      return this.verifyForwarded(envelope, resolverBaseUrl, options);
    }

    const jwks = await this.fetchJwks(resolverBaseUrl);
    if (jwks instanceof Error) {
      return { valid: false, error: jwks.message };
    }

    // The outer signature covers the whole inner attestation exactly as
    // received, including its signed method spelling and evidence fields.
    const outer = verifySignedJson(envelope.innerAttestation, envelope.outerSignature, jwks);
    if (outer.error) {
      return { valid: false, error: outer.error };
    }
    if (!outer.valid) {
      return { valid: false, error: 'Signature verification failed' };
    }

    let evidenceError: string | undefined;
    try {
      evidenceError = validateResolutionEvidence(
        envelope.innerAttestation,
        jwks,
        envelope.outerSignature.keyId,
      );
    } catch {
      evidenceError = 'Attestation resolution evidence is invalid';
    }
    if (evidenceError) {
      return { valid: false, error: evidenceError };
    }

    const method = canonicalResolutionMethod(envelope.innerAttestation.resolution.method);
    if ((options.requireDirect || options.requireDevice) && method !== 'direct') {
      return { valid: false, error: 'A direct resolution is required' };
    }
    if (
      options.expectedRequestId !== undefined &&
      !requestIdsMatch(options.expectedRequestId, envelope.innerAttestation.requestId)
    ) {
      return { valid: false, error: 'Attestation requestId does not match expected request' };
    }

    const deviceProof = envelope.deviceAttestation;
    if (!deviceProof) {
      if (options.requireDevice) {
        return { valid: false, error: 'Device attestation is required but missing' };
      }
      return { valid: true };
    }

    // Embedded device proof is direct-device evidence only; it never
    // upgrades an automated or delegated result.
    if (method !== 'direct') {
      return { valid: false, error: 'Device attestation is only valid for direct resolutions' };
    }

    return this.verifyDeviceLayer(envelope, deviceProof, jwks, options.expectedRequestId);
  }

  private async verifyForwarded(
    envelope: AttestationEnvelope,
    resolverBaseUrl: string,
    options: VerifyDeviceAttestationOptions & VerifyOptions,
  ): Promise<VerificationResult> {
    const { crossProvider, expectedRequestId } = options;
    const home = httpsOrigin(resolverBaseUrl);
    const remote = httpsOrigin(crossProvider?.resolverUrl);
    const childId = crossProvider?.requestId;
    const delegatedTo = crossProvider?.delegatedTo;
    if (
      !home || !remote || home === remote ||
      !isNonblank(expectedRequestId) || !isNonblank(childId) || !isNonblank(delegatedTo) ||
      requestIdsMatch(expectedRequestId, childId)
    ) {
      return { valid: false, error: 'Cross-provider verification requires distinct origins and pinned request and delegate IDs' };
    }
    if (options.requireDirect || options.requireDevice) {
      return { valid: false, error: 'Cross-provider delegation cannot satisfy direct or device evidence requirements' };
    }

    const parent = envelope.innerAttestation;
    const homeKeys = await this.fetchJwks(home, true);
    if (homeKeys instanceof Error) return { valid: false, error: homeKeys.message };
    const homeKey = profileSigningKey(envelope.outerSignature, homeKeys);
    if (!homeKey || !verifySignedJson(parent, envelope.outerSignature, homeKeys).valid) {
      return { valid: false, error: 'Cross-provider parent signature verification failed' };
    }

    const resolution = parent.resolution;
    const forwarded = resolution?.forwarded;
    const endpointId = `web:${delegatedTo}`;
    if (
      !requestIdsMatch(expectedRequestId, parent.requestId) || parent.version !== '1.0' ||
      !isSingleChoice(parent.decision) || !parseInstant(parent.decision.timestamp) ||
      !isRecord(resolution) || resolution.method !== 'delegated' ||
      resolution.delegatedTo !== delegatedTo || resolution.autoApproveRule != null ||
      resolution.delegatedAttestation != null || resolution.delegatedSignature != null ||
      !isBrowserEndpoint(resolution.endpoint, endpointId) || envelope.deviceAttestation != null ||
      !isRecord(forwarded) || forwarded.profile !== 'ohpp-cross-provider-1' ||
      httpsOrigin(forwarded.resolver) !== remote || !requestIdsMatch(childId, forwarded.requestId) ||
      !isEnvelope(forwarded.attestation)
    ) {
      return { valid: false, error: 'Cross-provider parent does not match the pinned forwarding record' };
    }

    const child = forwarded.attestation;
    const answer = child.innerAttestation;
    if (
      child.deviceAttestation != null || !requestIdsMatch(childId, answer.requestId) ||
      answer.version !== parent.version || !isRecord(answer.resolution) ||
      answer.resolution.method !== 'direct' || !isBrowserEndpoint(answer.resolution.endpoint, endpointId) ||
      !isSingleChoice(answer.decision) || answer.decision.selectedOption !== parent.decision.selectedOption ||
      answer.decision.timestamp !== parent.decision.timestamp
    ) {
      return { valid: false, error: 'Cross-provider child does not match the expected direct browser answer' };
    }

    const remoteKeys = await this.fetchJwks(remote, true);
    if (remoteKeys instanceof Error) return { valid: false, error: remoteKeys.message };
    const remoteKey = profileSigningKey(child.outerSignature, remoteKeys);
    if (!remoteKey || !verifySignedJson(answer, child.outerSignature, remoteKeys).valid) {
      return { valid: false, error: 'Cross-provider child signature verification failed' };
    }
    if (homeKey.x === remoteKey.x && homeKey.y === remoteKey.y) {
      return { valid: false, error: 'Cross-provider signatures must use independent key material' };
    }
    const evidenceError = validateResolutionEvidence(answer, remoteKeys, child.outerSignature.keyId);
    return evidenceError ? { valid: false, error: evidenceError } : { valid: true };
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
    if (expectedRequestId !== undefined && !requestIdsMatch(expectedRequestId, devicePayload.requestId)) {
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

  private async fetchJwks(resolverBaseUrl: string, pinned = this.pinResolverOrigin): Promise<JwkSet | Error> {
    const metadata = await this.discovery.getMetadata(resolverBaseUrl, pinned);
    if (!metadata) {
      return new Error('Could not discover Resolver metadata');
    }
    const jwksResponse = pinned
      ? await this.httpClient.get(metadata.endpoints.keys, undefined, true)
      : await this.httpClient.get(metadata.endpoints.keys);
    if (!jwksResponse.ok) {
      return new Error('Could not fetch Resolver JWKS');
    }
    try {
      const jwks = JSON.parse(jwksResponse.body) as JwkSet;
      if (!Array.isArray(jwks.keys) || !jwks.keys.every(isRecord)) {
        return new Error('Could not parse JWKS response');
      }
      return jwks;
    } catch {
      return new Error('Could not parse JWKS response');
    }
  }
}

function isEnvelope(value: unknown): value is AttestationEnvelope {
  return isRecord(value) && isRecord(value.innerAttestation) && isRecord(value.outerSignature);
}

function httpsOrigin(value: unknown): string | undefined {
  if (typeof value !== 'string' || !/^https:\/\/[^/\\?#\s]+\/?$/i.test(value)) return undefined;
  try {
    const url = new URL(value);
    return url.username || url.password ? undefined : url.origin;
  } catch {
    return undefined;
  }
}

function isBrowserEndpoint(endpoint: unknown, expectedId: string): boolean {
  return isRecord(endpoint) && endpoint.type === 'browser' && endpoint.id === expectedId;
}

function isSingleChoice(decision: ParticipationAttestation['decision']): boolean {
  return isRecord(decision) && isNonblank(decision.selectedOption) &&
    decision.selectedOptions == null && decision.value == null;
}

function profileSigningKey(signature: SignatureInfo, jwks: JwkSet): Jwk | undefined {
  if (signature.algorithm !== 'ES256' || !isNonblank(signature.keyId)) return undefined;
  const matches = jwks.keys.filter((key) => key.kid === signature.keyId);
  const key = matches[0];
  if (matches.length !== 1 || key.kty !== 'EC' || key.crv !== 'P-256') return undefined;
  // Enforce canonical coordinates so equality is a comparison of key material.
  try {
    if (key.x && key.y &&
        strictBase64urlDecode(key.x).length === 32 && strictBase64urlDecode(key.y).length === 32) {
      return key;
    }
  } catch {
    return undefined;
  }
  return undefined;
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
  if (!requestIdsMatch(inner.requestId, devicePayload.requestId)) return 'requestId';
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
  if (resolution.forwarded != null) return 'resolution.forwarded';
  if (!sameOptionalString(resolution.autoApproveRule, inner.resolution.autoApproveRule)) {
    return 'resolution.autoApproveRule';
  }
  if (!sameOptionalString(resolution.delegatedTo, inner.resolution.delegatedTo)) {
    return 'resolution.delegatedTo';
  }
  if (!sameDelegatedEvidence(resolution, inner.resolution)) {
    return 'resolution.delegatedAttestation';
  }
  return undefined;
}

function sameOptionalString(a: unknown, b: string | undefined): boolean {
  if (a === undefined && b === undefined) return true;
  return a === b;
}

function sameDelegatedEvidence(
  deviceResolution: Record<string, unknown>,
  innerResolution: ParticipationAttestation['resolution'],
): boolean {
  const deviceNested = deviceResolution.delegatedAttestation;
  const deviceSignature = deviceResolution.delegatedSignature;
  const innerNested = innerResolution.delegatedAttestation;
  const innerSignature = innerResolution.delegatedSignature;
  if (deviceNested === undefined && innerNested === undefined) {
    return deviceSignature === undefined && innerSignature === undefined;
  }
  if (!isRecord(deviceNested) || !isRecord(innerNested)) return false;
  if (JSON.stringify(deviceNested) !== JSON.stringify(innerNested)) return false;
  if (deviceSignature === undefined && innerSignature === undefined) return true;
  if (!isRecord(deviceSignature) || !isRecord(innerSignature)) return false;
  return (
    deviceSignature.algorithm === innerSignature.algorithm &&
    deviceSignature.value === innerSignature.value &&
    deviceSignature.keyId === innerSignature.keyId
  );
}

const ISO_INSTANT = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:\d{2})$/;

function parseInstant(value: unknown): { seconds: number; fraction: string } | undefined {
  if (typeof value !== 'string') return undefined;
  const match = ISO_INSTANT.exec(value);
  if (!match) return undefined;
  const [, year, month, day, hour, minute, second, fraction = '', offset] = match;
  // Parse only whole seconds: Date.parse would collapse sub-millisecond
  // digits (.NET carries up to 7), so keep the fraction as digits.
  const time = Date.parse(
    `${year}-${month}-${day}T${hour}:${minute}:${second}${offset}`,
  );
  if (!Number.isFinite(time)) return undefined;
  const offsetMatch = offset === 'Z' ? undefined : /([+-])(\d{2}):(\d{2})$/.exec(offset);
  const offsetMinutes = offsetMatch
    ? (offsetMatch[1] === '-' ? -1 : 1) * (Number(offsetMatch[2]) * 60 + Number(offsetMatch[3]))
    : 0;
  const wall = new Date(time + offsetMinutes * 60_000);
  if (
    wall.getUTCFullYear() !== Number(year) ||
    wall.getUTCMonth() + 1 !== Number(month) ||
    wall.getUTCDate() !== Number(day) ||
    wall.getUTCHours() !== Number(hour) ||
    wall.getUTCMinutes() !== Number(minute) ||
    wall.getUTCSeconds() !== Number(second)
  ) {
    return undefined;
  }
  return { seconds: time / 1000, fraction };
}

function sameInstant(a: unknown, b: string): boolean {
  const left = parseInstant(a);
  const right = parseInstant(b);
  if (!left || !right || left.seconds !== right.seconds) return false;
  // Offsets are whole minutes, so fractions compare directly. Pad, never
  // truncate, so .123 equals .1230000 but .1234567 differs from .1234568.
  const width = Math.max(left.fraction.length, right.fraction.length);
  return left.fraction.padEnd(width, '0') === right.fraction.padEnd(width, '0');
}

function sameDecisionValue(a: unknown, b: unknown): boolean {
  if (a === undefined && b === undefined) return true;
  if (Array.isArray(a) && Array.isArray(b)) {
    return a.length === b.length && a.every((value, index) => value === b[index]);
  }
  return a === b;
}

function canonicalResolutionMethod(
  method: ParticipationAttestation['resolution']['method'],
): CanonicalResolutionMethod | undefined {
  if (method === 'direct') return 'direct';
  if (method === 'delegated') return 'delegated';
  if (method === 'auto-approved' || method === 'autoApproved' || method === 'auto_approved') {
    return 'auto-approved';
  }
  return undefined;
}

function isNonblank(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0;
}

function hasDelegationEvidence(resolution: ParticipationAttestation['resolution']): boolean {
  return (
    resolution.autoApproveRule != null ||
    resolution.delegatedTo != null ||
    resolution.delegatedAttestation != null ||
    resolution.delegatedSignature != null ||
    resolution.forwarded != null
  );
}

function validateResolutionEvidence(
  inner: ParticipationAttestation,
  jwks: JwkSet,
  outerKeyId: string,
): string | undefined {
  const resolution = inner.resolution;
  if (!isRecord(resolution) || !isRecord(resolution.endpoint)) {
    return 'Attestation resolution is invalid';
  }
  if (!isNonblank(resolution.endpoint.type) || !isNonblank(resolution.endpoint.id)) {
    return 'Attestation resolution endpoint is invalid';
  }
  if (!isRecord(inner.decision) || !parseInstant(inner.decision.timestamp)) {
    return 'Attestation decision timestamp is invalid';
  }

  if (resolution.forwarded != null) {
    return 'Cross-provider delegation requires explicit verification';
  }
  const method = canonicalResolutionMethod(resolution.method);
  if (!method) {
    return 'Attestation resolution method is unsupported';
  }

  if (method === 'direct') {
    return hasDelegationEvidence(resolution)
      ? 'Direct attestation must not carry rule or delegation evidence'
      : undefined;
  }

  if (method === 'auto-approved') {
    if (!isNonblank(resolution.autoApproveRule)) {
      return 'Auto-approved attestation requires an autoApproveRule';
    }
    if (
      resolution.delegatedTo != null ||
      resolution.delegatedAttestation != null ||
      resolution.delegatedSignature != null
    ) {
      return 'Auto-approved attestation must not carry delegation evidence';
    }
    return undefined;
  }

  // Delegated: same trusted Resolver, one hop. The nested attestation is
  // the delegate's own direct browser answer to the same request; the
  // provider signature over it is verified against the same JWKS.
  if (!isNonblank(resolution.delegatedTo)) {
    return 'Delegated attestation requires delegatedTo';
  }
  if (resolution.autoApproveRule != null) {
    return 'Delegated attestation must not carry an autoApproveRule';
  }
  const nested = resolution.delegatedAttestation;
  if (!isRecord(nested)) {
    return 'Delegated attestation requires delegatedAttestation';
  }
  const nestedSignature = resolution.delegatedSignature;
  if (!isRecord(nestedSignature)) {
    return 'Delegated attestation requires delegatedSignature';
  }
  if (nestedSignature.keyId !== outerKeyId) {
    return 'Delegated attestation signature key does not match the Resolver key';
  }
  if (nestedSignature.algorithm !== 'ES256') {
    return 'Delegated attestation signature algorithm is unsupported';
  }

  const nestedError = validateNestedAttestation(inner, nested, resolution.delegatedTo);
  if (nestedError) {
    return nestedError;
  }

  const delegated = verifySignedJson(nested, nestedSignature, jwks);
  if (delegated.error) {
    return delegated.error;
  }
  if (!delegated.valid) {
    return 'Delegated attestation signature verification failed';
  }
  return undefined;
}

function validateNestedAttestation(
  outer: ParticipationAttestation,
  nested: Record<string, unknown>,
  delegatedTo: string,
): string | undefined {
  const resolution = nested.resolution;
  const decision = nested.decision;
  if (!isRecord(resolution) || !isRecord(resolution.endpoint) || !isRecord(decision)) {
    return 'Delegated attestation nested evidence is invalid';
  }
  if (canonicalResolutionMethod(resolution.method as ParticipationAttestation['resolution']['method']) !== 'direct') {
    return 'Delegated attestation nested attestation must be direct';
  }
  if (resolution.endpoint.type !== 'browser' || resolution.endpoint.id !== `web:${delegatedTo}`) {
    return 'Delegated attestation nested endpoint does not match delegatedTo';
  }
  if (!requestIdsMatch(outer.requestId, nested.requestId) || nested.version !== outer.version) {
    return 'Delegated attestation nested attestation is bound to a different request';
  }
  if (!sameDecision(decision, outer.decision)) {
    return 'Delegated attestation nested decision does not match the outer decision';
  }
  if (hasDelegationEvidence(resolution as unknown as ParticipationAttestation['resolution'])) {
    return 'Delegated attestation nested attestation must not carry rule or delegation evidence';
  }
  return undefined;
}

function sameDecision(
  nestedDecision: Record<string, unknown>,
  outerDecision: ParticipationAttestation['decision'],
): boolean {
  if (!sameInstant(nestedDecision.timestamp, outerDecision.timestamp)) return false;
  if (!sameDecisionValue(nestedDecision.selectedOption, outerDecision.selectedOption)) return false;
  if (!sameDecisionValue(nestedDecision.selectedOptions, outerDecision.selectedOptions)) return false;
  return sameDecisionValue(nestedDecision.value, outerDecision.value);
}

function verifySignedJson(
  value: unknown,
  signature: SignatureInfo,
  jwks: JwkSet,
): { valid: boolean; error?: string } {
  // System.Text.Json emits supplementary characters as two uppercase UTF-16
  // escapes. Older JS signers may instead have signed the literal UTF-8.
  const json = JSON.stringify(value);
  const canonical = json.replace(/[\uD800-\uDFFF]/g, (unit) =>
    '\\u' + unit.charCodeAt(0).toString(16).toUpperCase(),
  );
  const check = (text: string) =>
    verifyResolverSignature(Buffer.from(text, 'utf8'), signature, jwks);
  let result = check(canonical);
  if (!result.valid && !result.error && canonical !== json) {
    result = check(json);
  }
  return result;
}
