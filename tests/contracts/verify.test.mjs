import test from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { mkdtempSync, rmSync, writeFileSync, renameSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { plan, changes, run, totals } from '../../scripts/verify.mjs'

const bank = 'demo/mock-apps/dotnet/bank/'
const form = bank + 'ui/test/transfer-form-validation.test.ts'
const lab = 'platform/lab/OHPP.Lab.Tests.Unit/AttemptTests.cs'
const selected = paths => plan(paths).suites
test('smallest tests, stable union and no duplicate runners', () => {
  assert.deepEqual(selected([form]), ['test-unit-bank-ui'])
  const both = selected([lab, form])
  assert.deepEqual(both, selected([form, lab, lab]))
  assert.deepEqual(both.sort(), ['test-unit-bank-ui', 'test-unit-lab'])
  assert.deepEqual(selected(['sdks/node/tests/unit/foo.test.ts']), ['test-unit-node-sdk'])
  assert.deepEqual(selected(['platform/client-app/ios/StrictNativeCore/Tests/Foo.swift']), ['test-ios-strict-native-host'])
  assert.deepEqual(selected(['platform/client-app/test/foo_test.dart']), ['flutter-test-unit'])
  assert.deepEqual(selected([]), [])
})
test('shared inputs propagate downstream, heavier checks stay explicit', () => {
  const { fast, deferred } = plan(['sdks/dotnet/src/OHPP.Protocol/Example.cs'])
  for (const target of ['sdk','bank','bank-offline','resolver','lab','cli','insurance'])
    assert.ok(fast.includes('test-unit-' + target), target)
  for (const target of ['test','test-lab-journey','test-integration','test-lab-composition','test-bank-phone-tls'])
    assert.ok(deferred.includes(target), target)
  for (const target of ['test-unit-node-sdk','test-unit-pizza','test-unit-marketplace','test'])
    assert.ok(selected(['sdks/node/src/index.ts']).includes(target))
  assert.ok(selected([bank+'ui/src/Transfer.vue']).includes('test'))
  assert.ok(selected(['platform/resolver/src/App.cs']).includes('test-integration'))
  assert.ok(selected(['platform/portal/src/App.tsx']).includes('test-unit-portal'))
})
test('unknown and orchestration inputs fail wide with only host tests in fast', () => {
  for (const path of ['future/src/app.cs','Makefile','scripts/verify.mjs','.github/workflows/strict-host.yml']) {
    const p = plan([path])
    assert.equal(p.fallback, true)
    assert.ok(p.suites.includes('test'))
    assert.ok(p.fast.includes('test-contracts'))
    assert.ok(p.fast.every(t => /^(conformance$|test-unit-|test-contracts$|test-ios-strict-native-host$|flutter-test-unit$)/.test(t)))
    assert.equal(new Set(p.suites).size, p.suites.length)
  }
})
test('Git includes both rename sides, deletes, staged, unstaged and untracked unusual paths', t => {
  const cwd = mkdtempSync(join(tmpdir(), 'ohpp-verify-'))
  t.after(() => rmSync(cwd, {recursive:true, force:true}))
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.startsWith('GIT_')))
  const git = (...args) => execFileSync('git', args, { cwd, env, encoding:'utf8' }).trim()
  git('init','-q')
  for (const f of ['old','tracked','deleted']) writeFileSync(join(cwd,f),f)
  git('add','.')
  const base = git('write-tree')
  renameSync(join(cwd,'old'),join(cwd,'new name'))
  git('add','-A')
  writeFileSync(join(cwd,'tracked'),'different')
  rmSync(join(cwd,'deleted'))
  writeFileSync(join(cwd,'x\ny'),'one')
  assert.deepEqual(changes(cwd,base,env).sort(), ['deleted','new name','old','tracked','x\ny'])
  assert.throws(() => changes(cwd,'--help'))
})
test('report retains skips, never turns missing output or a failed suite into a pass', () => {
  assert.deepEqual(totals('Passed!  - Failed: 0, Passed: 3, Skipped: 1, Total: 4'), {passed:3, skipped:1})
  assert.deepEqual(totals(' Tests  4 passed (4)'), {passed:4, skipped:0})
  assert.equal(totals('unrecognised'), null)
  const p = plan([form,lab])
  for (const result of [{status:0,stdout:''},{status:1,stdout:'Tests  4 passed (4)'}]) {
    const report = run(p, () => result)
    assert.equal(report.status, 'failed')
    assert.equal(report.results.length, 1)
    assert.equal(report.remaining.length, 1)
  }
})

test('linked fixtures and CLI consumers propagate without unrelated browser runs', () => {
  assert.ok(selected(['demo/client-cli/src/OHPP.Cli.Services/Service.cs']).includes('test-integration'))
  assert.deepEqual(selected(['platform/resolver/tests/OfflineStrictIntegration/StrictMarkerMethod.cs']), ['test-unit-bank-offline'])
  const shared = selected([bank+'tests/Bank.Tests.Unit/StrictLab/PaymentScenario.cs'])
  for (const name of ['test-unit-bank','test-integration-bank','test-lab-composition','test-lab-journey'])
    assert.ok(shared.includes(name))
  assert.ok(!shared.includes('test'))
  assert.deepEqual(selected([bank+'src/Bank.Presentation/wwwroot/index.html']),
    ['test-contracts','test-unit-bank-ui','test'])
  assert.ok(selected([bank+'src/Bank.Presentation/wwwroot/file.js']).includes('test-contracts'))
  assert.deepEqual(selected(['platform/portal/src/pages/Dashboard.test.tsx']), ['test-unit-portal'])
})

