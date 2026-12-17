// Run on stdin inside World's Alternate container as the synthetic owner.
const { ACTION, REQUEST_ID, ORIGIN, DEMO_USERNAME, DEMO_PASSWORD } = process.env
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
const nonBlank = value => typeof value === 'string' && value.trim().length > 0

async function call(path, method, headers, body) {
  const response = await fetch(ORIGIN + path, {
    method, headers, body, redirect: 'error', signal: AbortSignal.timeout(10000),
  })
  if (!response.ok) throw new Error()
  return response.json()
}

async function ownerAction() {
  const link = ACTION === 'link'
  if (!['link', 'grant', 'withdraw'].includes(ACTION) || (!link && !uuid.test(REQUEST_ID))) {
    return console.error('Use ACTION=link, grant or withdraw. Grant and withdraw require a UUID in REQUEST_ID.')
  }
  if (ORIGIN !== 'https://alternate:8443' || !DEMO_USERNAME || !DEMO_PASSWORD) throw new Error()

  const { accessToken } = await call('/api/auth/login', 'POST', { 'content-type': 'application/json' },
    JSON.stringify({ username: DEMO_USERNAME, password: DEMO_PASSWORD }))
  if (!nonBlank(accessToken)) throw new Error()
  const headers = { authorization: 'Bearer ' + accessToken }

  if (link) {
    const { challengePayload } = await call('/api/forwarding/challenge', 'POST', headers)
    if (!nonBlank(challengePayload) || !/^[A-Za-z0-9_-]+$/.test(challengePayload)) throw new Error()
    return 'ohpp://register?challenge=' + challengePayload
  }

  const path = '/api/participation/' + REQUEST_ID.toLowerCase() + '/forward'
  if (ACTION === 'withdraw') {
    const result = await call(path, 'DELETE', headers)
    if (result.ok !== true) throw new Error()
    return 'Withdrawn'
  }

  const { resolverUrl, requestId, delegatedTo } = await call(path, 'PUT', headers)
  const remote = new URL(resolverUrl)
  if (remote.protocol !== 'https:' || remote.origin !== resolverUrl || resolverUrl === ORIGIN ||
      !uuid.test(requestId) || requestId.toLowerCase() === REQUEST_ID.toLowerCase() ||
      !nonBlank(delegatedTo)) throw new Error()
  return JSON.stringify({ resolverUrl, requestId, delegatedTo })
}

try {
  const output = await ownerAction()
  if (output) console.log(output)
  else process.exitCode = 1
} catch {
  console.error('Alternate owner action could not be confirmed.')
  process.exitCode = 1
}
