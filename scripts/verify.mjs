// Fast feedback for the working tree. Selection never launches the stack.
import { execFileSync, spawnSync } from 'node:child_process'
import { pathToFileURL } from 'node:url'
import { stripVTControlCharacters } from 'node:util'

import { siteInput } from '../site/inputs.mjs'

const fast = ['test-contracts', 'test-unit-site', 'conformance', ...[
  'sdk','lab','bank-ui','bank','bank-offline','resolver','insurance',
  'cli','portal','node-sdk','pizza','marketplace',
].map(name => 'test-unit-' + name), 'flutter-test-unit', 'test-ios-strict-native-host']
const storage = ['test-integration-bank','test-bank-phone-tls']
const composition = ['test-lab-composition','test-lab-journey']
const deferred = ['test-integration', ...storage, 'test-integration-bank-lab-fence',
  ...composition, 'test-lab-strict-tls', 'test-phone-host', 'test', 'independence']
const bank = ['test-unit-bank','test-unit-bank-offline', ...storage, ...composition, 'test']
const resolver = ['test-unit-resolver','test-integration','test-lab-strict-tls',
  ...composition,'test-phone-host','test']
const mobile = ['flutter-test-unit','test-ios-strict-native-host','test-phone-host']
const web = ['test-contracts','test']
const lab = ['test-unit-lab',...bank,...resolver]
const nodeApps = ['test-unit-pizza','test-unit-marketplace']
const bankRoot = 'demo/mock-apps/dotnet/bank/'

const independenceOnlyInputs = new Set([
  'docker-compose.independence.yml',
  'demo/interop/independence.mjs',
])
const independenceInputs = new Set([
  ...independenceOnlyInputs,
  'demo/interop/alternate/alternate.mjs',
  'demo/interop/alternate/forwarding.mjs',
  'docker-compose.apps.yml',
  'docker-compose.backing.yml',
  'docker-compose.substitution.yml',
  'scripts/stack-alloc.sh',
  'scripts/stack-derive.sh',
  'scripts/gen-keycloak-redirects.py',
  'sdks/node/package.json',
  'sdks/node/package-lock.json',
  'sdks/node/tsconfig.json',
  'platform/resolver/Dockerfile',
  'platform/resolver/Resolver.sln',
  ...[
    'Controllers/AuthController.cs', 'Controllers/HealthController.cs', 'Controllers/OhppControllerBase.cs',
    'Controllers/PortalController.cs', 'Controllers/RegistrationController.cs',
    'IdentityProviderRegistration.cs', 'OhppAuthContextAccessor.cs', 'OhppResolverServicesAdapter.cs',
    'OHPP.Presentation.Api.csproj', 'Program.cs',
  ].map(file => 'platform/resolver/src/OHPP.Presentation.Api/' + file),
])
const independencePrefixes = [
  'sdks/node/src/',
  'sdks/dotnet/src/OHPP.Protocol/',
  'sdks/dotnet/src/OHPP.Sdk/',
  'sdks/dotnet/src/OHPP.Sdk.Server/',
  'platform/ca/',
  'platform/world-database/',
  'platform/resolver/keycloak/',
  ...[
    'Domain.Attestation/', 'Domain.Auth/', 'Domain.Participation/', 'Domain.Registration/', 'Domain.Shared/',
    'Infrastructure.DotNet/', 'Infrastructure.Keycloak/', 'Infrastructure.PostgreSQL/', 'Infrastructure.Protocol.Local/',
    'Presentation.Api/Auth/', 'Presentation.Api/BackgroundServices/', 'Presentation.Api/Filters/',
    'Presentation.Api/Middleware/', 'Presentation.Api/appsettings',
    'Services.Attestation/', 'Services.Auth/', 'Services.Participation/', 'Services.Registration/', 'Services.Shared/',
  ].map(prefix => 'platform/resolver/src/OHPP.' + prefix),
]

export function independenceInput(file) {
  return independenceInputs.has(file) || independencePrefixes.some(prefix => file.startsWith(prefix))
}

