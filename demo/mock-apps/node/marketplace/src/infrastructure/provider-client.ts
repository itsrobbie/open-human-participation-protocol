import { OhppRequesterClient, type OhppClientOptions, type RegistrationCredentials } from '@ohpp/sdk';
import type { PostgresRegistrationStore } from './postgres-registration-store.js';

export function providerClient(
  requester: Pick<OhppClientOptions, 'appId' | 'appName' | 'baseUrl' | 'callbackPath'>,
  store: PostgresRegistrationStore,
  link: RegistrationCredentials | null,
) {
  if (!link || !store.origins.includes(link.resolverBaseUrl)) return null;
  const resolverUrl = link.resolverBaseUrl;
  return new OhppRequesterClient({
    ...requester, resolverUrl, credentialStore: store, pinResolverOrigin: true,
  });
}
