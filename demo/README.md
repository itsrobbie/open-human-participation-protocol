# Try the OHPP examples

Run commands from the repository root. The [quick start](../docs/06-getting-started/01-quick-start.md) explains prerequisites, sample accounts, ports and shutdown.

For one scripted agent across four companies, follow [OHPP World](world.md) instead of starting the standard stack below.

```sh
make check
make dev
make urls
```

| Try this | What to observe |
| --- | --- |
| Portal → Protocol Lab | Send a typed request, respond in Pending and inspect the returned record. |
| [Scripted order agent](agent/README.md) | Place the same order before and after linking Pizza. See where Pizza waits for a direct answer. |
| [Pizza and Insurance](../docs/06-getting-started/01-quick-start.md#try-one-flutter-client-with-pizza-and-insurance) | Use the same Flutter client with two unrelated services. Only the requester knows how to complete the order or update the claim. |
| [Change providers and clients](interop/README.md) | Start the separate opt-in walkthrough for a single-choice request. Follow its own stack instructions. |
| [Terminal simulator](client-cli/README.md) | Register a development device and answer from a terminal. |

The [demo apps](mock-apps/) use synthetic data. Bank, Insurance, Pizza and Marketplace own their policies and outcomes. Their business rules are examples. The [protocol](../docs/04-specification/README.md) defines the exchange they share.
