# Who does what?

Consider an insurer asking a policyholder to choose the next step on a claim. Three roles share the work. One organisation may operate several roles, or independent organisations can implement them.

## Requester

The insurer owns the claim, customer account and decision policy. It publishes its app metadata and generates a challenge for the person linking the account. Once linked, it can send a question with labelled choices.

When the response arrives, the insurer checks the request ID, signatures, method, timing and answer against the original question. It decides whether to ask for more information and records the result once. Its own application handles retries, permissions and business rules.

## Resolver

The person's participation provider establishes the link with the insurer, authenticates requests, routes them and publishes signed results. It advertises its endpoints and verification keys. The provider can choose how to deliver a question to its clients. The reference implementation uses provider APIs for device registration, the inbox and signed submissions.

A Resolver can report that a person answered directly, a rule ran or a delegate answered. A Requester may accept only some methods. Recording the method and its required evidence is essential to distinguishing those outcomes.

## Attester

In the direct phone flow, the client presents the question and choices, collects the answer and signs a response with the enrolled key. For the insurer, it might display “Request more information”. For a shop, the same controls might display “Collect tomorrow”. The app needs the input type and options. It needs no claim or order model.

## Where implementations meet

| Connection | Shared agreement |
| --- | --- |
| Requester and Resolver | [Public registration and participation ceremonies](../04-specification/02-ceremonies.md) |
| Resolver and Attester | Provider-specific enrollment, delivery and submission mechanisms |
| Requester and its own systems | Local policy, account authorization, record keeping and business action |

To support a new customer, use the public messages. To support a new provider in a client, confirm transport compatibility. To change providers, expect to link accounts again.

[Follow the exchange](03-how-it-works.md) · [Compare the roles with email](04-analogies.md)
