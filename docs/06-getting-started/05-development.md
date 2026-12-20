# Working on the reference implementation

Start with the [local demo](01-quick-start.md). For host builds you can open the [development container](../../.devcontainer/devcontainer.json) in VS Code with Dev Containers. It supplies the Linux toolchain and uses the host Docker socket. On Windows use a Linux environment such as WSL2. Building the iOS app requires macOS and Xcode. When Swift package inputs change, CI runs the native tests on macOS without installing an app.

Use `make help` for common tasks and `make help-all` for the full list. The [CLI simulator](../../demo/client-cli/README.md) is a terminal alternative for development. The [observability guide](../../platform/observability/README.md) explains how to follow a request across services.

## Command reference

All common commands are in the `Makefile`. Run `make help` to see everything.

| Command | What it does |
|---------|-------------|
| `make dev` | Start the dev stack (local applications and shared backing services). It prints the front door URL |
| `make dev-analytics` | Start the dev stack plus the opt-in analytics profile (Umami + stubs) |
| `make urls` | Print every service URL (the front door at :8888 shows these too) |
| `make verify-analytics` | Emit an event and confirm it lands in Umami (reviewable live check) |
| `make ca-verify` | Verify the local CA issued leaf certs with correct SANs and a trusted root |
| `make flutter-verify-pinning` | Live check: the app accepts the real resolver cert, rejects a wrong one (fail-closed) |
| `make cli` | Run the interactive CLI attester simulator |
| `make cli-reset` | Forget the CLI simulator token and signing keys |
| `make verify` | Run affected host tests and list separate checks |
| `make verify-plan` | Preview selected suites as JSON |
| `make verify-json` | Run the same host checks with machine-readable results |
| `make test` | Run the complete Playwright browser gate (isolated stack, auto-teardown) |
| `make install-bank-ui` | Install the locked Bank component test dependencies |
| `make test-unit` | Run contracts, service-free .NET and Node checks, CLI, Portal and Bank form tests |
| `make test-unit-bank` | Check Bank policy with controlled inputs and clocks |
| `make test-unit-bank-offline` | Check the frozen synthetic evidence vectors |
| `make test-integration-bank` | Exercise database constraints and transaction recovery |
| `make test-bank-phone-tls` | Check the isolated Bank HTTP adapter with a synthetic mutual TLS client |
| `make test-lab-journey` | Exercise three isolated synthetic handoffs with a separate ledger observer |
| `make test-phone-host` | Check the Flutter, Swift and Resolver fixture handoff on macOS |
| `make test-ios-strict-native-host` | Exercise native review and enrollment logic on macOS |
| `make flutter-test-unit` | Run Flutter host tests, including golden comparisons |
| `make test-unit-node-sdk` | Run Node OHPP SDK unit + integration tests |
| `make test-unit-pizza` | Run Pizza app unit + integration tests |
| `make test-unit-marketplace` | Run Marketplace app unit + integration tests |
| `make test-integration` | Run all Resolver Docker integration classes in Release |
| `make test-unit-cli` | Run the CLI unit and infrastructure tests |
| `make test-unit-portal` | Run Portal Vitest and Testing Library tests |
| `make test-file FILE=26-portal-quality` | Run accessibility, session refresh, device registration, and pagination browser evidence |
| `make test-file FILE=27-portal-mobile` | Run the dedicated 375px Portal project |
| `make build` | Build Resolver, Bank, Insurance Claims, CLI, Portal, and Node apps |
| `make build-pizza` | Build the Pizza app (SDK + backend + frontend) |
| `make build-marketplace` | Build the Marketplace app (SDK + backend + frontend) |
| `make clean-cache` | Review this target before use. It removes Docker caches |

## Running tests

Start with `make verify`. It uses local Git history and the working tree.
Run `make verify-plan` to inspect the selection without launching tests.
A host pass covers only the listed results. See the [test ownership and
routing rules](../../tests/VALIDATION-FRAMEWORK.md) for separate gates, setup,
base selection and JSON output. The aggregate `make test-unit` and
`make validate` remain available.

Flutter uses the Linux reference at `goldens/name.png` by default. Keep a
`goldens/macos/name.png` reference only when native macOS rendering of the
same UI demonstrably exceeds the 0.9% tolerance. Native macOS uses that file
when present for both comparison and updates. A failed comparison is final.

After an intentional UI change, regenerate the Linux references with
`make ci-flutter-goldens`. For screens with a macOS variant, run
`make flutter-golden-update` on a Mac in a separate checkout of the same
revision. Copy back only the changed files under `goldens/macos/`.
Both commands update the full suite. Review each image and keep only
changes that match the intended design.

On a Mac with Flutter packages installed, `make test-phone-host` exercises
the linked widget, two Swift producers and one Resolver consumer. It passes
the exact synthetic bytes across the bridge and removes the private temporary
directory on exit. Run the regular host suites for their other cases.
No phone or simulator is used.

Use `make test-integration` for the Resolver tests that require PostgreSQL and
`make test` for browser interactions across the isolated stack. The strict
lab has separate targets for real database constraints and listener behavior.

`make test-lab-journey` uses the two cached image digests in
[the isolated runner](../../platform/resolver/tests/OHPP.Tests.LabComposition/journey.sh).
The runner never pulls an image. Each case has its own loopback network and
disposable ledger. A scripted participant approves, declines or withholds
the final proof. The ledger is read through a separate account. These results
cover orchestration only. They establish no handset or human-presence claims.

The strict lab is opt-in. Its connected HTTP exercise covers Offer, Open and
Read. The approval case checks Bank recovery after a database restart. The
decline and missing-proof cases require explicit closure to establish a final
zero debit. A missing reply alone leaves the result unknown.

The lab does not provide a complete strict Resolver. Cancel over strict HTTP,
Offer replay through that adapter after a database restart and recovery of a
lost producer staging reply remain outside the demonstrated path. The host
bridge uses synthetic evidence separately from the ledger. Run it locally on a
Mac to check the handoff. Actual passcode use, display, device identity and
human participation require separate qualification.
