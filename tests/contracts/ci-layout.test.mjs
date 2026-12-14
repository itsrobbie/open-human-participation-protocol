import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { compileFunction } from 'node:vm'

function workflow(name) {
  return readFileSync(new URL(`../../.github/workflows/${name}.yml`, import.meta.url), 'utf8')
}

function job(yaml, id) {
  const jobs = yaml.split(/^jobs:\n/m)[1]
  const section = jobs?.split(new RegExp(`^  ${id}:\\n`, 'm'))[1]?.split(/^  [a-z][\w-]*:\n/m)[0]
  assert.ok(section, `Missing job ${id}`)
  return section
}

test('strict host keeps all original suites and requires success from both parallel owners', () => {
  const yaml = workflow('strict-host')
  const dotnet = job(yaml, 'dotnet')
  const ui = job(yaml, 'bank-ui')
  const gate = job(yaml, 'strict')

  assert.match(dotnet, /^      fail-fast: false$/m)
  assert.match(dotnet, /^        lane: \[host, storage, transport\]$/m)
  for (const [lane, targets] of [
    ['host', 'test-unit-sdk test-unit-lab test-unit-bank test-unit-bank-offline test-resolver-http'],
    ['storage', 'test-integration-bank test-integration-bank-lab-fence test-lab-composition'],
    ['transport', 'test-lab-strict-tls test-bank-phone-tls test-lab-journey'],
  ]) {
    const step = new RegExp(`if: matrix\\.lane == '${lane}'\\n        run: make ${targets}$`, 'm')
    assert.match(dotnet, step)
  }
  assert.match(ui, /^        run: make install-bank-ui test-unit-bank-ui$/m)
  assert.doesNotMatch(dotnet + ui, /^    (?:needs|continue-on-error):/m)
  assert.match(gate, /^    needs: \[dotnet, bank-ui\]$/m)
  assert.match(gate, /^    if: \$\{\{ always\(\) \}\}$/m)
  assert.match(gate, /DOTNET_RESULT: \$\{\{ needs\.dotnet\.result \}\}/)
  assert.match(gate, /BANK_UI_RESULT: \$\{\{ needs\.bank-ui\.result \}\}/)
  const script = gate.split(/^        run: \|\n/m)[1]
  assert.ok(script, 'Missing strict gate script')
  for (const dotnetResult of ['success', 'failure', 'cancelled', 'skipped', '']) {
    for (const uiResult of ['success', 'failure', 'cancelled', 'skipped', '']) {
      const result = spawnSync('bash', ['-e', '-c', script], {
        env: { ...process.env, DOTNET_RESULT: dotnetResult, BANK_UI_RESULT: uiResult },
      })
      assert.equal(result.status, dotnetResult === 'success' && uiResult === 'success' ? 0 : 1,
        `strict check result for ${dotnetResult}/${uiResult}`)
    }
  }
})

test('main retains each workflow and Playwright still owns contracts, coverage and the real browser gate', () => {
  for (const name of ['flutter-ci', 'playwright-e2e', 'strict-host']) {
    assert.match(workflow(name), /^  push:\n    branches: (?:\[main\]|\n      - main)\n  pull_request:/m)
  }

  const yaml = workflow('playwright-e2e')
  assert.match(job(yaml, 'contracts'), /name: Contracts lint \(P1 testids \+ dev surfaces\)[\s\S]+run: make test-contracts/)
  assert.match(job(yaml, 'coverage-floors'), /name: Coverage floors \(Phase 5\.1 gate\)[\s\S]+run: make coverage-floors/)

  const e2e = job(yaml, 'e2e')
  assert.match(e2e, /name: Playwright whole-case E2E \(isolated stack\)/)
  const setupAndRun = e2e.split(/^      - name: /m).filter(step =>
    /^(?:Set up Python 3|Restore E2E npm downloads|Install E2E dependencies|Install Playwright browser|Run Playwright whole-case E2E)/.test(step))
  assert.equal(setupAndRun.length, 5)
  for (const step of setupAndRun) {
    assert.match(step, /^        if: steps\.route\.outputs\.browser != 'skip'$/m)
  }
  assert.match(e2e, /TEARDOWN_FULL: '1'\n        run: make test/)
  assert.match(e2e, /if: failure\(\) && steps\.route\.outputs\.browser != 'skip'/)

  const flutter = workflow('flutter-ci')
  assert.match(job(flutter, 'native'), /name: Native review on the macOS host[\s\S]+run: make test-ios-strict-native-host/)
  const container = job(flutter, 'flutter')
  assert.match(container, /name: Lint \+ Test \+ Goldens \(one-OS image\)/)
  assert.match(container, /flutter pub get && flutter analyze --no-pub --no-fatal-infos && flutter test --no-pub/)
  assert.equal((container.match(/flutter pub get/g) ?? []).length, 1)
  assert.match(container, /if: failure\(\)\n        uses: actions\/upload-artifact@v4[\s\S]+path: platform\/client-app\/test\/\*\*\/failures\/\*\.png/)
})

