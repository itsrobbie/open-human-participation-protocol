# Open Human Participation Protocol

**A service can ask a person a question, even when an agent is doing the work.**

An assistant can put together a pizza order. The shop still wants you to pick the toppings. Later, your insurer wants to know what to do with a claim. With the Open Human Participation Protocol (OHPP), you can answer both in the same compatible app. You can answer yourself or use automatic answers and delegation where your provider supports them. Each service receives a signed record of the answer and the method your provider reports.

[Website](https://ohpp-org.github.io/protocol/) · [Roadmap](docs/roadmap.md) · [Try a request](docs/06-getting-started/01-quick-start.md) · [Read the specification](docs/04-specification/README.md) · [Browse all documentation](docs/README.md)

## How the answer gets back

1. A **Requester** asks a typed question. It supplies the wording and possible answers.
2. Your **Resolver** is the participation service you choose. It routes the question to a compatible client.
3. The **Attester** collects your response. In the phone example the app signs it with an enrolled key.
4. The Resolver returns signed evidence. The Requester checks the evidence against the outstanding request and decides what to do.

The question might ask for a date, a number or several choices. Only the shop knows how to place an order. Only the insurer knows how to update a claim. Neither business needs its own screen in the participation app.

## Try a request

Follow the [browser quick start](docs/06-getting-started/01-quick-start.md) to inspect a signed result in Protocol Lab. [OHPP World](https://github.com/ohpp-org/world/blob/main/README.md#run-it-locally) assembles the demo applications and reference platform in a separate workspace. Use synthetic data only.

## What works today

The repository contains a **1.0 protocol specification under development**, examples, conformance checks and the [website source](site/README.md). The [reference platform](https://github.com/ohpp-org/platform/blob/main/README.md) implements the Resolver and participation clients. The version on a message identifies its format. It says nothing about a deployment's readiness.

| Question | What the reference system demonstrates |
| --- | --- |
| Can one app serve unrelated organisations? | [Pizza and Insurance](docs/06-getting-started/01-quick-start.md#try-one-flutter-client-with-pizza-and-insurance) used one iPhone enrollment for seven order steps and a claim decision. All eight signed responses verified against the same enrolled key. |
| Can a service stop an agent and ask me? | In the [order demo](docs/06-getting-started/01-quick-start.md#watch-an-agent-wait-for-you), Pizza lets a scripted agent order, then requires a direct reply once you link OHPP. |
| Can I change provider or client? | The [local interoperability demo](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) changes one at a time, with explicit relinking. It uses two provider implementations, two clients and a single-choice question. |
| Can someone on another provider answer for me? | [Delegate across providers](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers) passes one choice to an account on a second Resolver. The Node.js Requester checks both signatures and records a delegated answer. |
| What did the phone sign? | The [signed example](docs/04-specification/examples/device-attestation.json) illustrates the device evidence for a direct reply using synthetic keys. |

Use Portal’s [participation choices](docs/06-getting-started/01-quick-start.md#try-participation-choices-with-marketplace) to save an answer for future matching requests, require your enrolled device or assign an eligible request to another user on the same Resolver. Both SDKs let a Requester verify the [reported resolution method](docs/04-specification/01-message-schemas.md#resolution-methods) and require a direct reply for a specific request. A Requester can also require evidence from an enrolled device.

The open interface connects Requesters to Resolvers. Each provider chooses how to communicate with its clients. Delegation across two providers is optional. Moving an account still requires an explicit link to the new provider.

A valid signature tells you which key signed which bytes. On the iPhone, the participant also reported seeing Face ID prompts and both services in History. The signature alone cannot establish identity, attention, understanding or the exact screen shown. [What the evidence means](docs/03-the-protocol/03-how-it-works.md)

## Build with OHPP

Coming from the all-in-one repository? [Find your old folders and choose a fresh checkout](docs/06-getting-started/05-development.md#switching-from-the-all-in-one-repository).

Run `make conformance` with Git, GNU Make, Python 3.12, Node.js 24 with npm and the .NET 8 SDK to compare signed replies locally. You can also [check a capture from your own Resolver](docs/04-specification/06-conformance.md#check-your-own-output) without running the reference stack.

| I want to… | Start here |
| --- | --- |
| Understand why a service would ask directly | [The participation problem](docs/01-the-problem/01-human-participation-problem.md) |
| Implement the protocol independently | [Specification and example data](docs/04-specification/README.md) |
| Test an independent implementation | [Compatibility matrix and test cases](docs/04-specification/06-conformance.md) · [JSON Schema](docs/04-specification/schemas/ohpp-1.0.schema.json) |
| Add requests to an application | [Requester guide](docs/06-getting-started/02-integrate-requester.md) · [.NET](https://github.com/ohpp-org/sdk-dotnet/blob/main/README.md) · [Node.js](https://github.com/ohpp-org/sdk-node/blob/main/README.md) |
| Run a participation service | [Resolver guide](docs/06-getting-started/03-run-resolver.md) · [Reference Resolver](https://github.com/ohpp-org/platform/blob/main/resolver/README.md) |
| Build a compatible client | [Role boundaries](docs/03-the-protocol/02-roles.md) · [Flutter client](https://github.com/ohpp-org/platform/blob/main/client-app/README.md) |
| Work on this repository | [Development and tests](docs/06-getting-started/05-development.md) · [Demo applications](https://github.com/ohpp-org/world/blob/main/demo/README.md) |

## License and contributions

[Apache License 2.0](LICENSE). This repository is currently closed to external contributions.

Ask a question in [OHPP Discussions](https://github.com/orgs/ohpp-org/discussions) or [prepare a protocol proposal](CONTRIBUTING.md). See the [draft governance process](GOVERNANCE.md) and [protocol change history](CHANGELOG.md). Report suspected vulnerabilities privately under the [security policy](https://github.com/ohpp-org/.github/blob/main/SECURITY.md).
