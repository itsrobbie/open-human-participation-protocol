import { randomUUID } from 'node:crypto';
import type { CredentialStore } from '../domain/interfaces.js';
import type { OhppClientOptions } from '../domain/config.js';
import type {
  SendRequestParams,
  SendResult,
  StatusResult,
  CancelResult,
  VerificationResult,
  ParticipationRequest,
  AttestationEnvelope,
} from '../domain/types.js';
import {
  PROTOCOL_VERSION,
  DEFAULT_METADATA_CACHE_TTL_MS,
  DEFAULT_TIMEOUT_MS,
} from '../domain/constants.js';
import { HttpClient, extractError } from '../infrastructure/http-client.js';
import { MetadataDiscovery } from '../infrastructure/metadata-discovery.js';
import { AttestationVerifier } from './attestation-verifier.js';
import type { VerifyOptions } from './attestation-verifier.js';
import { canonicalUuid, normalizeRequestId, requestIdsMatch } from './request-id.js';
import { validateRequest } from './request-validator.js';

interface ParticipateResponse {
  requestId?: string;
}

interface StatusResponse {
  status?: string;
  attestation?: AttestationEnvelope;
}

function parseVersionMinor(version: unknown): number | null {
  const match = typeof version === 'string' && /^1\.(0|[1-9][0-9]{0,9})$/.exec(version);
  if (!match) return null;

  const minor = Number(match[1]);
  return minor <= 2_147_483_647 ? minor : null;
}

/**
 * Main SDK client for OHPP Requester applications.
 * Configured via constructor options object. Methods accept typed parameter objects.
 */
export class OhppRequesterClient {
  private readonly options: Required<Pick<OhppClientOptions, 'appId' | 'appName' | 'baseUrl' | 'callbackPath' | 'resolverUrl'>> & OhppClientOptions;
  private readonly credentialStore: CredentialStore;
  private readonly httpClient: HttpClient;
  private readonly discovery: MetadataDiscovery;
  private readonly verifier: AttestationVerifier;
  private readonly protocolVersion: string;
  private readonly pinResolverOrigin: boolean;

  constructor(options: OhppClientOptions) {
    this.validateOptions(options);
    this.options = options;
    this.credentialStore = options.credentialStore;
    this.protocolVersion = options.protocolVersion ?? PROTOCOL_VERSION;
    this.pinResolverOrigin = options.pinResolverOrigin === true;

    const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
    const cacheTtlMs = options.metadataCacheTtlMs ?? DEFAULT_METADATA_CACHE_TTL_MS;

    this.httpClient = new HttpClient(timeoutMs);
    this.discovery = new MetadataDiscovery(this.httpClient, cacheTtlMs);
    this.verifier = new AttestationVerifier(this.httpClient, this.discovery, this.pinResolverOrigin);
  }

  /**
   * Sends a participation request to the Resolver.
   */
  async sendRequest(params: SendRequestParams): Promise<SendResult> {
    // Validate params
    const validationError = validateRequest(params);
    if (validationError) {
      return { success: false, error: validationError };
    }

    const requestId = params.requestId === undefined ? randomUUID() : canonicalUuid(params.requestId);
    if (!requestId) {
      return { success: false, error: 'requestId must be a UUID' };
    }

    // Get credentials
    const credentials = await this.credentialStore.get(params.userId, this.options.resolverUrl);
    if (!credentials) {
      return { success: false, error: 'No registration for user' };
    }

    // Discover metadata
    const metadata = await this.discovery.getMetadata(this.options.resolverUrl, this.pinResolverOrigin);
    if (!metadata) {
      return { success: false, error: 'Resolver unreachable' };
    }

    const selectedMinor = parseVersionMinor(this.protocolVersion);
    const minMinor = parseVersionMinor(metadata.protocolVersion?.min);
    const maxMinor = parseVersionMinor(metadata.protocolVersion?.max);
    if (
      selectedMinor === null || minMinor === null || maxMinor === null ||
      selectedMinor < minMinor || selectedMinor > maxMinor
    ) {
      return { success: false, error: 'Protocol version mismatch with Resolver metadata' };
    }

    // Build request
    const request = this.buildRequest(params, requestId);

    // Send to Resolver
    const body = JSON.stringify(request);
    const response = await this.httpClient.post(metadata.endpoints.participate, body, {
      Authorization: `Bearer ${credentials.accessToken}`,
    }, this.pinResolverOrigin);

    if (!response.ok) {
      const error = extractError(response.body, response.status);
      return { success: false, error, httpStatus: response.status };
    }

    // Parse response
    let result: ParticipateResponse;
    try {
      result = JSON.parse(response.body) as ParticipateResponse;
    } catch {
      return { success: false, error: 'Could not parse participation response' };
    }

    if (typeof result?.requestId !== 'string' || !result.requestId) {
      return { success: false, error: 'Response missing requestId' };
    }
    if (!requestIdsMatch(request.id, result.requestId)) {
      return { success: false, error: 'Response requestId does not match submitted request id' };
    }

    return { success: true, requestId: request.id };
  }

