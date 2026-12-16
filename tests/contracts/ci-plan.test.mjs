import assert from 'node:assert/strict'
import { test } from 'node:test'
import { planEvent, selectJobs } from '../../scripts/ci-plan.mjs'

const names = ({ jobs }) => Object.keys(jobs).filter(name => jobs[name])
const all = ['coverage', 'e2e', 'dotnet', 'bank_ui', 'portal', 'native', 'flutter', 'strict', 'site', 'conformance', 'independence']

test('the SDK, landing and CI policy union selects only its workload', () => {
  assert.deepEqual(names(selectJobs([
    'sdks/dotnet/src/OHPP.Protocol/Enums.cs',
    'sdks/node/src/domain/types.ts',
    'platform/landing/public/index.html',
    'platform/client-app/README.md',
    '.github/workflows/playwright-e2e.yml',
    'scripts/ci-plan.mjs',
  ], [])), ['coverage', 'e2e', 'dotnet', 'conformance', 'independence'])
  assert.deepEqual(names(selectJobs(['platform/client-app/README.md', 'README.md'])), ['site'])
})

test('component tests and platform inputs keep their distinct owners', () => {
  assert.deepEqual(names(selectJobs(['platform/portal/src/auth.test.tsx'])), ['portal'])
  assert.deepEqual(names(selectJobs(['demo/mock-apps/dotnet/bank/ui/test/form.test.ts'])), ['bank_ui'])
  assert.deepEqual(names(selectJobs(['platform/client-app/lib/main.dart'])), ['flutter'])
  assert.deepEqual(names(selectJobs(['platform/client-app/ios/Runner/CryptoChannel.swift'])), ['native'])
})

test('shared fixtures select each actual consumer', () => {
  assert.deepEqual(names(selectJobs(['docs/04-specification/examples/device-attestation.json'])), ['coverage', 'dotnet', 'site', 'conformance'])
  assert.deepEqual(names(selectJobs([
    'demo/mock-apps/dotnet/bank/tests/Bank.Tests.OfflineStrict/FrozenAppendix.json',
  ])), ['dotnet', 'native'])
})

test('the public HTTP guide is a .NET fixture and SDK unit edits select only the host lane', () => {
  for (const file of [
    'docs/06-getting-started/02-integrate-requester.md',
    'sdks/dotnet/tests/OHPP.Protocol.Tests.Unit/ResolutionMethodSerialisationTests.cs',
  ]) {
    const selection = selectJobs([file])
    assert.deepEqual(names(selection), ['dotnet'])
    assert.deepEqual(selection.dotnetLanes, ['host'])
  }
  assert.deepEqual(selectJobs([
    'demo/mock-apps/dotnet/bank/tests/Bank.Tests.Unit/StrictLab/PaymentScenario.cs',
  ]).dotnetLanes, ['host', 'storage', 'transport'])
})

test('shared local stack inputs select both browser and handoff wiring', () => {
  for (const file of [
    'scripts/stack-derive.sh',
    'scripts/gen-keycloak-redirects.py',
    'platform/resolver/keycloak/realm-ohpp.json',
    'platform/world-database/init.sql',
    'platform/ca/issue-certs.sh',
    'docker-compose.backing.yml',
  ]) assert.deepEqual(names(selectJobs([file])), ['e2e', 'independence'], file)
  assert.deepEqual(names(selectJobs(['platform/observability/config.yaml'])), ['e2e'])
})

test('a Makefile change or unknown source keeps all workloads', () => {
  for (const file of ['Makefile', 'new-area/run.ts']) assert.deepEqual(names(selectJobs([file])), all)
})

const base = 'a'.repeat(40)
const head = 'b'.repeat(40)
const check = 'c'.repeat(40)
const pr = { GITHUB_EVENT_NAME: 'pull_request', GITHUB_SHA: check, PR_BASE: base, PR_HEAD: head }
const push = {
  GITHUB_EVENT_NAME: 'push', GITHUB_REF: 'refs/heads/main',
  GITHUB_SHA: head, PUSH_BEFORE: base, PUSH_AFTER: head,
}
const pathDiff = (from, to) => ['diff', '--no-ext-diff', '--no-renames', '--name-only', '-z', from, to, '--']

function gitFixture(expected) {
  return (...args) => {
    const [command, result] = expected.shift() ?? []
    assert.deepEqual(args, command)
    return result
  }
}

test('a reviewed PR uses the verified synthetic merge and both sides of a move', () => {
  const steps = [
    [['rev-parse', 'HEAD'], check],
    [['show', '-s', '--format=%P', check], `${base} ${head}\n`],
    [pathDiff(base, check), 'platform/portal/src/auth.test.tsx\0platform/client-app/lib/main.dart\0'],
  ]
  assert.deepEqual(names(planEvent(pr, gitFixture(steps))), ['portal', 'flutter'])
  assert.deepEqual(steps, [])
})