const sharedTestInputs = new Map([
  ['scripts/world.mk', ['test-contracts']],
  ['docker-compose.world.yml', ['test-contracts']],
  ['docs/04-specification/examples/conformance.json', ['conformance']],
  ['demo/interop/alternate/conformance.mjs', ['conformance']],
  ['demo/interop/alternate/requester-metadata.json', ['conformance']],
  ['sdks/dotnet/tests/OHPP.Sdk.Tests.Unit/ConformanceBundleTests.cs', ['conformance']],
  ['docs/06-getting-started/02-integrate-requester.md', ['test-unit-sdk']],
  ['docs/04-specification/examples/device-attestation.json', ['conformance', 'test-unit-sdk', 'test-unit-node-sdk']],
])

// First matching owner. Keep shared fixture consumers ahead of local rules.
const owners = [
  ['demo/agent/tests/', ['test-contracts']],
  ['demo/agent/', web],
  ['demo/interop/alternate/', ['test-contracts']],
  ['conformance/', ['conformance']],
  ['docs/04-specification/schemas/', ['conformance']],
  ['tests/contracts/', ['test-contracts']],
  ['tests/e2e/', ['test']],
  ['platform/lab/OHPP.Lab.Tests.Unit/', ['test-unit-lab']],
  ['platform/lab/', lab],
  ['platform/resolver/tests/OfflineStrictIntegration/', ['test-unit-bank-offline']],
  ['platform/resolver/tests/OHPP.Tests.LabComposition/', [...composition,'test-lab-strict-tls']],
  ['platform/resolver/tests/OHPP.Tests.Unit.', ['test-unit-resolver']],
  ['platform/resolver/tests/OHPP.Tests.Integration.', ['test-unit-resolver','test-integration','test-phone-host']],
  ['platform/resolver/', resolver],
  [bankRoot+'ui/test/', ['test-unit-bank-ui']],
  [bankRoot+'ui/', ['test-unit-bank-ui',...web]],
  [bankRoot+'tests/Bank.Tests.OfflineStrict/FrozenAppendix.json',
    ['test-unit-bank-offline','test-unit-resolver','test-ios-strict-native-host','test-phone-host']],
  [bankRoot+'tests/Bank.Tests.OfflineStrict/', ['test-unit-bank-offline']],
  [bankRoot+'tests/Bank.Tests.LabFence/', ['test-integration-bank-lab-fence',...composition]],
  [bankRoot+'tests/Bank.Tests.Integration/', storage],
  [bankRoot+'tests/Bank.Tests.Unit/StrictLab/', ['test-unit-bank',...storage,...composition]],
  [bankRoot+'tests/Bank.Tests.Unit/PhoneReview/', ['test-unit-bank',...storage]],
  [bankRoot+'tests/Bank.Tests.Unit/', ['test-unit-bank']],
  [bankRoot+'src/Bank.Presentation/wwwroot/index.html', ['test-unit-bank-ui',...web]],
  [bankRoot+'src/Bank.Presentation/wwwroot/', web],
  [bankRoot, bank],
  ['demo/mock-apps/dotnet/insurance-claims/tests/', ['test-unit-insurance']],
  ['demo/mock-apps/dotnet/insurance-claims/', ['test-unit-insurance',...web]],
  ['demo/client-cli/tests/', ['test-unit-cli']],
  ['demo/client-cli/', ['test-unit-cli','test-unit-resolver','test-integration']],
  ['sdks/dotnet/tests/', ['test-unit-sdk']],
  ['sdks/dotnet/', ['test-unit-sdk','test-unit-insurance','test-unit-cli',...lab]],
  ['sdks/node/tests/', ['test-unit-node-sdk']],
  ['sdks/node/', ['test-unit-node-sdk',...nodeApps,'test']],
  ...['marketplace','pizza'].flatMap(app => [
    ['demo/mock-apps/node/'+app+'/tests/', ['test-unit-'+app]],
    ['demo/mock-apps/node/'+app+'/', ['test-unit-'+app,...web]],
  ]),
  ['platform/portal/', ['test-unit-portal',...web]],
  ['platform/client-app/integration_test/', ['flutter-test-e2e']],
  ['platform/client-app/test/host/', ['test-phone-host']],
  ['platform/client-app/test/', ['flutter-test-unit']],
  ...['PhoneReviewTests.swift','PhoneRehearsal.swift'].map(name => [
    'platform/client-app/ios/StrictNativeCore/Tests/StrictNativeCoreTests/'+name,
    ['test-ios-strict-native-host','test-phone-host'],
  ]),
  ['platform/client-app/ios/StrictNativeCore/Tests/', ['test-ios-strict-native-host']],
  ['platform/client-app/ios/', ['test-ios-strict-native-host','test-phone-host']],
  ['platform/client-app/lib/', ['test-contracts','flutter-test-unit','test-phone-host']],
  ['platform/client-app/', ['test-contracts',...mobile]],
]