  /**
   * Polls the Resolver for the current status of a participation request.
   *
   * Pass `{ requireDirect: true }` when only a direct resolution may drive
   * action: automated and delegated results then fail closed. A valid
   * direct device proof additionally requires
   * {@link OhppRequesterClient.verifyDeviceAttestation}; `requireDirect`
   * alone satisfies the declared direct-policy check over the verified
   * Resolver-signed method, not device evidence. Pass `crossProvider` to
   * accept only the forwarded select profile bound to the expected grant.
   */
  async getStatus(
    requestId: string,
    userId: string,
    options: Omit<VerifyOptions, 'expectedRequestId'> = {},
  ): Promise<StatusResult> {
    const credentials = await this.credentialStore.get(userId, this.options.resolverUrl);
    if (!credentials) {
      return { success: false, error: 'No registration for user' };
    }

    const { crossProvider, requireDirect } = options;
    const pinned = this.pinResolverOrigin || crossProvider !== undefined;
    const metadata = await this.discovery.getMetadata(this.options.resolverUrl, pinned);
    if (!metadata) {
      return { success: false, error: 'Resolver unreachable' };
    }

    const pollId = normalizeRequestId(requestId);
    const url = metadata.endpoints.participate_status.replace('{requestId}', pollId);
    const response = await this.httpClient.get(url, {
      Authorization: `Bearer ${credentials.accessToken}`,
    }, pinned);

    if (!response.ok) {
      const error = extractError(response.body, response.status);
      return { success: false, error, httpStatus: response.status };
    }

    let statusResponse: StatusResponse;
    try {
      statusResponse = JSON.parse(response.body) as StatusResponse;
    } catch {
      return { success: false, error: 'Could not parse status response' };
    }

    const status = statusResponse?.status;

    // A resolved result is only actionable when a valid Resolver-signed
    // envelope for the polled request verifies. The typed decision inside
    // that verified attestation is the sole source of the public decision
    // fields; unsigned status projections are never trusted.
    if (status === 'resolved') {
      const envelope = statusResponse.attestation;
      const decision = envelope?.innerAttestation?.decision;
      if (
        !envelope ||
        typeof envelope !== 'object' ||
        !envelope.innerAttestation ||
        typeof envelope.innerAttestation !== 'object' ||
        !envelope.outerSignature ||
        typeof envelope.outerSignature !== 'object' ||
        !decision ||
        typeof decision !== 'object' ||
        (decision.selectedOption != null && typeof decision.selectedOption !== 'string') ||
        (decision.value != null && typeof decision.value !== 'string') ||
        (decision.selectedOptions != null &&
          (!Array.isArray(decision.selectedOptions) ||
            decision.selectedOptions.some((option) => typeof option !== 'string')))
      ) {
        return { success: false, error: 'Resolved status missing valid attestation' };
      }

      if (!requestIdsMatch(pollId, envelope.innerAttestation.requestId)) {
        return {
          success: false,
          error: 'Attestation requestId does not match polled request',
        };
      }

      let verificationResult: VerificationResult;
      try {
        verificationResult = await this.verifier.verify(envelope, this.options.resolverUrl, {
          requireDirect,
          crossProvider,
          expectedRequestId: pollId,
        });
      } catch {
        return { success: false, error: 'Attestation verification failed' };
      }
      if (!verificationResult.valid) {
        return {
          success: false,
          error: `Attestation verification failed: ${verificationResult.error ?? 'invalid attestation'}`,
        };
      }

      return {
        success: true,
        status,
        attestation: envelope,
        selectedOption: decision.selectedOption ?? undefined,
        selectedOptions: decision.selectedOptions ?? undefined,
        value: decision.value ?? undefined,
      };
    }

    if (status === 'pending' || status === 'expired' || status === 'cancelled') {
      return { success: true, status };
    }
    return { success: false, error: 'Unrecognized participation status' };
  }