test('workflow comparison routes changed workloads by job ID and preserves relocation', () => {
  const web = '.github/workflows/playwright-e2e.yml'
  const native = '.github/workflows/flutter-ci.yml'
  const e2e = { 'runs-on': 'ubuntu-latest', 'timeout-minutes': 45 }
  const mac = { 'runs-on': 'macos-latest', steps: [{ run: 'make test-ios-strict-native-host' }] }
  const tree = (rev) => ['ls-tree', '-rz', '--name-only', rev, '--', '.github/workflows/']
  for (const [timeout, expected] of [[60, ['e2e']], [45, []]]) {
    const steps = [
      [['rev-parse', 'HEAD'], check],
      [['show', '-s', '--format=%P', check], `${base} ${head}\n`],
      [pathDiff(base, check), `${web}\0${native}\0`],
      [tree(base), `${native}\0${web}\0`],
      [['show', `${base}:${native}`], JSON.stringify({ jobs: { native: mac } })],
      [['show', `${base}:${web}`], JSON.stringify({ jobs: { e2e } })],
      [tree(check), `${web}\0`],
      [['show', `${check}:${web}`], JSON.stringify({ jobs: {
        e2e: { ...e2e, 'timeout-minutes': timeout, needs: 'contracts', if: 'true' },
        native: { ...mac, needs: 'contracts', if: 'true' },
      } })],
    ]
    assert.deepEqual(names(planEvent(pr, gitFixture(steps), documents => documents.map(JSON.parse))), expected)
    assert.deepEqual(steps, [])
  }
})

test('main compares the previous push SHA with the exact checkout and includes deletions', () => {
  const steps = [
    [['rev-parse', 'HEAD'], head],
    [['merge-base', '--is-ancestor', base, head], ''],
    [pathDiff(base, head), 'sdks/node/tests/unit/removed.test.ts\0'],
  ]
  assert.deepEqual(names(planEvent(push, gitFixture(steps))), ['coverage'])
  assert.deepEqual(steps, [])
})

test('invalid parents, a mismatched checkout and missing push history select all jobs', () => {
  assert.deepEqual(names(planEvent(pr, gitFixture([
    [['rev-parse', 'HEAD'], check], [['show', '-s', '--format=%P', check], `${head} ${base}`],
  ]))), all)
  assert.deepEqual(names(planEvent(pr, gitFixture([[['rev-parse', 'HEAD'], head]]))), all)
  assert.deepEqual(names(planEvent(push, (...args) => {
    if (args[0] === 'rev-parse') return head
    throw Error('missing commit')
  })), all)
})

test('empty or malformed verified comparison output keeps every workload', () => {
  for (const diff of ['', 'README.md']) {
    const steps = [
      [['rev-parse', 'HEAD'], check],
      [['show', '-s', '--format=%P', check], `${base} ${head}`],
      [pathDiff(base, check), diff],
    ]
    const result = planEvent(pr, gitFixture(steps))
    assert.deepEqual(names(result), all)
    assert.deepEqual(result.dotnetLanes, ['host', 'storage', 'transport'])
  }
})

test('public site inputs rebuild Pages without selecting application runners', () => {
  for (const file of ['site/assets/site.css', 'site/build.mjs', 'docs/roadmap.md',
    'docs/04-specification/02-ceremonies.md', 'docs/06-getting-started/01-quick-start.md', 'LICENSE']) {
    assert.deepEqual(names(selectJobs([file])), ['site'], file)
  }
  assert.deepEqual(names(selectJobs(['docs/05-use-cases/04-enterprise.md'])), [])
  assert.deepEqual(names(selectJobs(['.github/workflows/playwright-e2e.yml'], ['site','pages-deploy'])), ['site'])
})

test('local app lists, displayed URLs and contract globs need the web stack only', () => {
  const services = 'APP_SERVICES = resolver portal pizza\n'
  const contracts = '\tnode --test --test-reporter=$(CONTRACT_REPORTER) tests/contracts/*.test.mjs'
  const before = services + contracts
  const after = services.trimEnd() + ' agent\n\t@echo "  Agent:   http://localhost:$(OHPP_PORT_AGENT)"\n' +
    contracts + ' demo/agent/tests/*.test.js'
  const world = 'ifneq ($(filter world world-cli world-owner world-stop help-all,$(MAKECMDGOALS)),)\ninclude scripts/world.mk\nendif\n\n'
  for (const [source, expected] of [
    [after, ['e2e']],
    [world + before, ['e2e']],
    [world.replace('world-cli', 'flutter-test-unit') + before, all],
    [after + '\n\t$(MAKE) flutter-test-unit', all],
  ]) {
    const read = gitFixture([
      [['rev-parse', 'HEAD'], check],
      [['show', '-s', '--format=%P', check], `${base} ${head}\n`],
      [pathDiff(base, check), 'Makefile\0'],
      [['show', `${base}:Makefile`], before],
      [['show', `${check}:Makefile`], source],
    ])
    assert.deepEqual(names(planEvent(pr, read)), expected)
  }
})

