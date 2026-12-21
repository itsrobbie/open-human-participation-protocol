# OHPP documentation

The Open Human Participation Protocol lets a service ask someone for input through a compatible app and check the signed response. Start with a question you want answered.

| I want to understand… | Read |
| --- | --- |
| Why a signed-in account can leave a decision unanswered | [The problem](01-the-problem/01-human-participation-problem.md) · [Identity](01-the-problem/02-identity-is-not-participation.md) · [Examples](01-the-problem/03-the-participation-gap.md) · [Who benefits](01-the-problem/04-why-this-matters.md) |
| What counts as participation | [Intent](02-concepts/01-participation-vs-intent.md) · [Software agents](02-concepts/02-the-agentic-world.md) · [Thought experiments](02-concepts/03-thought-experiments.md) · [Design principles](02-concepts/04-design-principles.md) |
| How a question reaches me | [Overview](03-the-protocol/01-overview.md) · [Roles](03-the-protocol/02-roles.md) · [Worked example](03-the-protocol/03-how-it-works.md) · [Analogies](03-the-protocol/04-analogies.md) |
| What independent implementations must agree on | [Specification](04-specification/README.md) · [Messages](04-specification/01-message-schemas.md) · [Ceremonies](04-specification/02-ceremonies.md) · [Security](04-specification/03-security.md) · [Versioning](04-specification/04-versioning.md) |
| Check an implementation | [Run the suite and compare results](04-specification/06-conformance.md) · [JSON Schema](04-specification/schemas/ohpp-1.0.schema.json) |
| Where it might be useful | [Finance](05-use-cases/01-financial-services.md) · [Commerce](05-use-cases/02-ecommerce.md) · [Healthcare](05-use-cases/03-healthcare.md) · [Enterprise](05-use-cases/04-enterprise.md) · [Home](05-use-cases/05-smart-home.md) |
| How to try or build it | [Quick start](06-getting-started/01-quick-start.md) · [Requester](06-getting-started/02-integrate-requester.md) · [Resolver](06-getting-started/03-run-resolver.md) · [FAQ](06-getting-started/04-faq.md) · [Development](06-getting-started/05-development.md) |

See the [roadmap](roadmap.md) for demonstrated milestones and open questions.

## Which document decides?

Use the [specification index](04-specification/README.md) for the baseline exchange. Use [proposals](04-specification/05-proposals.md) to see what may change. Illustrations explain an idea. Each implementation’s code and tests describe what its own revision implements.

For a reproducible comparison, cite the Git revision of each repository along with the protocol version. Start with the [signed example](04-specification/examples/device-attestation.json), then compare the [Node.js](https://github.com/ohpp-org/sdk-node/blob/main/README.md) and [.NET](https://github.com/ohpp-org/sdk-dotnet/blob/main/README.md) clients. If the code and specification disagree, record the exact message, section and revision before relying on the behaviour.

[Repository home](../README.md)