test('reject incomplete reports and surface skipped cases from each host runner', () => {
  assert.deepEqual(totals('# pass 27\n# fail 0\n# cancelled 0\n# skipped 1\n# todo 2'), {passed:27,skipped:3})
  assert.equal(totals('...'), null)
  assert.deepEqual(totals('Executed 3 tests, with 1 test skipped and 0 failures'), {passed:2, skipped:1})
  assert.deepEqual(totals('00:05 +53 ~1: All tests passed!'), {passed:53,skipped:1})
  assert.equal(run(plan(['sdks/dotnet/tests/X.cs']), () => ({
    status:0, stdout:'Passed! - Failed: 0, Passed: 42, Skipped: 0, Total: 42'
  })).status, 'failed')
})

const schemaResults = '# pass 3\n# fail 0\n# cancelled 0\n# skipped 0\n# todo 0'
const dotnetResults = 'Passed! - Failed: 0, Passed: 5, Skipped: 0, Total: 5'

test('building Node consumers uses one fresh SDK and one coverage run', () => {
  const commands = []
  const result = run(plan(['sdks/node/src/index.ts']), (target, goals) => {
    commands.push(...goals)
    const stdout = target === 'conformance' ? schemaResults + '\n' + dotnetResults : 'Tests  4 passed (4)'
    return {status:0,stdout}
  })
  assert.equal(result.status, 'passed')
  assert.deepEqual(commands, ['conformance','BUNDLE=','coverage-floors','test-unit-pizza','test-unit-marketplace'])
})

test('cross-language fixture consumers and explicit bridge tests cannot disappear into ordinary widget discovery', () => {
  const fixture = selected([bank+'tests/Bank.Tests.OfflineStrict/FrozenAppendix.json'])
  assert.deepEqual(fixture, ['test-unit-bank-offline','test-unit-resolver','test-ios-strict-native-host','test-phone-host'])
  assert.deepEqual(selected(['platform/client-app/test/host/phone_dispatch.dart']), ['test-phone-host'])
  assert.deepEqual(selected(['platform/client-app/ios/StrictNativeCore/Tests/StrictNativeCoreTests/PhoneRehearsal.swift']),
    ['test-ios-strict-native-host','test-phone-host'])
  const handoff = run(plan(['platform/client-app/integration_test/e2e_flows_test.dart']), () => { throw Error('unexpected host execution') })
  assert.equal(handoff.status,'deferred')
  assert.deepEqual(handoff.results,[])
  assert.ok(handoff.deferred.includes('flutter-test-e2e'))
})

test('scripted agent logic runs with contracts, browser wiring only for implementation changes', () => {
  assert.deepEqual(selected(['demo/agent/tests/logic.test.js']), ['test-contracts'])
  assert.deepEqual(selected(['demo/agent/src/main.js']), ['test-contracts', 'test'])
})

test('offline conformance keeps its host check and shared Alternate wiring selects the smoke', () => {
  for (const [file, expected] of [
    ['conformance/schema.test.mjs', ['conformance']],
    ['demo/interop/alternate/conformance.mjs', ['conformance']],
    ['demo/interop/alternate/requester-metadata.json', ['conformance']],
    ['demo/interop/alternate/alternate.mjs', ['test-contracts', 'conformance', 'independence']],
    ['docs/04-specification/schemas/ohpp-1.0.schema.json', ['test-unit-site', 'conformance']],
    ['docs/04-specification/examples/conformance.json', ['test-unit-site', 'conformance']],
    ['sdks/dotnet/tests/OHPP.Sdk.Tests.Unit/ConformanceBundleTests.cs', ['conformance']],
  ]) assert.deepEqual(selected([file]), expected, file)
})

test('cross-provider wiring is listed as a separate Docker check without launching it', () => {
  const selection = plan(['demo/interop/independence.mjs'])
  assert.equal(selection.fallback, false)
  assert.deepEqual(selection.fast, [])
  assert.deepEqual(selection.deferred, ['independence'])
  assert.equal(run(selection, () => { throw Error('unexpected host execution') }).status, 'deferred')
})

test('working-tree conformance runs the default bundle and requires results from both test runners', () => {
  const selection = plan(['conformance/check.mjs'])
  const report = run(selection, (target, goals) => {
    assert.equal(target, 'conformance')
    assert.deepEqual(goals, ['conformance', 'BUNDLE='])
    return {status:0, stdout:schemaResults + '\n' + dotnetResults}
  })
  assert.equal(report.status, 'passed')
  assert.equal(report.results[0].passed, 8)
  for (const stdout of [schemaResults, dotnetResults, schemaResults.replace('# skipped 0', '# skipped 1') + '\n' + dotnetResults])
    assert.equal(run(selection, () => ({status:0, stdout})).status, 'failed')
})