  /**
   * Cancels a pending participation request.
   */
  async cancelRequest(requestId: string, userId: string): Promise<CancelResult> {
    const credentials = await this.credentialStore.get(userId, this.options.resolverUrl);
    if (!credentials) {
      return { success: false, error: 'No registration for user' };
    }

    const metadata = await this.discovery.getMetadata(this.options.resolverUrl, this.pinResolverOrigin);
    if (!metadata) {
      return { success: false, error: 'Resolver unreachable' };
    }

    let url: URL;
    try {
      url = new URL(metadata.endpoints.participate_status.replace('{requestId}', normalizeRequestId(requestId)));
    } catch {
      return { success: false, error: 'Invalid participation status URL' };
    }
    const cancelPath = url.pathname.replace(/\/status$/, '/cancel');
    if (cancelPath === url.pathname) {
      return { success: false, error: 'Participation status URL must end with a status path segment' };
    }
    url.pathname = cancelPath;

    const response = await this.httpClient.post(url.href, '', {
      Authorization: `Bearer ${credentials.accessToken}`,
    }, this.pinResolverOrigin);

    if (!response.ok) {
      const error = extractError(response.body, response.status);
      return { success: false, error, httpStatus: response.status };
    }

    return { success: true };
  }

  /**
   * Verifies an attestation envelope against the Resolver's JWKS.
   *
   * Pass options to bind the result to an expected request and/or require a
   * direct resolution; automated and delegated results then fail closed.
   * Request IDs match by UUID value across hyphenated/compact spellings
   * (case-insensitive); opaque IDs must match exactly. This checks the
   * Resolver-signed evidence only — a direct device proof additionally
   * requires {@link OhppRequesterClient.verifyDeviceAttestation}.
   */
  async verifyAttestation(
    envelope: AttestationEnvelope,
    options: VerifyOptions = {},
  ): Promise<VerificationResult> {
    return this.verifier.verify(envelope, this.options.resolverUrl, options);
  }

  /**
   * Verifies an envelope bound to the expected request ID, requiring a valid
   * device-signed proof in addition to the Resolver signatures. Fails closed
   * when the device proof is missing or invalid.
   */
  async verifyDeviceAttestation(
    envelope: AttestationEnvelope,
    expectedRequestId: string,
  ): Promise<VerificationResult> {
    return this.verifier.verifyDeviceAttestation(envelope, normalizeRequestId(expectedRequestId), this.options.resolverUrl);
  }

  /** Exposes metadata discovery for advanced use cases. */
  get metadata(): MetadataDiscovery {
    return this.discovery;
  }

  /** Returns the configured options (read-only). */
  get config(): Readonly<OhppClientOptions> {
    return this.options;
  }

  private buildRequest(params: SendRequestParams, requestId: string): ParticipationRequest {
    let expiry: string | undefined;
    if (params.expiresAt) {
      expiry = params.expiresAt.toISOString();
    } else if (params.expiresInMs) {
      expiry = new Date(Date.now() + params.expiresInMs).toISOString();
    }

    return {
      id: requestId,
      version: this.protocolVersion,
      requester: { appId: this.options.appId },
      validation: { userId: params.userId },
      action: params.action,
      type: params.type,
      options: params.options,
      placeholder: params.placeholder,
      masked: params.masked,
      keyboard: params.keyboard,
      inputValidation: params.inputValidation,
      expiry,
      transaction: params.transaction,
      createdAt: new Date().toISOString(),
    };
  }

  private validateOptions(options: OhppClientOptions): void {
    if (!options.appId || options.appId.trim().length === 0) {
      throw new Error('appId is required');
    }
    if (!options.appName || options.appName.trim().length === 0) {
      throw new Error('appName is required');
    }
    if (!options.baseUrl || !this.isValidUrl(options.baseUrl)) {
      throw new Error('baseUrl must be a valid URL');
    }
    if (!options.callbackPath || !options.callbackPath.startsWith('/')) {
      throw new Error('callbackPath must start with /');
    }
    if (!options.resolverUrl || !this.isValidUrl(options.resolverUrl)) {
      throw new Error('resolverUrl must be a valid URL');
    }
    if (!options.credentialStore) {
      throw new Error('credentialStore is required');
    }
    if (options.timeoutMs !== undefined && (options.timeoutMs <= 0 || options.timeoutMs > 120_000)) {
      throw new Error('Timeout must be between 1 and 120000ms');
    }
    if (options.metadataCacheTtlMs !== undefined && options.metadataCacheTtlMs < 0) {
      throw new Error('Cache TTL must be non-negative');
    }
  }

  private isValidUrl(url: string): boolean {
    try {
      new URL(url);
      return true;
    } catch {
      return false;
    }
  }
}
