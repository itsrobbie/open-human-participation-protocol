# Working on OHPP

The [protocol repository](https://github.com/ohpp-org/protocol/) contains the [specification](../04-specification/README.md), examples, conformance checks and [website source](../../site/README.md).

## Switching from the all-in-one repository

Leave your old working trees and personal overrides untouched. In a new, empty directory outside those trees, clone only the repositories you need as siblings. Do not pull old changes into the new `main` branches or copy secrets into fresh clones.

| Old folders | Checkout |
| --- | --- |
| `docs/`, `conformance/`, `site/` | [protocol](https://github.com/ohpp-org/protocol) |
| `platform/resolver/`, `platform/portal/`, `platform/client-app/` | [platform](https://github.com/ohpp-org/platform) under `resolver/`, `portal/`, `client-app/` |
| `sdks/dotnet/` | [sdk-dotnet](https://github.com/ohpp-org/sdk-dotnet) |
| `sdks/node/` | [sdk-node](https://github.com/ohpp-org/sdk-node) |
| `demo/`, `platform/landing/`, `platform/world-database/` | [world](https://github.com/ohpp-org/world) for demo companies and browser scenarios |

Follow each implementation’s README for checks. For the [local demo](01-quick-start.md), use World’s assembled workspace.

For protocol checks alone, start with one clone.

```sh
git clone https://github.com/ohpp-org/protocol
```

## Running tests

Install Git, GNU Make, Python 3.12, Node.js 24 with npm and the .NET 8 SDK. From the protocol root, run `make verify` for local Markdown links, conformance and website checks.

By default, conformance fetches the commits pinned in `tools/conformance.py` from GitHub into a temporary directory. If `sdk-node`, `sdk-dotnet` and `world` are Git checkouts alongside `protocol`, use their parent directory instead.

```sh
OHPP_REPOS="$(dirname "$PWD")" make verify
```

Each checkout must contain its pinned commit. Local edits in those repositories are ignored. npm and NuGet may still need network access.

For conformance alone, run `make conformance` to compare the two SDKs against signed replies. To check a capture, use `make conformance BUNDLE=/absolute/path/to/replies.json`. See [conformance](../04-specification/06-conformance.md) for prerequisites and limits.

## Synthetic lab

The [isolated runner](https://github.com/ohpp-org/platform/blob/main/resolver/tests/OHPP.Tests.LabComposition/journey.sh) uses cached images.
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
bridge uses synthetic evidence separately from the ledger. Actual passcode use, display, device identity and
human participation require separate qualification.