test('dependency caches are scoped to their inputs and shared saves originate on main', () => {
  const strict = workflow('strict-host')
  const web = workflow('playwright-e2e')
  const cacheOwners = [
    [job(strict, 'dotnet'), /matrix\.lane.*steps\.sdk\.outputs\.dotnet-version.*hashFiles\('global\.json', '\*\*\/\*\.csproj'/],
    [job(strict, 'bank-ui'), /hashFiles\('demo\/mock-apps\/dotnet\/bank\/ui\/package-lock\.json'\)/],
    [job(web, 'coverage-floors'), /hashFiles\('sdks\/node\/package-lock\.json'\)/],
    [job(web, 'e2e'), /hashFiles\('tests\/e2e\/package-lock\.json'\)/],
  ]
  for (const [owner, key] of cacheOwners) {
    assert.match(owner, /uses: actions\/cache\/restore@v4/)
    assert.match(owner, key)
    assert.match(owner, /if: github\.event_name == 'push' && github\.ref == 'refs\/heads\/main'.*\n        uses: actions\/cache\/save@v4/)
  }
  assert.match(job(workflow('flutter-ci'), 'flutter'), /cache-to: .*github\.event_name == 'push' && github\.ref == 'refs\/heads\/main'.*type=gha/)
})

const base = 'b'.repeat(40)
const head = 'a'.repeat(40)
const formTest = 'demo/mock-apps/dotnet/bank/ui/test/transfer-form-validation.test.ts'
const bankTest = 'demo/mock-apps/dotnet/bank/tests/Bank.Tests.Unit/AccountServiceTests.cs'
const purePlan = JSON.stringify({ suites: ['test-contracts', 'test-unit-bank-ui'], fallback: false })

function runBrowserRoute({
  event = 'pull_request',
  parents = `${base} ${head}\n`,
  mergeBase = base,
  paths = [formTest],
  plan = purePlan,
  plannerError = false,
  historyError = false,
} = {}) {
  const yaml = job(workflow('playwright-e2e'), 'e2e')
  const source = yaml.match(/^          node --input-type=module <<'JS'\n([\s\S]*?)^          JS$/m)?.[1]
  assert.ok(source, 'Missing browser routing script')
  const script = source.replace(/^ {10}/gm, '').replace(/^import .*\n/gm, '')
  const route = compileFunction(script, ['execFileSync', 'appendFileSync', 'process', 'console'])

  const calls = []
  const outputs = []
  route((command, args, options) => {
    calls.push({ command, args, verifyBase: options.env?.VERIFY_BASE })
    switch (`${command} ${args[0]}`) {
      case 'git show':
        if (historyError) throw new Error('missing history')
        return parents
      case 'git merge-base':
        return mergeBase + '\n'
      case 'git diff':
        return paths.map(path => path + '\0').join('')
      case 'make --no-print-directory':
        if (plannerError) throw new Error('planner unavailable')
        return plan
      default:
        throw new Error(`Unexpected command ${command}`)
    }
  }, (file, output) => outputs.push([file, output]), {
    env: { GITHUB_EVENT_NAME: event, PR_BASE: base, PR_HEAD: head, GITHUB_OUTPUT: 'output' },
  }, { log() {} })

  assert.equal(outputs.length, 1)
  assert.equal(outputs[0][0], 'output')
  return { output: outputs[0][1], calls }
}

test('a verified test-only PR may omit browser setup through the canonical Make plan', () => {
  const { output, calls } = runBrowserRoute({
    paths: [bankTest],
    plan: '{"suites":["test-unit-bank"],"fallback":false}',
  })
  assert.equal(output, 'browser=skip\n')
  assert.deepEqual(calls.find(call => call.command === 'make'), {
    command: 'make',
    args: ['--no-print-directory', '-s', 'verify-plan'],
    verifyBase: base,
  })
  assert.deepEqual(calls.find(call => call.args[0] === 'diff').args, [
    'diff', '--no-ext-diff', '--name-only', '-z', '--no-renames', base, 'HEAD', '--',
  ])
})

test('browser routing defaults to full for main, changed runtime, uncertain history or an unsafe plan', () => {
  for (const [label, options, callsPlanner] of [
    ['main', { event: 'push' }, false],
    ['missing history', { historyError: true }, false],
    ['wrong PR head', { parents: `${base} ${base}\n` }, false],
    ['wrong merge base', { mergeBase: head }, false],
    ['mixed runtime and unit', { paths: [formTest, 'sdks/node/src/index.ts'] }, false],
    ['shared Bank phone test', {
      paths: ['demo/mock-apps/dotnet/bank/tests/Bank.Tests.Unit/PhoneReview/PhoneReviewTests.cs'],
    }, false],
    ['planner configuration edit', { paths: [formTest, 'Makefile'] }, false],
    ['empty diff', { paths: [] }, false],
    ['fallback', { plan: '{"suites":["test-unit-bank-ui"],"fallback":true}' }, true],
    ['unexpected stdout', { plan: 'warning\n' + purePlan }, true],
    ['missing plan', { plannerError: true }, true],
    ['browser planned', { plan: '{"suites":["test-unit-bank-ui","test"],"fallback":false}' }, true],
    ['missing owner', { plan: '{"suites":["test-contracts"],"fallback":false}' }, true],
    ['resolver unit is not fully owned', { plan: '{"suites":["test-unit-bank-ui","test-unit-resolver"],"fallback":false}' }, true],
    ['unknown target', { plan: '{"suites":["test-unit-bank-ui","unknown"],"fallback":false}' }, true],
  ]) {
    const { output, calls } = runBrowserRoute(options)
    assert.equal(calls.some(call => call.command === 'make'), callsPlanner, label)
    assert.equal(output, 'browser=run\n', label)
  }
})

test('hosted component gate owns the migrated Portal error state', () => {
  const yaml = workflow('portal')
  assert.match(yaml, /branches: \[main\]/)
  assert.match(yaml, /pull_request:\n    paths:[\s\S]+platform\/portal\/\*\*/)
  assert.match(yaml, /npm --prefix platform\/portal ci[\s\S]+make test-unit-portal/)
  const p = 'platform/portal/src/pages/Dashboard.test.tsx'
  const {output} = runBrowserRoute({ paths:[p], plan:JSON.stringify({fallback:false,suites:['test-unit-portal']}) })
  assert.equal(output, 'browser=skip\n')
})

test('hosted omission is confined to known SDK test project roots', () => {
  const plan = JSON.stringify({fallback:false, suites:['test-unit-sdk']})
  for (const name of ['OHPP.Protocol','OHPP.Sdk','OHPP.Sdk.Server','Other']) {
    const paths = ['sdks/dotnet/tests/'+name+'.Tests.Unit/ValidationTests.cs']
    assert.equal(runBrowserRoute({paths,plan}).output, name === 'Other' ? 'browser=run\n' : 'browser=skip\n')
  }
})
