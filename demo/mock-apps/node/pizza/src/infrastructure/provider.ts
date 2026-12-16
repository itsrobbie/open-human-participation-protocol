import { InMemoryCredentialStore, OhppRequesterClient } from '@ohpp/sdk';
import type { OhppClientOptions, RegistrationCredentials } from '@ohpp/sdk';
import type { ParticipationRecord } from '../domain/types.js';

export function resolverOrigins(value: string): ReadonlySet<string> {
  const origins = value.split(',').map(origin => origin.trim());
  for (const origin of origins) {
    const url = new URL(origin);
    if (url.protocol !== 'https:' || url.origin !== origin) {
      throw new Error('Pizza requires exact HTTPS Resolver origins');
    }
  }
  return new Set(origins);
}

export function clientFactory(
  options: Pick<OhppClientOptions, 'appId' | 'appName' | 'baseUrl' | 'callbackPath'>,
  origins: ReadonlySet<string>,
) {
  return async (link: RegistrationCredentials) => {
    if (!origins.has(link.resolverBaseUrl)) return null;
    // The SDK looks up credentials by provider user and origin. Give it only
    // this Pizza account's exact registration, even when those values repeat.
    const credentialStore = new InMemoryCredentialStore();
    await credentialStore.store(link);
    return new OhppRequesterClient({
      ...options, credentialStore, resolverUrl: link.resolverBaseUrl, pinResolverOrigin: true,
    });
  };
}

export type ClientFor = ReturnType<typeof clientFactory>;

export function binding({ resolverBaseUrl, challengeId, registrationId }: RegistrationCredentials) {
  return { resolverBaseUrl, challengeId, registrationId };
}

export function matchesLink(
  record: ParticipationRecord,
  link: RegistrationCredentials | null,
): link is RegistrationCredentials {
  return !!link && record.resolverBaseUrl === link.resolverBaseUrl &&
    record.registrationId === link.registrationId && record.challengeId === link.challengeId;
}
