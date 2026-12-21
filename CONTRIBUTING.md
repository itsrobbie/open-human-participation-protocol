# Contributing to the OHPP protocol

External contributions to this repository are currently closed. You can still ask questions and explore ideas in [OHPP Discussions](https://github.com/orgs/ohpp-org/discussions). See the [organisation guide](https://github.com/ohpp-org/.github/blob/main/CONTRIBUTING.md) for other repositories.

For suspected vulnerabilities, use **Security → Report a vulnerability** where available. Follow the [security policy](https://github.com/ohpp-org/.github/blob/main/SECURITY.md) and keep details private. For ordinary bugs, use Issues where enabled or ask in Discussions.

## Where to start

- **Unclear wording** — Link the [specification](docs/04-specification/README.md) section and give two plausible readings. Suggest wording that preserves the existing behaviour.
- **Different results** — Share a minimal synthetic exchange, the versions involved and the expected and observed results. Omit real captures, credentials and personal data.
- **New behaviour** — Check the [existing proposals](docs/04-specification/05-proposals.md) and [roadmap](docs/roadmap.md). Continue a related discussion or use the outline below. The [draft governance process](GOVERNANCE.md) describes how an idea could progress.

## Proposal template

Copy these prompts into a discussion. Mark unknowns explicitly.

1. **Problem.** Who encounters it? Give an exchange that fails today.
2. **Change.** Which section, role and message would change? Show a synthetic example and the simplest alternative.
3. **Interoperability.** Can the same client serve an unrelated Requester? What changes with a different Resolver? Keep business decisions with the Requester and client transport with the provider.
4. **Compatibility.** Suggest a version using the [versioning rules](docs/04-specification/04-versioning.md). Describe both an older Requester with a newer Resolver and the reverse.
5. **Evidence.** What could each party verify? What could it learn or misrepresent? Identify any new trust assumptions.
6. **Checks.** Name an implementation path, a case that should pass and one that should fail. Link any results and list untested combinations.

## Check a candidate change locally

For wording changes, preview the Markdown and follow the affected links. For message changes, compare the [schema and examples](docs/04-specification/README.md) with the proposed text.

Run `make conformance` from the repository root with Git, GNU Make, Python 3.12, Node.js 24 with npm and the .NET 8 SDK for the existing comparison. Run `make verify` to include local Markdown links and the website build and tests. See [development setup](docs/06-getting-started/05-development.md) for local checkout options. For your own implementation, follow [Check your own output](docs/04-specification/06-conformance.md#check-your-own-output). Report the revision, profile and cases exercised against the [compatibility matrix](docs/04-specification/06-conformance.md#compatibility-matrix). Read [what a pass means](docs/04-specification/06-conformance.md#what-a-pass-means) before describing support.
