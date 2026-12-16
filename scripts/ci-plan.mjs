import { execFileSync } from 'node:child_process'
import { appendFileSync } from 'node:fs'
import { pathToFileURL } from 'node:url'
import { isDeepStrictEqual } from 'node:util'
import { siteInput } from '../site/inputs.mjs'
import { independenceInput, plan } from './verify.mjs'

const jobFlags = new Map([
  ['contracts', null], ['coverage-floors', 'coverage'], ['e2e', 'e2e'], ['dotnet', 'dotnet'],
  ['bank-ui', 'bank_ui'], ['portal', 'portal'], ['native', 'native'], ['flutter', 'flutter'],
  ['strict', 'strict'], ['site', 'site'], ['pages-deploy', 'site'], ['conformance', 'conformance'],
  ['independence', 'independence'],
])
const flags = [...new Set(jobFlags.values())].filter(Boolean)
const independentlyRoutedAdditions = new Set(['site', 'pages-deploy', 'conformance', 'independence'])
const workflowPath = /^\.github\/workflows\/[^/]+\.ya?ml$/
const laneSuites = {
  host: ['test-unit-sdk', 'test-unit-lab', 'test-unit-bank', 'test-unit-bank-offline', 'test-unit-resolver'],
  storage: ['test-integration-bank', 'test-integration-bank-lab-fence', 'test-lab-composition'],
  transport: ['test-bank-phone-tls', 'test-lab-strict-tls', 'test-lab-journey'],
}
const dotnetLanes = Object.keys(laneSuites)
const appendix = 'demo/mock-apps/dotnet/bank/tests/Bank.Tests.OfflineStrict/FrozenAppendix.json'
const stackScripts = new Set([
  'scripts/stack-alloc.sh', 'scripts/stack-derive.sh', 'scripts/gen-keycloak-redirects.py',
])
const stackPaths = /^(?:platform\/(?:landing|ca|world-database|observability|resolver\/keycloak)\/|docker-compose\.(?:apps|backing|substitution)\.yml$)/
const fallback = reason => ({
  jobs: Object.fromEntries(flags.map(name => [name, true])),
  dotnetLanes,
  reason,
})

// The local verifier owns application inputs. These exceptions describe CI-only
// dependencies and checks that have no matching standalone local suite.
export function selectJobs(paths, changedWorkloads, webStackChanged = false) {
  if (paths.some(file => workflowPath.test(file)) && !changedWorkloads)
    return fallback('workflows were not compared')
  const jobs = Object.fromEntries(flags.map(name => [name, false]))
  jobs.e2e = webStackChanged
  const lanes = new Set()
  for (const id of changedWorkloads ?? []) {
    if (!jobFlags.has(id)) return fallback('unknown changed workflow job')
    const flag = jobFlags.get(id)
    if (flag) jobs[flag] = true
    if (id === 'dotnet') for (const lane of dotnetLanes) lanes.add(lane)
  }
  for (const file of paths) {
    jobs.site ||= siteInput(file)
    if ((/\.md$/i.test(file) && !file.startsWith('docs/') && !file.startsWith('conformance/')) || file.startsWith('.github/workflows/') ||
        ['scripts/verify.mjs', 'scripts/ci-plan.mjs'].includes(file)) continue
    jobs.independence ||= independenceInput(file)
    if (file === 'scripts/check-coverage-floors.mjs') {
      jobs.coverage = true
      continue
    }
    if (stackScripts.has(file) || stackPaths.test(file)) {
      jobs.e2e = true
      continue
    }
    if (file === '.devcontainer/Dockerfile') {
      jobs.flutter = true
      continue
    }
    const selection = plan([file])
    if (selection.fallback) return fallback('shared or unknown changed input')
    const suites = new Set(selection.suites)
    jobs.coverage ||= suites.has('test-unit-node-sdk')
    jobs.conformance ||= suites.has('conformance')
    jobs.e2e ||= suites.has('test') || suites.has('test-integration') ||
      file === 'demo/interop/alternate/alternate.mjs'
    for (const lane of dotnetLanes)
      if (laneSuites[lane].some(name => suites.has(name))) lanes.add(lane)
    jobs.bank_ui ||= suites.has('test-unit-bank-ui')
    jobs.portal ||= suites.has('test-unit-portal')
    jobs.native ||= file === appendix ||
      (file.startsWith('platform/client-app/ios/') && suites.has('test-ios-strict-native-host'))
    jobs.flutter ||= suites.has('flutter-test-unit') || suites.has('flutter-test-e2e')
  }
  jobs.dotnet = lanes.size > 0
  return { jobs, dotnetLanes: dotnetLanes.filter(lane => lanes.has(lane)), reason: null }
}

const sha = /^[a-f0-9]{40}$/
const git = (...args) => execFileSync('git', args, {
  encoding: 'utf8', maxBuffer: 32 * 1024 * 1024, timeout: 30_000,
  stdio: ['ignore', 'pipe', 'pipe'],
})

// Use the runner's safe YAML reader only when a workflow changed. An
// unavailable reader or an unsupported definition causes full selection.
function parseYAML(sources) {
  return JSON.parse(execFileSync('ruby', ['-ryaml', '-rjson', '-e',
    'puts JSON.generate(JSON.parse(STDIN.read).map { |source| YAML.safe_load(source) })',
  ], { input: JSON.stringify(sources), encoding: 'utf8', timeout: 30_000, maxBuffer: 32 * 1024 * 1024 }))
}

