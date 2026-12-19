import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import test from 'node:test'

const origin = 'https://alternate:8443'
const parent = '12345678-1234-4123-a123-123456789abc'
const receipt = {
  resolverUrl: 'https://resolver:8443',
  requestId: 'aaaaaaaa-1234-4123-a123-123456789abc',
  delegatedTo: 'delegate',
}

function run(action, response, id = parent, status = 200) {
  const script = readFileSync(new URL('./world-owner.mjs', import.meta.url), 'utf8')
  const mock = `
    globalThis.fetch = async (url, options) => {
      const { method, headers, body, redirect, signal } = options
      console.error(JSON.stringify([String(url), method, headers.authorization, body, redirect, !!signal]))
      if (String(url).endsWith('/login')) return Response.json({ accessToken: 'fixture' })
      return Response.json(${JSON.stringify(response)}, { status: ${status} })
    }
  `
  return spawnSync(process.execPath, ['--input-type=module', '-'], {
    input: mock + script, encoding: 'utf8', timeout: 5000,
    env: { ORIGIN: origin, ACTION: action, REQUEST_ID: id, DEMO_EMAIL: 'owner@example.test', DEMO_PASSWORD: 'example' },
  })
}

test('owner stdin actions stay on Alternate and print only the paste value or withdrawal confirmation', () => {
  for (const [action, method, response, output] of [
    ['link', 'POST', { challengePayload: 'abc_123' }, 'ohpp://register?challenge=abc_123'],
    ['grant', 'PUT', { ...receipt, accessToken: 'private' }, JSON.stringify(receipt)],
    ['withdraw', 'DELETE', { ok: true }, 'Withdrawn'],
  ]) {
    const link = action === 'link'
    const result = run(action, response, link ? '' : parent)
    assert.equal(result.status, 0, result.stderr)
    assert.equal(result.stdout, output + '\n')
    const path = link ? '/api/forwarding/challenge' : '/api/participation/' + parent + '/forward'
    assert.deepEqual(result.stderr.trim().split('\n').map(line => JSON.parse(line)), [
      [origin + '/api/auth/login', 'POST', null, '{"email":"owner@example.test","password":"example"}', 'error', true],
      [origin + path, method, 'Bearer fixture', null, 'error', true],
    ])
  }
})

test('invalid input makes no calls and failed or malformed grants print no receipt or raw errors', () => {
  for (const result of [run('answer', {}), run('grant', {}, '../other')]) {
    assert.equal(result.status, 1)
    assert.doesNotMatch(result.stderr, /https:/)
  }
  for (const status of [409, 200]) {
    const result = run('grant', { error: 'private' }, parent, status)
    assert.equal(result.status, 1)
    assert.equal(result.stdout, '')
    assert.doesNotMatch(result.stderr, /private/)
  }
})
