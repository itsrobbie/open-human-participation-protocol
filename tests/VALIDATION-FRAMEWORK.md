# Validation framework (automated testing contract)

This is the version-controlled testing contract for contributors and CI.

## One owner per assertion

For every behavior, choose the fastest test that can show the actual failure.
Keep its variations there. A higher layer may exercise the same code only to
observe a different fact. Name that fact in the test. Before adding a case,
check the existing owner. Extend or replace it instead of adding another copy.
When moving coverage, show that the replacement catches the failure and passes
on the fix before removing the old assertion.

| Observation | Lowest suitable layer |
| --- | --- |
| Decisions, exact bytes, limits, timing, retry policy, state changes | Unit or property test with controlled inputs and clocks |
| Rendering, focus, semantics, tap routing and bridge mapping | Component or widget |
| Pixels for a distinct visual state | Golden within the widget suite |
| Actual SQL constraints, transaction races and restart durability | Database integration |
| Real listener binding and authenticated service handoff | Narrow transport integration |
| Cross-system delivery and independently observed final effect | One shared whole-case journey |
| Physical prompts, hardware behavior and witnessed accessibility | Separate device qualification |

A missed response is an unknown result until the authoritative observer can
reconcile it. Independent observations have their own inputs and acceptance
criteria. A repeated calculation from the implementation under test cannot
replace one of these observations.

Keep the default unit gate free of containers, network services and devices.
Use integration or E2E only when a lower layer cannot prove the connection in
question. Do not replay the business rule matrix through a service or browser.
Collect coverage during the same execution. Verification must leave golden
baselines unchanged. Only regenerate them for intentional, reviewed changes.

## Fast local verification

Use `make verify-plan` first on a new checkout. It reads Git without fetching.
The default baseline is the merge base with the local `origin/main` reference
(or local `main` when that reference is absent). Refresh stale references before
review. Override with a full commit or tree ID, for example
`VERIFY_BASE=$(git rev-parse HEAD) make verify` for working changes alone.
The comparison includes staged, unstaged and nonignored untracked files.
Renames include both paths. A bad baseline is an error. Unknown and shared
build inputs select the full host set.

Provision the toolchains in the development guide. Install locked dependencies
with `npm ci --prefix <directory>` in the selected Node projects, including
`sdks/node` for its consumers. Use `make install-bank-ui` for the Bank form.
The full host selection needs .NET, Node, Flutter and macOS Swift tools.
The selector never starts the application stack, a simulator or a phone.

| Command | Output |
| --- | --- |
| `make verify-plan` | JSON with the ordered union of suites, fast targets, deferred targets, changed file count and fallback reasons |
| `make verify` | Concise results for the fast targets with timings and separate gates |
| `make verify-json` | Same run with one JSON object on stdout, including each target, actual Make goals, counts and elapsed milliseconds |

A clean tree reports `clean`. Changes with only separate checks report
`deferred`. A `passed` result covers executed host tests only. Inspect
`deferred` before deciding whether a change is verified. For example, E2E
spec changes alone require `make test`. Missing results, skips or command
failures stop execution with a nonzero exit. Inspect `remaining` and rerun
the failing goal directly for its complete log. No host result qualifies
hardware or grants release approval.

## Maintaining the selection

[The selector](../scripts/verify.mjs) maps paths to Make targets. Put narrow
fixture and test ownership before broader source directories. Include every
consumer of shared inputs, including linked test files. Keep a single owner
per assertion and deduplicate the union of all changed paths. The Node SDK
suite collects coverage once and evaluates the existing floors. The Node
apps share a single SDK build during verification.

When adding a project, a dependency or a test suite, update the selector,
Make target and applicable workflow together. Add a positive route and a
nearby exclusion in [the selection tests](contracts/verify.test.mjs). Run
`make test-contracts`. The [workflow checks](contracts/ci-layout.test.mjs) protect the job names, commands and dependencies.

## Hosted checks

For every pull request and push to `main`, the contracts job runs the routing
tests and reports the [selected jobs](../scripts/ci-plan.mjs). Pull requests
compare the tested merge with its base parent. A push compares the previous
tip with the new tip. A move contributes both paths. An unverified comparison
or an input with unknown impact selects the full set.

A skipped job means the change has no input for that job. Only the selected
jobs start runners. Check the route in the contracts log when a job appears
unexpectedly. Keep required check names stable so a documentation change can
finish without waiting for a mobile build.

| Example change | Work beyond the contracts job |
| --- | --- |
| Client README or ordinary documentation | None |
| Requester guide with the tested HTTP body | .NET host |
| Signed device JSON example | .NET host and Node SDK coverage |
| Flutter widget | Flutter analysis, tests and goldens |
| Swift package | Native tests on macOS |
| Portal component test | Portal tests |
| Node SDK source | Node SDK coverage and Playwright |

Combine the rows for mixed changes. Keep fixtures with all their consumers.
When adding a dependency, update the [routing cases](contracts/ci-plan.test.mjs)
and the selector together. Selected strict lanes must pass. A skipped lane
cannot stand in for a selected one.

