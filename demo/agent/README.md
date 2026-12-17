# A scripted agent places an order

[Run the two-order walkthrough](../../docs/06-getting-started/01-quick-start.md#watch-an-agent-wait-for-you) from a fresh local demo stack. Use the **Agent** address printed by `make urls`. Stack 0 uses `http://localhost:5070`.

For Pizza, Bank, Marketplace and Insurance together, use the separate [OHPP World walkthrough](../world.md). Sign in to each company separately. The agent runs preset tasks only.

In the standard comparison, Pizza is the only service. By default the agent picks the first available pizza from the current menu, submits one synthetic order and follows it to completion. It uses no language model or paid service.

| Pizza account | What the agent sees | What to check |
| --- | --- | --- |
| Unlinked | Immediate confirmation | Find the order in Pizza. |
| Linked, awaiting an answer | Pending confirmation | The order stays pending while you review the request. |
| Linked, direct confirmation | Confirmed | Match the order ID in Pizza and find the decision in Portal. |
| Linked, cancelled or answered by a delegate or rule | Cancelled | Pizza requires a direct confirmation for this checkout. |

## Who can do what

The agent signs in to Pizza with its own local public OAuth client and uses the same synthetic Pizza account for both runs. Pizza permits that client to read the menu and link status, submit a standard order and poll its status. It keeps registration and disconnect controls in Pizza. The agent never needs a Resolver account.

Pizza verifies the Resolver’s signed response through the public Node SDK and applies its own policy. The choice to accept a browser answer belongs to Pizza. Neither OHPP nor the SDK contains an order workflow.

The agent stops polling after about five minutes or on error. Stopping or resetting the agent does not cancel an order. Check Pizza before starting another one.

## Local development

Run `make test-contracts` for the agent’s decision logic and `make test-file FILE=37-agent` for the browser comparison. The browser test uses the disposable database for the worktree. It automates the Portal answer, so it demonstrates the connection between applications without establishing human presence.
