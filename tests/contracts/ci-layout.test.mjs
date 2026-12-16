import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import test from 'node:test'

function workflow(name) {
  return readFileSync(new URL(`../../.github/workflows/${name}.yml`, import.meta.url), 'utf8')
}

function job(yaml, id) {
  const jobs = yaml.split(/^jobs:\n/m)[1]
  const section = jobs?.split(new RegExp(`^  ${id}:\\n`, 'm'))[1]?.split(/^  [a-z][\w-]*:\n/m)[0]
  assert.ok(section, `Missing job ${id}`)
  return section
}

test('strict lanes keep all original suites and the aggregate only accepts skipped for irrelevant flags', () => {
  const yaml = workflow('playwright-e2e')
  const dotnet = job(yaml, 'dotnet')
  const ui = job(yaml, 'bank-ui')
  const gate = job(yaml, 'strict')

  assert.match(dotnet, /^      fail-fast: false$/m)
  assert.match(dotnet, /^        lane: .*fromJSON\(needs\.contracts\.outputs\.dotnet_lanes \|\|.*host.*storage.*transport/m)
  for (const [lane, targets] of [
    ['host', 'test-unit-sdk test-unit-lab test-unit-bank test-unit-bank-offline test-resolver-http'],
    ['storage', 'test-integration-bank test-integration-bank-lab-fence test-lab-composition'],
    ['transport', 'test-lab-strict-tls test-bank-phone-tls test-lab-journey'],
  ]) {
    const step = new RegExp(`if: matrix\\.lane == '${lane}'\\n        run: make ${targets}$`, 'm')
    assert.match(dotnet, step)
  }
  assert.match(ui, /^        run: make install-bank-ui test-unit-bank-ui$/m)
  assert.doesNotMatch(dotnet + ui, /continue-on-error:/)
  assert.match(gate, /^    needs: \[contracts, dotnet, bank-ui\]$/m)
  assert.match(gate, /^    if: \$\{\{ always\(\) && \(needs\.contracts\.result != 'success' \|\| needs\.contracts\.outputs\.dotnet != 'false' \|\| needs\.contracts\.outputs\.bank_ui != 'false' \|\| needs\.contracts\.outputs\.strict != 'false'\) \}\}$/m)
  assert.match(gate, /CONTRACTS_RESULT: \$\{\{ needs\.contracts\.result \}\}/)
  assert.match(gate, /DOTNET_RESULT: \$\{\{ needs\.dotnet\.result \}\}/)
  assert.match(gate, /BANK_UI_RESULT: \$\{\{ needs\.bank-ui\.result \}\}/)
  assert.match(gate, /DOTNET_FLAG: \$\{\{ needs\.contracts\.outputs\.dotnet \}\}/)
  assert.match(gate, /BANK_UI_FLAG: \$\{\{ needs\.contracts\.outputs\.bank_ui \}\}/)
  const script = gate.split(/^        run: \|\n/m)[1]
  assert.ok(script, 'Missing strict gate script')

  const cases = [
    ['both applicable lanes passed', 'success', 'true', 'true', 'success', 'success', 0],
    ['Bank UI outside scope', 'success', 'true', 'false', 'success', 'skipped', 0],
    ['.NET outside scope', 'success', 'false', 'true', 'skipped', 'success', 0],
    ['applicable .NET skipped', 'success', 'true', 'false', 'skipped', 'skipped', 1],
    ['applicable Bank UI failed', 'success', 'false', 'true', 'skipped', 'failure', 1],
    ['applicable .NET cancelled', 'success', 'true', 'false', 'cancelled', 'skipped', 1],
    ['failed routing prerequisite', 'failure', 'true', 'true', 'success', 'success', 1],
    ['missing .NET selection', 'success', '', 'true', 'success', 'success', 1],
    ['invalid Bank UI selection', 'success', 'true', 'yes', 'success', 'success', 1],
  ]
  for (const [label, contracts, dotnetFlag, bankFlag, dotnetResult, bankResult, expected] of cases) {
    const result = spawnSync('bash', ['-e', '-c', script], {
      env: {
        ...process.env,
        CONTRACTS_RESULT: contracts,
        DOTNET_FLAG: dotnetFlag,
        DOTNET_RESULT: dotnetResult,
        BANK_UI_FLAG: bankFlag,
        BANK_UI_RESULT: bankResult,
      },
    })
    assert.equal(result.status, expected, label)
  }
})

test('distinct main pushes cannot supersede each other while PR updates can', () => {
  const yaml = workflow('playwright-e2e')
  assert.match(yaml, /^concurrency:\n  group: [^\n]*\$\{\{ github\.event_name == 'push' && github\.sha \|\| github\.ref \}\}\n  cancel-in-progress: true$/m)
})

test('one unfiltered workflow routes every former job from contracts and preserves its workload', () => {
  const yaml = workflow('playwright-e2e')
  assert.match(yaml, /^  push:\n    branches: \[main\]$/m)
  assert.match(yaml, /^  pull_request:$/m)
  assert.doesNotMatch(yaml, /^\s+paths:/m)
  for (const name of ['flutter-ci', 'portal', 'strict-host']) {
    assert.equal(existsSync(new URL(`../../.github/workflows/${name}.yml`, import.meta.url)), false, `${name} workflow should be migrated`)
  }

  const contracts = job(yaml, 'contracts')
  assert.match(contracts, /name: Contracts lint \(P1 testids \+ dev surfaces\)[\s\S]+run: make test-contracts/)
  assert.match(contracts, /ref: \$\{\{ github\.sha \}\}/)
  assert.match(contracts, /^          fetch-depth: 0$/m)
  for (const output of ['coverage', 'e2e', 'dotnet', 'dotnet_lanes', 'bank_ui', 'portal', 'native', 'flutter', 'strict', 'conformance', 'independence']) {
    assert.match(contracts, new RegExp(`^      ${output}: \\$\\{\\{ steps\\.route\\.outputs\\.${output} \\}\\}$`, 'm'), `contracts output ${output}`)
  }
  assert.match(contracts, /^        id: route$/m)
  assert.match(contracts, /PR_BASE: \$\{\{ github\.event\.pull_request\.base\.sha \}\}/)
  assert.match(contracts, /PR_HEAD: \$\{\{ github\.event\.pull_request\.head\.sha \}\}/)
  assert.match(contracts, /PUSH_BEFORE: \$\{\{ github\.event\.before \}\}/)
  assert.match(contracts, /PUSH_AFTER: \$\{\{ github\.event\.after \}\}/)
  assert.match(contracts, /^        run: node scripts\/ci-plan\.mjs$/m)
  assert.doesNotMatch(contracts, /^\s+GITHUB_(SHA|EVENT_NAME):/m)

  for (const [id, output] of [
    ['coverage-floors', 'coverage'],
    ['conformance', 'conformance'],
    ['independence', 'independence'],
    ['e2e', 'e2e'],
    ['dotnet', 'dotnet'],
    ['bank-ui', 'bank_ui'],
    ['portal', 'portal'],
    ['native', 'native'],
    ['flutter', 'flutter'],
  ]) {
    const section = job(yaml, id)
    assert.match(section, /^    needs: contracts$/m, `${id} needs contracts`)
    assert.match(section, new RegExp(`^    if: needs\\.contracts\\.outputs\\.${output} != 'false'$`, 'm'), `${id} gated on ${output}`)
  }

  for (const [id, runner] of [
    ['contracts', 'ubuntu-latest'],
    ['conformance', 'ubuntu-latest'],
    ['independence', 'ubuntu-latest'],
    ['coverage-floors', 'ubuntu-latest'],
    ['e2e', 'ubuntu-latest'],
    ['dotnet', 'ubuntu-latest'],
    ['bank-ui', 'ubuntu-latest'],
    ['strict', 'ubuntu-latest'],
    ['portal', 'ubuntu-latest'],
    ['native', 'macos-latest'],
    ['flutter', 'ubuntu-latest'],
  ]) {
    assert.match(job(yaml, id), new RegExp(`^    runs-on: ${runner}$`, 'm'), `${id} runner`)
  }

  assert.match(job(yaml, 'coverage-floors'), /name: Coverage floors \(Phase 5\.1 gate\)[\s\S]+run: make coverage-floors/)
  const conformance = job(yaml, 'conformance')
  assert.match(conformance, /uses: actions\/setup-node@v4\n +with:\n +node-version: '20'/)
  assert.match(conformance, /uses: actions\/setup-dotnet@v4\n +with:\n +dotnet-version: '8\.0\.x'/)
  assert.deepEqual([...conformance.matchAll(/^ +(?:- )?run: (.+)$/gm)].map(match => match[1]), ['make conformance'])
  // Actual check names preserved from the former workflows (matrix name stays literal).
  assert.match(job(yaml, 'dotnet'), /^    name: Strict \.NET \(\$\{\{ matrix\.lane \}\}\)$/m)
  assert.match(job(yaml, 'bank-ui'), /^    name: Strict Bank form component$/m)
  assert.match(job(yaml, 'native'), /^    name: Native review on the macOS host$/m)
  assert.match(job(yaml, 'flutter'), /^    name: Lint \+ Test \+ Goldens \(one-OS image\)$/m)
  // `strict` and `portal` had implicit check names (job id); keep them implicit.
  assert.doesNotMatch(job(yaml, 'strict'), /^    name:/m)
  assert.doesNotMatch(job(yaml, 'portal'), /^    name:/m)

  const e2e = job(yaml, 'e2e')
  assert.match(e2e, /name: Playwright whole-case E2E \(isolated stack\)/)
  const setupAndRun = e2e.split(/^      - name: /m).filter(step =>
    /^(?:Set up Python 3|Restore E2E npm downloads|Install E2E dependencies|Install Playwright browser|Run Playwright whole-case E2E)/.test(step))
  assert.equal(setupAndRun.length, 5)
  for (const step of setupAndRun) {
    assert.doesNotMatch(step, /steps\.route/)
  }
  assert.match(e2e, /TEARDOWN_FULL: '1'\n        run: make test/)
  assert.match(e2e, /if: failure\(\)\n        uses: actions\/upload-artifact@v4/)

  assert.match(job(yaml, 'portal'), /node-version: '22'[\s\S]+cache: npm[\s\S]+npm --prefix platform\/portal ci[\s\S]+run: make test-unit-portal/)

  assert.match(job(yaml, 'native'), /name: Native review on the macOS host[\s\S]+run: make test-ios-strict-native-host/)
  const container = job(yaml, 'flutter')
  assert.match(container, /name: Lint \+ Test \+ Goldens \(one-OS image\)/)
  assert.match(container, /flutter pub get && flutter analyze --no-pub --no-fatal-infos && flutter test --no-pub/)
  assert.equal((container.match(/flutter pub get/g) ?? []).length, 1)
  assert.match(container, /if: failure\(\)\n        uses: actions\/upload-artifact@v4[\s\S]+path: platform\/client-app\/test\/\*\*\/failures\/\*\.png/)
})

test('independence uses its Make smoke and cleanup in an explicit fresh Ubuntu stack', () => {
  const smoke = job(workflow('playwright-e2e'), 'independence')
  assert.match(smoke, /^      STACK_ID: '1'$/m)
  assert.match(smoke, /uses: actions\/setup-node@v4\n +with:\n +node-version: '22'/)
  assert.match(smoke, /uses: actions\/setup-python@v5\n +with:\n +python-version: '3\.12'/)
  assert.match(smoke, /^        run: make independence$/m)
  assert.match(smoke, /^        if: always\(\)\n        run: make independence-stop$/m)
  assert.doesNotMatch(smoke, /continue-on-error|make test|playwright install/)
})

test('dependency caches are scoped to their inputs and shared saves originate on main', () => {
  const yaml = workflow('playwright-e2e')
  const cacheOwners = [
    [job(yaml, 'dotnet'), /matrix\.lane.*steps\.sdk\.outputs\.dotnet-version.*hashFiles\('global\.json', '\*\*\/\*\.csproj'/],
    [job(yaml, 'bank-ui'), /hashFiles\('demo\/mock-apps\/dotnet\/bank\/ui\/package-lock\.json'\)/],
    [job(yaml, 'coverage-floors'), /hashFiles\('sdks\/node\/package-lock\.json'\)/],
    [job(yaml, 'e2e'), /hashFiles\('tests\/e2e\/package-lock\.json'\)/],
  ]
  for (const [owner, key] of cacheOwners) {
    assert.match(owner, /uses: actions\/cache\/restore@v4/)
    assert.match(owner, key)
    assert.match(owner, /if: github\.event_name == 'push' && github\.ref == 'refs\/heads\/main'.*\n        uses: actions\/cache\/save@v4/)
  }
  assert.match(job(yaml, 'flutter'), /cache-to: .*github\.event_name == 'push' && github\.ref == 'refs\/heads\/main'.*type=gha/)
})

test('only the main push can deploy the checked website artifact', () => {
  const yaml = workflow('playwright-e2e')
  const build = job(yaml, 'site')
  const deploy = job(yaml, 'pages-deploy')
  assert.match(build, /needs\.contracts\.outputs\.site/)
  assert.match(build, /make -C site test-unit-site[^]*actions\/upload-pages-artifact@/)
  assert.doesNotMatch(build, /pages: write|id-token: write/)
  assert.match(deploy, /needs: site/)
  assert.match(deploy, /group: gh-pages\s+queue: max/)
  assert.match(deploy, /if: github\.event_name == 'push' && github\.ref == 'refs\/heads\/main'/)
  assert.match(deploy, /actions\/deploy-pages@/)
})