// The standalone SDK checks reuse production readers and their build inputs.
const conformanceSdkSources = [
  'sdks/node/src/',
  'sdks/dotnet/src/OHPP.Sdk/',
  'sdks/dotnet/src/OHPP.Protocol/',
]
const conformanceInputs = new Set([
  'demo/interop/alternate/alternate.mjs',
  'sdks/node/package.json',
  'sdks/node/package-lock.json',
  'sdks/node/tsconfig.json',
  'sdks/node/tests/unit/attestation-verification.test.ts',
  ...['OHPP.Sdk.Tests.Unit.csproj', 'ResolutionMethodVerificationTests.cs', 'DeviceAttestationTests.cs']
    .map(file => 'sdks/dotnet/tests/OHPP.Sdk.Tests.Unit/' + file),
])

export function plan(paths) {
  const selected = new Set()
  const unknown = []
  for (const file of paths) {
    if (siteInput(file)) selected.add('test-unit-site')
    if (independenceInput(file)) selected.add('independence')
    if (independenceOnlyInputs.has(file)) continue
    if (conformanceInputs.has(file) || conformanceSdkSources.some(prefix => file.startsWith(prefix)))
      selected.add('conformance')
    if (file.startsWith('site/')) continue
    if (/^platform\/portal\/src\/.*\.test\.tsx?$/.test(file)) {
      selected.add('test-unit-portal')
      continue
    }
    const suites = sharedTestInputs.get(file) ?? owners.find(([prefix]) => file.startsWith(prefix))?.[1]
    if (suites) for (const suite of suites) selected.add(suite)
    else if (/^(docs\/|research\/|README\.md$|LICENSE$|tests\/[^/]+\.md$)/.test(file))
      selected.add('test-contracts')
    else unknown.push(file)
  }
  const fallback = unknown.length > 0
  const include = suite => fallback || selected.has(suite)
  const separate = deferred.filter(include)
  if (selected.has('flutter-test-e2e')) separate.push('flutter-test-e2e')
  const host = fast.filter(include)
  return { changed: paths.length, fallback, unknown,
    suites: [...host,...separate], fast: host, deferred: separate }
}

export function changes(cwd, base, env = process.env) {
  const git = (...args) => execFileSync('git',args,{cwd,env,encoding:'utf8',maxBuffer:32*1024*1024})
  if (!base) {
    // Include branch commits as well as the checkout. A missing main ref
    // must never turn a shallow PR checkout into a clean report.
    const refs = git('for-each-ref','--format=%(refname)','refs/heads/main','refs/remotes/origin/main').trim().split('\n')
    const main = refs.find(ref => ref === 'refs/remotes/origin/main') || refs[0]
    if (!main) throw Error('No main ref. Supply VERIFY_BASE as a full Git object ID.')
    base = git('merge-base', main, 'HEAD').trim()
  }
  if (!/^(?:[a-f0-9]{40}|[a-f0-9]{64})$/.test(base)) throw Error('Expected full VERIFY_BASE object ID')
  const diff = ['diff','--no-ext-diff','--no-renames','--name-only','-z']
  const names = [
    git(...diff,'--cached',base,'--'),
    git(...diff,'--'),
    git('ls-files','--others','--exclude-standard','-z'),
  ]
  return [...new Set(names.flatMap(s => s.split('\0')).filter(Boolean))].sort()
}