test('isolated World commands and overlay are covered by the always-on contracts job', () => {
  for (const file of ['scripts/world.mk', 'docker-compose.world.yml'])
    assert.deepEqual(names(selectJobs([file])), [], file)
})

test('CI maps conformance and preserves existing jobs for shared verifier inputs', () => {
  for (const [file, expected] of [
    ['conformance/package-lock.json', ['conformance']],
    ['demo/interop/alternate/conformance.mjs', ['conformance']],
    ['demo/interop/alternate/alternate.mjs', ['e2e', 'conformance', 'independence']],
    ['demo/interop/alternate/alternate.test.mjs', []],
    ['docs/04-specification/schemas/ohpp-1.0.schema.json', ['site', 'conformance']],
    ['docs/04-specification/examples/conformance.json', ['site', 'conformance']],
    ['sdks/node/src/services/attestation-verifier.ts', ['coverage', 'e2e', 'conformance', 'independence']],
    ['sdks/node/tests/unit/attestation-verification.test.ts', ['coverage', 'conformance']],
    ['sdks/dotnet/src/OHPP.Sdk/OhppRequesterClient.cs', ['e2e', 'dotnet', 'conformance', 'independence']],
    ['sdks/dotnet/tests/OHPP.Sdk.Tests.Unit/ResolutionMethodVerificationTests.cs', ['dotnet', 'conformance']],
    ['sdks/dotnet/tests/OHPP.Sdk.Tests.Unit/ConformanceBundleTests.cs', ['conformance']],
  ]) assert.deepEqual(names(selectJobs([file])), expected, file)
})

test('cross-provider handoff routing follows its actual inputs', () => {
  for (const file of [
    'docker-compose.independence.yml',
    'demo/interop/independence.mjs',
    'demo/interop/alternate/forwarding.mjs',
  ]) assert.deepEqual(names(selectJobs([file])), ['independence'], file)

  for (const file of [
    'sdks/node/package-lock.json',
    'sdks/dotnet/src/OHPP.Sdk.Server/OhppResolverEndpoints.cs',
    'platform/resolver/Dockerfile',
    'platform/resolver/src/OHPP.Presentation.Api/Controllers/AuthController.cs',
    'platform/resolver/src/OHPP.Presentation.Api/Controllers/HealthController.cs',
    'platform/resolver/src/OHPP.Presentation.Api/Controllers/PortalController.cs',
    'platform/resolver/src/OHPP.Presentation.Api/Controllers/RegistrationController.cs',
    'platform/resolver/src/OHPP.Services.Participation/ProviderParticipationService.cs',
  ]) assert.equal(selectJobs([file]).jobs.independence, true, file)

  for (const file of [
    'docs/roadmap.md',
    'site/build.mjs',
    'platform/client-app/lib/main.dart',
    'platform/portal/src/pages/Pending.tsx',
    'platform/resolver/src/OHPP.Presentation.Api/Strict/StrictLabDispatcher.cs',
    'sdks/node/tests/unit/requester-client.test.ts',
  ]) assert.equal(selectJobs([file]).jobs.independence, false, file)
})

test('a new standalone workflow job is dispatched from the verified PR base', () => {
  const workflow = '.github/workflows/playwright-e2e.yml'
  const jobs = { e2e: { steps: [{run: 'make test'}] } }
  for (const id of ['conformance', 'independence', 'unknown-new-job']) {
    const addition = { needs: 'contracts', steps: [{run: `make ${id}`}] }
    const steps = [
      [['rev-parse', 'HEAD'], check],
      [['show', '-s', '--format=%P', check], `${base} ${head}\n`],
      [pathDiff(base, check), workflow + '\0'],
      [['ls-tree', '-rz', '--name-only', base, '--', '.github/workflows/'], workflow + '\0'],
      [['show', `${base}:${workflow}`], JSON.stringify({ jobs })],
      [['ls-tree', '-rz', '--name-only', check, '--', '.github/workflows/'], workflow + '\0'],
      [['show', `${check}:${workflow}`], JSON.stringify({ jobs: { ...jobs, [id]: addition } })],
    ]
    const result = planEvent(pr, gitFixture(steps), documents => documents.map(JSON.parse))
    assert.deepEqual(names(result), id === 'unknown-new-job' ? all : [id])
    assert.deepEqual(steps, [])
  }
})
