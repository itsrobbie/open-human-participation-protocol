import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import { mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'

const root = new URL('../../', import.meta.url)
const companies = ['bank', 'insurance-claims', 'pizza', 'marketplace']
const reference = 'https://resolver:8443'
const alternate = 'https://alternate:8443'

function workspace(t) {
  // Keep Make's derived stack file out of the developer's checkout.
  const cwd = mkdtempSync(join(tmpdir(), 'ohpp-world-'))
  t.after(() => rmSync(cwd, { recursive: true, force: true }))
  for (const path of ['Makefile', 'scripts', 'sdks']) symlinkSync(new URL(path, root), join(cwd, path))
  return cwd
}

test('World start, interactive client and teardown use only the World project', t => {
  const cwd = workspace(t)
  const { status, stdout: plan, stderr } = spawnSync('make', ['-n', 'STACK_ID=7', 'world', 'world-cli', 'world-owner', 'world-stop'], { cwd, encoding: 'utf8' })
  assert.equal(status, 0, stderr)
  const commands = plan.split('\n').filter(line => line.startsWith('docker '))
  for (const command of commands) {
    assert.match(command, / -p ohpp-7-world /)
    assert.deepEqual([...command.matchAll(/-f docker-compose\.(\w+)\.yml/g)].map(m => m[1]),
      ['backing', 'apps', 'substitution', 'world'])
  }
  assert.match(plan, /exec -T -e ACTION -e REQUEST_ID alternate node --input-type=module < demo\/interop\/alternate\/world-owner.mjs/)
  assert.match(commands[0], / config --format json /)
  assert.match(plan, /npm --prefix sdks\/node run build/)
  assert.ok(commands.some(line => line.endsWith(' build cli')))
  const start = commands.find(line => line.includes(' up '))
  assert.match(start, / --wait /)
  for (const name of [...companies, 'agent', 'landing', 'portal', 'alternate', 'resolver'])
    assert.ok(start.split(' ').includes(name), name)
  const ready = plan.slice(plan.indexOf(start), plan.indexOf('echo "World:'))
  assert.match(ready, /exec -T resolver curl .*--fail-early/)
  assert.match(ready, /--retry-connrefused/)
  assert.match(ready, /https:\/\/\{bank,insurance-claims,pizza,marketplace,alternate\}:8443\/\.well-known\/ohpp\/app-metadata/)
  assert.match(commands.at(-3), / run --rm --no-deps cli --choose --world$/)
  assert.match(commands.at(-1), / down --volumes --remove-orphans$/)
})

test('World rejects inherited shared resources in the resolved Compose model before startup or removal', t => {
  const cwd = workspace(t)
  writeFileSync(join(cwd, 'fixture'), `#!/bin/sh
case "$1" in
  config) cat ;;
  down) echo "Removing $OHPP_DB_NAME" ;;
  *) exit 1 ;;
esac
`, { mode: 0o755 })
  const name = 'ohpp-7-world'
  const config = {
    name,
    networks: { 'ohpp-shared': { name: name + '_backing' }, 'ohpp-app': { name: name + '_ohpp-app' } },
    volumes: { ca_certs: { name: name + '_certs' }, postgres_data: { name: name + '_postgres_data' } },
  }
  function check(model) {
    return spawnSync('make', ['world-stop', 'STACK_ID=7', 'WORLD=./fixture'],
      { cwd, input: JSON.stringify(model), encoding: 'utf8' })
  }
  const valid = check(config)
  assert.equal(valid.status, 0, valid.stderr)
  assert.match(valid.stdout, /Removing ohpp_7_world/)
  for (const [type, key, shared] of [['networks', 'ohpp-shared', 'ohpp-shared'], ['volumes', 'ca_certs', 'ohpp-ca-certs']]) {
    const inherited = structuredClone(config)
    inherited[type][key].name = shared
    assert.notEqual(check(inherited).status, 0)
    inherited[type][key] = { name: config[type][key].name, external: true }
    assert.notEqual(check(inherited).status, 0)
  }
})

function overlay(name) {
  const input = readFileSync(new URL('docker-compose.' + name + '.yml', root), 'utf8')
  const config = JSON.parse(execFileSync('ruby', ['--disable-gems', '-ryaml', '-rjson', '-e',
    'puts JSON.generate(YAML.safe_load(STDIN.read))'], { input }))
  return { ...config, input }
}

const world = overlay('world')
const substitution = overlay('substitution')

test('World replaces external resources, published ports and shared TLS directories', () => {
  const { services, volumes, networks } = world
  for (const resource of [volumes.ca_certs, networks['ohpp-shared']]) {
    assert.equal(resource.external, false)
    assert.match(resource.name, /^\$\{COMPOSE_PROJECT_NAME\}_/)
  }
  for (const name of ['postgres', 'keycloak', 'portal', 'landing', 'agent', 'resolver', ...companies]) {
    const { input, services } = name === 'resolver' ? substitution : world
    const block = input.split('\n  ' + name + ':')[1].split(/\n  \S/)[0]
    assert.match(block, /ports: !override/, name)
    for (const port of services[name].ports) assert.match(port, /^127\.0\.0\.1:/)
  }
  assert.deepEqual(services.postgres.ports, [])
  assert.equal(services.alternate.ports, undefined)
  const copier = services['substitution-certs']
  const leaves = ['postgres', 'keycloak', 'resolver', 'alternate', ...companies]
  for (const name of leaves) {
    const mount = copier.volumes.find(entry => entry.endsWith(':/' + name))
    assert.ok(mount, name)
    assert.ok(copier.command[0].includes(name), name)
    const mounts = [...(services[name].volumes ?? []), ...(substitution.services[name]?.volumes ?? [])]
    assert.ok(mounts.includes(mount.split(':')[0] + ':/certs:ro'), name)
  }
  assert.equal(new Set(copier.volumes.map(m => m.split(':')[0])).size, copier.volumes.length)
  assert.deepEqual(services.portal.volumes, ['client_tls:/certs:ro'])
})

test('Both providers route four distinct HTTPS requesters and only sensitive categories require a device', () => {
  const { services } = world
  const resolver = { ...substitution.services.resolver.environment, ...services.resolver.environment }
  assert.equal(resolver.Resolver__BaseUrl, reference)
  assert.equal(substitution.services.cli.environment.OHPP_CLI_PROVIDERS, [alternate, reference].join(','))
  const env = services.alternate.environment
  assert.equal(env.REQUESTER_ID, null)
  assert.equal(env.REQUESTER_ORIGIN, null)
  const origins = JSON.parse(env.REQUESTER_ORIGINS)
  assert.equal(Object.keys(origins).length, companies.length)
  for (const name of companies) {
    const id = name + '.demo.test'
    const origin = 'https://' + name + ':8443'
    assert.equal(origins[id], origin)
    assert.equal(resolver['Resolver__AppIdOverrides__' + id], origin)
    const company = { ...substitution.services[name]?.environment, ...services[name].environment }
    const realm = name === 'insurance-claims' ? 'insurance' : name
    assert.equal(company.Auth__PublicAuthority ?? company.AUTH_PUBLIC_AUTHORITY, 'http://localhost:8180/realms/ohpp-' + realm)
    const prefix = name === 'bank' ? 'Bank' : name === 'insurance-claims' ? 'Insurance' : null
    const providers = prefix ? [0, 1].map(i => company[prefix + '__ResolverOrigins__' + i])
      : company[name.toUpperCase() + '_RESOLVER_ORIGINS'].split(',')
    assert.deepEqual(providers, [reference, alternate])
  }
  assert.equal(services.keycloak.environment.KC_HOSTNAME_URL, 'http://localhost:8180')
  assert.deepEqual(services.keycloak.ports, ['127.0.0.1:8180:8080'])
  assert.equal(services.agent.build.args.VITE_WORLD_KEYCLOAK_PORT, '8180')
  assert.equal(services.agent.build.args.VITE_OHPP_WORLD, '1')
  assert.equal(env.FORWARD_RESOLVER, reference)
  assert.equal(env.FORWARD_APP_ID, 'alternate.demo.test')
  assert.equal(resolver['Resolver__AppIdOverrides__alternate.demo.test'], alternate)
  assert.equal(env.OHPP_SDK_URL, 'file:///sdk/index.js')
  assert.ok(services.alternate.volumes.includes('./sdks/node/dist:/sdk:ro'))
  assert.deepEqual([0, 1].map(i => ['AppId', 'Category', 'AllowCli'].map(key => resolver['Participation__DeviceRequired__' + i + '__' + key])),
    [['bank.demo.test', 'agent-transfer', 'true'], ['insurance-claims.demo.test', 'insurance-claim', 'true']])
})

test('Landing links inherit the published ports for standard and World tenants', () => {
  const { services } = overlay('apps')
  const worldEnv = world.services.landing.environment
  assert.equal(worldEnv.OHPP_WORLD, '1')
  assert.equal(world.services.portal.build.args.VITE_ENABLE_PROTOCOL_LAB, 'false')
  for (const name of ['bank', 'insurance-claims', 'pizza', 'marketplace', 'resolver', 'portal', 'agent']) {
    const port = services[name].ports[0].split('}')[0] + '}'
    const key = port.slice(2).split(':')[0]
    assert.equal(services.landing.environment[key], port)
    assert.equal(worldEnv[key], undefined)
  }
})

test('the default Resolver callback advertises the same HTTPS origin the companies admit', () => {
  const { services } = overlay('apps')
  assert.equal(services.resolver.environment.Resolver__BaseUrl, services.pizza.environment.PIZZA_RESOLVER_URL)
  assert.equal(services.resolver.environment.Resolver__BaseUrl, services.marketplace.environment.MARKETPLACE_RESOLVER_URL)
})

test('World lets a newcomer create a separate OHPP account and choose a screen', () => {
  const landing = readFileSync(new URL('platform/landing/public/index.html', root), 'utf8')
  assert.match(landing, /href="http:\/\/localhost:\$OHPP_PORT_PORTAL\/register"/)
  assert.match(landing, /iPhone simulator/i)
  assert.match(landing, /browser replies/i)
})