This repo's whole value is a cross-system handoff (requester -> Resolver ->
attester -> back to requester, with a cryptographic audit trail). Tests that
prove this must be DETERMINISTIC and cheap to add for every new app and request
type. Flaky, bespoke, one-off tests are a defect, not a style choice.

These contracts are BLOCKING for any new or changed UI, test, or requester app.

## The two things that cause flaky UI tests (never do either)

1. AMBIGUITY - locating a control by visible text, widget type, or render order
   (`find.byType(X).first`, `getByText(...)`, nth-child CSS). In a multi-step flow
   a prior step's tree lingers and the wrong element matches.
2. TIMING RACES - a fixed sleep, or acting before an async event (SSE push, modal
   teardown, navigation) has settled.

Everything below removes these structurally.

## Contracts (P1-P8) - all BLOCKING

- **P1 Addressability.** EVERY interactive element on EVERY surface carries a
  stable, scheme-based identifier - never text or render order.
  - Flutter: `Key('ohpp.<area>.<element>.<id>')`
  - Web (React + vanilla): `data-testid="ohpp.<area>.<element>.<id>"`
  - `<area>` = screen/feature (pending, detail, bank, pizza, portal...);
    `<element>` = role (card, option, submit, field, tab...); `<id>` = the stable
    domain id where one exists (requestId, option value), else a stable slug.
  - Pre-existing surfaces that already carry STABLE, scheme-based `data-testid`s
    under a different (bare) naming (e.g. Bank/Insurance `login-submit`,
    `confirm-transfer`) are ACCEPTED as compliant - they satisfy the intent
    (stable, not text/order). Do NOT churn them to the `ohpp.*` prefix. New
    elements and new surfaces use the `ohpp.<area>.<element>.<id>` scheme.
- **P2 Determinism.** Tests NEVER sleep a fixed duration. They wait-until a keyed
  element exists / a condition holds, via the shared helper (`waitForTestId` web,
  `pumpUntilKey` Flutter), with a bounded timeout and a descriptive failure.
- **P3 One driver per role.** The mechanics of a role (answer a participation
  step, log in, initiate an action) live in ONE reusable driver / page object, not
  inline in each test. Tests express intent; drivers do taps/sheets/polls.
- **P4 Pluggable attester, one scenario.** The cross-system flow is the
  `WholeCaseScenario` fixture: logged-in requester -> initiate action -> expect
  participation request(s) -> drive SOME attester -> assert requester done-state ->
  assert audit. The attester (portal web OR Flutter app OR CLI) is swappable
  WITHOUT rewriting the scenario.
- **P5 Audit by construction.** A whole-case test ALWAYS asserts the
  `/api/history/{id}` proof record (attestationPayload, resolvingDeviceId,
  resolvedAt). It cannot pass without proving the trail.
- **P6 Isolation.** Every run starts from known state (tenant `test-stack-*` + DB
  reset). No test assumes data from a prior run.
- **P7 Test seams for the untestable.** Anything the harness genuinely cannot drive
  (native OS pickers, Secure Enclave, real push) gets an explicit build-time test
  seam with a keyed in-app equivalent, OR is `skip(reason)` - NEVER a silent
  vacuous pass. A `return;` in a test body with no prior assertion is banned.
- **P8 The pyramid holds.** unit -> component/widget -> integration (one service +
  real deps) -> whole-case (cross-system). Push each assertion to the lowest layer
  that can hold it. Whole-case tests prove the SEAMS, not logic covered below.

## Rules for new work (enforced)

1. A new interactive element ships with its Key/data-testid in the same change. CI
   lints this; a missing identifier fails the build.
2. Add a `WholeCaseScenario` with the P5 audit assertion only for a new
   cross-system connection. Reuse the existing journey for request types
   sharing that connection. Cover differences at the lowest capable layer.
3. No raw selector / `find.byType().first` / `getByText` as test LOGIC. Use page
   objects (web) or keyed finders + the driver (Flutter). Seeding/assertion via
   backend APIs is allowed in Dart integration tests (as the Bank test does), never
   as Playwright test logic.
4. No silent vacuous pass. If a precondition is unavailable, `skip(reason)` or
   assert - never an unassert-ing early return.
5. One way to express a whole-case flow. Do not add a bespoke parallel version
   beside the fixture; extend the fixture.

## Reference implementation
The Bank whole-case is the canonical example both sides ride:
- Web attester: `tests/e2e/tests/15-full-flow-transfer-with-ohpp.spec.ts`
- App attester: `platform/client-app/integration_test/bank_approval_flow_test.dart`
Shared fixtures live under `tests/e2e/pages/` + `tests/e2e/fixtures/` (web) and
`platform/client-app/integration_test/support/` (Flutter).

## How to cover a new cross-system connection
1. Add `data-testid`/`Key` to the app's action-initiation control + result view.
2. Add a page object (web) or reuse `OhppAttester` (app) for the attester steps.
3. Instantiate `WholeCaseScenario` with: requester driver, attester driver, the
   action, the expected done-state.
4. The fixture asserts the audit record automatically (P5).
5. Run serially; it is deterministic by construction.
