import test from 'node:test'
import { readFileSync } from 'node:fs'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const cwd = fileURLToPath(new URL('../../', import.meta.url))

// Inspect the expanded recipes, including recursive Make invocations. No test
// processes or developer stacks should be started to verify suite selection.
function plan(...goals) {
  return execFileSync('make', ['-n', '_BANK_OFFLINE_ONLY=1', ...goals], {
    cwd, encoding: 'utf8', env: { ...process.env, MAKEFLAGS: '', MFLAGS: '', MAKEOVERRIDES: '' }
  })
}

test('validation schedules each test runner once and consumes the same coverage', () => {
  // A dry run must not try to read this nonexistent capture.
  const steps = plan('validate', 'BUNDLE=unused-during-planning.json').split('\n')
  const commands = steps.flatMap(line =>
    line.match(/dotnet test [^;&]+|^node --test .+|^npm (?:exec |--prefix ).+/g) ?? [])
  const sdk = commands.filter(line => line.startsWith('dotnet test sdks/dotnet/'))
  assert.equal(sdk.length, 4)
  // The two invocations of the Requester project must run disjoint tests.
  const requester = sdk.filter(line => line.includes('/OHPP.Sdk.Tests.Unit/'))
  assert.equal(requester.length, 2)
  assert.ok(requester.some(line => line.includes('FullyQualifiedName~ConformanceBundleTests')))
  assert.ok(requester.some(line => line.includes('FullyQualifiedName!~ConformanceBundleTests')))
  assert.equal(commands.filter(line => line.includes('conformance/*.test.mjs')).length, 1)
  assert.ok(commands.length > 0)
  const duplicates = commands.filter((line, i) => commands.indexOf(line) !== i)
  assert.deepEqual(duplicates, [])
  const node = commands.filter(line => line.includes('--prefix sdks/node run test'))
  assert.deepEqual(node, ['npm --prefix sdks/node run test:coverage'])
  assert.equal(commands.filter(line => line.includes('tests/contracts/')).length, 1)
  assert.ok(steps.indexOf('node scripts/check-coverage-floors.mjs') > steps.indexOf(node[0]))
})

test('Flutter verification only compares goldens and never rewrites them', () => {
  const commands = plan('flutter-test-unit', 'flutter-test-golden')
  assert.doesNotMatch(commands, /--update-goldens/)
  assert.equal(commands.match(/\bflutter test\b/g)?.length, 1)
  assert.match(plan('flutter-golden-update'), /--update-goldens/)
})

test('fast Bank and lab owners cannot pull in container tests', () => {
  for (const project of [
    'demo/mock-apps/dotnet/bank/tests/Bank.Tests.Unit/Bank.Tests.Unit.csproj',
    'platform/lab/OHPP.Lab.Tests.Unit/OHPP.Lab.Tests.Unit.csproj'
  ]) {
    assert.doesNotMatch(readFileSync(cwd + project, 'utf8'), /Testcontainers|Docker\.DotNet|Tests\.Integration/i)
  }
  const unit = plan('test-unit')
  assert.doesNotMatch(unit, /(?:docker (?:run|compose)|\.Tests\.(?:LabFence|LabComposition|Integration)\/|journey\.sh)/)
  assert.equal(unit.match(/Bank\.Tests\.OfflineStrict\.csproj/g)?.length, 1, 'one offline suite')
  assert.match(unit, /Category!=RequiresDocker/)
})

test('the isolated payment journey has one owner, outside host composition', () => {
  const commands = plan('test-lab-composition', 'test-lab-journey', 'test-integration-bank-lab-fence')
  assert.match(commands, /FullyQualifiedName!~PaymentJourneyTests/)
  assert.equal(commands.match(/\/journey\.sh/g)?.length, 1)
  assert.match(commands, /Bank\.Tests\.LabFence\.csproj/)
})

test('make operates the native host gate separately from device targets', () => {
  const commands = plan('test-ios-strict-native-host')
  assert.match(commands, /swift test --package-path platform\/client-app\/ios\/StrictNativeCore/)
  assert.doesNotMatch(commands, /xcodebuild|xcrun|flutter (?:devices|run|drive)/)
})

test('only the isolated TLS runner executes the Bank phone wire suite', () => {
  const db = plan('test-integration-bank')
  assert.match(db, /--filter "FullyQualifiedName!~\.PhoneReview\./)
  const tls = plan('test-bank-phone-tls')
  assert.match(tls, /TestCaseFilter:"FullyQualifiedName~\.PhoneReview\./)
  assert.doesNotMatch(tls, /dotnet test |--mount|-v \/|--network (?!none)/)
})

test('phone host rehearsal substitutes the Swift submission in the single Resolver suite', () => {
  const commands = plan('test-phone-host')
  assert.match(commands, /OHPP_MOBILE_REHEARSAL=/)
  assert.equal(commands.match(/swift test --package-path/g)?.length, 1)
  assert.equal(commands.match(/dotnet test .*Integration\.Api\.csproj/g)?.length, 1)
  assert.doesNotMatch(commands, /xcodebuild|xcrun|flutter (?:devices|run|drive)/)
})

test('the isolated iPhone build enables only strict review with an unsigned generic destination', () => {
  const build = plan('build-ios-strict-native-generic', 'OHPP_STRICT_REVIEW=true')
  assert.match(build, /-destination 'generic\/platform=iOS'/)
  assert.match(build, /CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO/)
  const defines = build.match(/\bDART_DEFINES=(\S+)/g)
  const exact = Buffer.from('OHPP_STRICT_REVIEW=true').toString('base64')
  assert.deepEqual(defines, ['DART_DEFINES=' + exact])
  assert.doesNotMatch(plan('build-ios-strict-native-generic'), /DART_DEFINES=/)
})

test('host checks do not run Debug contract generators or alter tracked clients', () => {
  const commands = plan('test-unit')
  for (const project of ['InsuranceClaims.Tests.Unit','OHPP.Cli.Tests.Unit']) {
    const matches = commands.split('\n').filter(cmd => cmd.includes(project + '.csproj'))
    assert.equal(matches.length, 1)
    assert.match(matches[0], /--configuration Release/)
  }
})

test('a linked phone handoff selects only the fixture producers and consumer', () => {
  const commands = plan('test-phone-host')
  assert.match(commands, /--filter .*testNativeReviewToGenuineMethodProducerBoundary/)
  assert.match(commands, /--filter .*testEnrollmentStartThroughPossessionAndRawHashes/)
  assert.match(commands, /FullyQualifiedName~OHPP.Tests.Integration.Api.Strict.Phone.PhoneDecisionTests.FrozenSubmissionYieldsExactSwiftFrameAndHistoricalRetryUnderCurrentAccess/)
})

test('concrete hosted dotnet projects require evidence of execution without skips', () => {
  const commands = plan('test-unit-sdk','test-unit-lab','test-integration-bank','test-resolver-http')
  assert.equal(commands.match(/RunConfiguration.TreatNoTestsAsError=true/g)?.length, 6)
  assert.equal(commands.match(/notExecuted="0"/g)?.length, 6)
})