function nodeTotals(text) {
  const node = text.match(/^# pass (\d+)\n# fail 0\n# cancelled 0\n# skipped (\d+)\n# todo (\d+)/m)
  return node ? {passed:+node[1], skipped:Number(node[2])+Number(node[3])} : null
}

export function totals(output, target) {
  const text = stripVTControlCharacters(output)
  const dotnet = [...text.matchAll(/Passed!\s*- Failed:\s*0, Passed:\s*(\d+), Skipped:\s*(\d+)/g)]
  if (target === 'conformance') {
    const node = nodeTotals(text)
    if (!node?.passed || !dotnet.length || dotnet.some(match => Number(match[1]) === 0)) return null
    return dotnet.reduce((s,m) =>
      ({passed:s.passed + Number(m[1]), skipped:s.skipped + Number(m[2])}), node)
  }
  if (dotnet.length) return dotnet.reduce((s,m) =>
    ({passed:s.passed + Number(m[1]), skipped:s.skipped + Number(m[2])}), {passed:0,skipped:0})
  const vitest = text.match(/\bTests\s+(\d+) passed[^\n]*?\((\d+)\)/)
  if (vitest) return {passed:+vitest[1],skipped:vitest[2]-vitest[1]}
  const flutter = text.match(/\+(\d+)(?:\s+~(\d+))?: All tests passed!/)
  if (flutter) return {passed:+flutter[1],skipped:Number(flutter[2]||0)}
  const swift = [...text.matchAll(/Executed (\d+) tests?, (?:with )?(?:(\d+) tests? skipped and )?0 failures/g)].at(-1)
  if (swift) return {passed:swift[1]-Number(swift[2]||0),skipped:Number(swift[2]||0)}
  return nodeTotals(text)
}

function invoke(target, goals) {
  return spawnSync('make',['--no-print-directory','FILTER=','SWIFT_TEST_FILTER=',
    'FLUTTER_HOST_FLAGS=','CONTRACT_REPORTER=tap',...goals], {
    encoding:'utf8',maxBuffer:32*1024*1024,
    env:{...process.env,MAKEFLAGS:'',MFLAGS:'',MAKEOVERRIDES:'',NO_COLOR:'1'},
  })
}

export function run(selection, execute = invoke) {
  const results = []
  const remaining = [...selection.fast]
  let buildSdk = true
  while (remaining.length) {
    const target = remaining.shift()
    const start = performance.now()
    const goals = target === 'test-unit-site' ? ['-C', 'site', target] : [target === 'test-unit-node-sdk' ? 'coverage-floors' : target]
    if (target === 'conformance') {
      goals.push('BUNDLE=')
      buildSdk = false
    }
    if (buildSdk && nodeApps.includes(target)) {
      goals.unshift('build-node-sdk')
      buildSdk = false
    }
    const response = execute(target, goals)
    const durationMs = Math.round(performance.now()-start)
    const counts = totals(response.stdout || '', target)
    const expected = {'test-unit-sdk':3, 'test-unit-resolver':7}[target]
    const complete = !expected || (response.stdout?.match(/Passed!\s*- Failed:/g) ?? []).length >= expected
    const ok = complete && response.status === 0 && counts?.passed > 0 && counts.skipped === 0
    results.push({target,goals,durationMs,exit:response.status,...counts})
    if (!ok) {
      const diagnostic = [response.error?.message,response.stdout,response.stderr].filter(Boolean).join('\n')
      return {...selection,status:'failed',results,remaining,diagnostic:diagnostic.slice(-4000), reason:!complete ? 'Missing project results' :
        response.status !== 0 ? 'Command failed' : 'Missing, empty or skipped test results'}
    }
  }
  const status = results.length ? 'passed' : selection.changed ? 'deferred' : 'clean'
  return {...selection,status,results,remaining}
}

function main(mode) {
  const start = performance.now()
  try {
    const selection = plan(changes(process.cwd(),process.env.VERIFY_BASE))
    if (mode === 'plan') return console.log(JSON.stringify(selection))
    const report = run(selection)
    report.durationMs = Math.round(performance.now()-start)
    if (report.status === 'failed') process.exitCode = 1
    if (mode === 'json') return console.log(JSON.stringify(report))
    console.log('Host feedback '+report.status+' ('+report.changed+' changed, '+report.durationMs+' ms)')
    if (selection.fallback) console.log('Full host selection for shared or unknown paths')
    for (const r of report.results)
      console.log(r.target+'  '+(r.passed ?? '?')+' passed, '+(r.skipped ?? '?')+' skipped, '+r.durationMs+' ms')
    if (report.remaining.length) console.log('Unrun: '+report.remaining.join(' '))
    if (report.deferred.length) console.log('Separate gates: '+report.deferred.join(' '))
    if (report.reason) console.error(report.reason, report.diagnostic)
  } catch (error) {
    console.log(JSON.stringify({status:'error',message:error.message}))
    process.exitCode = 1
  }
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv[2])
