import createClient from 'openapi-fetch'
import type { paths } from './schema'

// Sign-in is anonymous. Consent uses the reviewed account's token explicitly.
// Neither operation should inherit an ambient token or replay on a 401.
export const onboarding = createClient<paths>({
  baseUrl: window.location.origin,
  fetch: request => fetch(request),
})