function workflowJobs(revision, runGit, parseWorkflows) {
  const paths = runGit('ls-tree', '-rz', '--name-only', revision, '--', '.github/workflows/')
    .split('\0').filter(path => workflowPath.test(path))
  const definitions = parseWorkflows(paths.map(path => runGit('show', `${revision}:${path}`)))
  const jobs = new Map()
  for (const definition of definitions) {
    // YAML 1.1 readers may emit the workflow 'on' key as boolean true.
    const shared = Object.fromEntries(Object.entries(definition).filter(([key]) =>
      !['name', 'run-name', 'on', 'true', 'concurrency', 'jobs'].includes(key)))
    if (!definition.jobs || Array.isArray(definition.jobs) || typeof definition.jobs !== 'object')
      throw Error('unknown workflow job layout')
    for (const [id, job] of Object.entries(definition.jobs)) {
      if (jobs.has(id) || !job || Array.isArray(job) || typeof job !== 'object')
        throw Error('ambiguous workflow job')
      const { needs, if: condition, ...workload } = job
      jobs.set(id, { shared, workload })
    }
  }
  return jobs
}

// A Makefile normally affects every runner. Ignore only literal Compose
// service lists, local address output, the goal-specific World include and demo test globs
// when comparing the rest of the recipes. Contracts always run first.
function outsideWebStack(source) {
  return source
    .replace('ifneq ($(filter world world-cli world-owner world-stop help-all,$(MAKECMDGOALS)),)\ninclude scripts/world.mk\nendif\n\n', '')
    .replace(/^((?:TEST_)?APP_SERVICES =)(?: [a-z][a-z0-9-]*)+$/gm, '$1')
    .replace(/^\t@echo " +[A-Za-z ]+: +http:\/\/localhost:\$\(OHPP_PORT_[A-Z_]+\)"\n/gm, '')
    .replace(/^(\tnode --test --test-reporter=\$\(CONTRACT_REPORTER\) tests\/contracts\/\*\.test\.mjs)(?: demo\/[a-z/-]+\/\*\.test\.m?js)+$/gm, '$1')
}

export function planEvent(env, runGit = git, parseWorkflows = parseYAML) {
  let baseline
  let checkout
  let diff
  try {
    checkout = runGit('rev-parse', 'HEAD').trim()
    if (!sha.test(checkout) || checkout !== env.GITHUB_SHA) return fallback('checkout does not match event')
    if (env.GITHUB_EVENT_NAME === 'pull_request') {
      baseline = env.PR_BASE
      if (!sha.test(baseline) || !sha.test(env.PR_HEAD) ||
          runGit('show', '-s', '--format=%P', checkout).trim() !== `${baseline} ${env.PR_HEAD}`) {
        return fallback('checkout does not match PR merge parents')
      }
    } else if (env.GITHUB_EVENT_NAME === 'push' && env.GITHUB_REF === 'refs/heads/main') {
      baseline = env.PUSH_BEFORE
      if (!sha.test(baseline) || /^0+$/.test(baseline) || checkout !== env.PUSH_AFTER)
        return fallback('unverified push range')
      runGit('merge-base', '--is-ancestor', baseline, checkout)
    } else return fallback('unsupported event')
    // Disable rename detection so both sides contribute to the selection.
    diff = runGit('diff', '--no-ext-diff', '--no-renames', '--name-only', '-z', baseline, checkout, '--')
  } catch {
    return fallback('event history or comparison unavailable')
  }
  if (diff && (!diff.endsWith('\0') || diff.startsWith('\0') || diff.includes('\0\0')))
    return fallback('invalid changed-path output')
  if (!diff) return fallback('empty event comparison')
  const paths = diff.slice(0, -1).split('\0')
  const makefile = paths.indexOf('Makefile')
  let webStackChanged = false
  if (makefile >= 0) {
    try {
      const before = runGit('show', `${baseline}:Makefile`)
      const after = runGit('show', `${checkout}:Makefile`)
      if (before !== after && outsideWebStack(before) === outsideWebStack(after)) {
        paths.splice(makefile, 1)
        webStackChanged = true
      }
    } catch {
      return fallback('Makefile comparison unavailable')
    }
  }
  if (!paths.some(file => workflowPath.test(file))) return selectJobs(paths, undefined, webStackChanged)
  try {
    const before = workflowJobs(baseline, runGit, parseWorkflows)
    const after = workflowJobs(checkout, runGit, parseWorkflows)
    // These jobs can be added without changing other runners. Removals fail wide.
    if ([...after.keys()].some(id => !before.has(id) && !independentlyRoutedAdditions.has(id)) ||
        [...before.keys()].some(id => !after.has(id)))
      return fallback('workflow job IDs changed')
    const changed = [...after.keys()].filter(id => !isDeepStrictEqual(before.get(id), after.get(id)))
    return selectJobs(paths, changed, webStackChanged)
  } catch {
    return fallback('workflow comparison unavailable')
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const result = planEvent(process.env)
  console.log(JSON.stringify(result))
  const outputs = { ...result.jobs, dotnet_lanes: JSON.stringify(result.dotnetLanes) }
  appendFileSync(process.env.GITHUB_OUTPUT,
    Object.entries(outputs).map(([name, value]) => `${name}=${value}\n`).join(''))
}
