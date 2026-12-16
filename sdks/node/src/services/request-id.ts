/**
 * Request-ID comparison shared by the requester client and the attestation
 * verifier, so both layers accept exactly the same spellings.
 *
 * UUIDs compare by value across the hyphenated (D) and compact (N) forms,
 * case-insensitively. Any other (legacy opaque) identifier compares exactly,
 * byte for byte. Non-string values never match.
 */
export function canonicalUuid(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  if (/^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/.test(value)) return value.toLowerCase();
  if (/^[0-9a-fA-F]{32}$/.test(value)) {
    const h = value.toLowerCase();
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
  }
  return null;
}

/** Canonicalises D/N UUID spellings; legacy opaque ids pass through unchanged. */
export function normalizeRequestId(value: string): string {
  return canonicalUuid(value) ?? value;
}

export function requestIdsMatch(expected: unknown, actual: unknown): boolean {
  if (typeof expected !== 'string' || typeof actual !== 'string') return false;
  return normalizeRequestId(expected) === normalizeRequestId(actual);
}
