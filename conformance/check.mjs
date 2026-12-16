import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import Ajv2020 from 'ajv/dist/2020.js';
import addFormats from 'ajv-formats';
import { AttestationVerifier } from '../sdks/node/dist/index.js';

const profiles = new Map([
  ['direct-select', { type: 'select', method: 'direct', field: 'selectedOption', answer: 'blue' }],
  ['direct-multiselect', {
    type: 'multiselect', method: 'direct', field: 'selectedOptions', answer: ['blue', 'green'],
  }],
  ['direct-text', { type: 'text', method: 'direct', field: 'value', answer: 'café' }],
  ['automatic-select', {
    type: 'select', method: 'auto-approved', field: 'selectedOption', answer: 'green',
  }],
  ['delegated-select', { type: 'select', method: 'delegated', field: 'selectedOption', answer: 'blue' }],
]);

const schemaPath = new URL('../docs/04-specification/schemas/ohpp-1.0.schema.json', import.meta.url);

class ConformanceError extends Error {}

function requireCondition(condition, message) {
  if (!condition) throw new ConformanceError(message);
}

async function schemaValidators() {
  const schema = JSON.parse(await readFile(schemaPath, 'utf8'));
  const ajv = new Ajv2020();
  addFormats(ajv);
  const id = schema.$id ?? 'urn:ohpp:conformance:schema';
  ajv.addSchema(schema, id);
  return {
    keys: ajv.compile({ $ref: `${id}#/$defs/PublicKeySet` }),
    request: ajv.compile({ $ref: `${id}#/$defs/ParticipationRequest` }),
    status: ajv.compile({ $ref: `${id}#/$defs/StatusResponse` }),
  };
}

function requireSchema(validate, value, label) {
  if (!validate(value)) {
    // AJV's textual diagnostics can contain supplied property names and values.
    const { keyword, instancePath } = validate.errors[0];
    const detail = instancePath.endsWith('/version') ? 'version' : keyword;
    throw new ConformanceError(`${label} fails schema validation (${detail})`);
  }
}

const resolver = 'https://resolver.example.invalid';
const keysEndpoint = `${resolver}/keys`;

function offlineVerifier(jwks) {
  const body = JSON.stringify(jwks);
  return new AttestationVerifier(
    {
      async get(url) {
        return url === keysEndpoint
          ? { ok: true, status: 200, body }
          : { ok: false, status: 404, body: '' };
      },
    },
    {
      async getMetadata(url) {
        return url === resolver ? { endpoints: { keys: keysEndpoint } } : null;
      },
    },
  );
}

// Compare RFC 3339 times as instants, preserving digits below millisecond precision.
function compareInstants(left, right) {
  const seconds = Date.parse(left.replace(/\.\d+/, '')) - Date.parse(right.replace(/\.\d+/, ''));
  if (seconds !== 0) return seconds;
  const leftFraction = (/\.(\d+)/.exec(left)?.[1] ?? '').replace(/0+$/, '');
  const rightFraction = (/\.(\d+)/.exec(right)?.[1] ?? '').replace(/0+$/, '');
  if (leftFraction === rightFraction) return 0;
  return leftFraction < rightFraction ? -1 : 1;
}

function checkDecision(name, profile, request, decision, issuedAt) {
  if (profile.type !== 'text') {
    const keys = new Set(request.options.map(({ key }) => key));
    requireCondition(
      keys.size === request.options.length && keys.has('blue') && keys.has('green'),
      `${name}: request options must have unique keys and offer blue and green`,
    );
  }

  const answer = decision[profile.field];
  const fields = ['selectedOption', 'selectedOptions', 'value'];
  requireCondition(
    isDeepStrictEqual(answer, profile.answer)
      && fields.every((field) => field === profile.field || decision[field] == null),
    `${name}: signed decision does not match the expected profile answer`,
  );

  const { timestamp } = decision;
  requireCondition(
    compareInstants(timestamp, request.createdAt) > 0
      && (request.expiry == null || compareInstants(timestamp, request.expiry) < 0)
      && compareInstants(issuedAt, timestamp) >= 0,
    `${name}: signed decision or issuance time is inconsistent with the request lifetime`,
  );
}

async function checkEvidence(name, profile, request, envelope, verifier) {
  const { innerAttestation: signed } = envelope;
  requireCondition(signed.requestId === request.id, `${name}: signed request ID does not match the request`);

  const expectedRequestId = request.id;
  if (profile.method === 'direct') {
    const result = await verifier.verifyDeviceAttestation(envelope, expectedRequestId, resolver);
    requireCondition(
      result.valid === true && envelope.deviceAttestation != null,
      `${name}: required device evidence could not be verified`,
    );
  } else {
    const result = await verifier.verify(envelope, resolver, { expectedRequestId });
    requireCondition(result.valid === true, `${name}: Resolver signature or resolution evidence is invalid`);
  }

  requireCondition(signed.resolution.method === profile.method, `${name}: unexpected signed resolution method`);
  checkDecision(name, profile, request, signed.decision, signed.issuedAt);

  if (profile.method !== 'direct') {
    const [direct, device] = await Promise.all([
      verifier.verify(envelope, resolver, { expectedRequestId, requireDirect: true }),
      verifier.verifyDeviceAttestation(envelope, expectedRequestId, resolver),
    ]);
    requireCondition(direct.valid === false, `${name}: direct-only policy failed to refuse evidence`);
    requireCondition(device.valid === false, `${name}: device-required policy failed to refuse evidence`);
  }
}

/** Verify one complete synthetic OHPP 1.0 conformance bundle offline. */
export async function checkBundle(bundle) {
  requireCondition(
    Array.isArray(bundle?.cases) && bundle.cases.length === profiles.size,
    'Bundle must contain the five named conformance cases',
  );

  const names = new Set(bundle.cases.map((entry) => entry?.name));
  requireCondition(
    names.size === profiles.size && [...names].every((name) => profiles.has(name)),
    'Bundle must contain each of the five named conformance cases once',
  );

  const schema = await schemaValidators();
  requireSchema(schema.keys, bundle.jwks, 'JWKS');
  const verifier = offlineVerifier(bundle.jwks);
  const requestIds = new Set();

  for (const { name, request, status } of bundle.cases) {
    const profile = profiles.get(name);
    requireSchema(schema.request, request, `${name}: request`);
    requireCondition(request.type === profile.type, `${name}: unexpected request type`);
    requireCondition(!requestIds.has(request.id), `${name}: request ID is reused across cases`);
    requestIds.add(request.id);

    requireSchema(schema.status, status, `${name}: status`);
    requireCondition(status.status === 'resolved', `${name}: status must be resolved`);
    requireCondition(status.requestId === undefined || status.requestId === request.id, `${name}: status request ID does not match the request`);
    // Preserve received property order. Unsigned status projections are ignored.
    await checkEvidence(name, profile, request, status.attestation, verifier);
  }
}

async function main(args) {
  if (args.length !== 1) {
    console.error('Usage: node conformance/check.mjs <bundle.json>');
    process.exitCode = 1;
    return;
  }

  let bundle;
  try {
    bundle = JSON.parse(await readFile(args[0], 'utf8'));
  } catch {
    console.error('Conformance failed: could not read a JSON bundle');
    process.exitCode = 1;
    return;
  }

  try {
    await checkBundle(bundle);
    console.log('Verified all five OHPP 1.0 conformance cases');
  } catch (error) {
    const message = error instanceof ConformanceError ? error.message : 'could not run verification';
    console.error(`Conformance failed: ${message}`);
    process.exitCode = 1;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  await main(process.argv.slice(2));
}
