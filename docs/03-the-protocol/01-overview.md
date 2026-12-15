# How OHPP works

A service asks you to choose a delivery day. Your participation app shows the choices alongside requests from other services. You choose Friday. The service checks a signed response and books the slot if it is still available.

The Open Human Participation Protocol (OHPP) defines how the service asks and what it receives back. The delivery company still owns the booking. The same exchange can collect a short answer, a date or a choice among several options.

## Follow a request

```text
Delivery service          Participation service           Your app
   Requester                     Resolver                  Attester
       |                            |                          |
       |--- available days -------->|--- show the question --->|
       |                            |                          |  You choose
       |                            |<-- signed response ------|  Friday
       |--- check status ---------->|                          |
       |<-- signed result ----------|                          |
       |                            |                          |
       |  Verify the result and check that Friday is still available.
```

This is the direct device path. The Requester and Resolver use the public OHPP interface. The Resolver and Attester use a provider-specific interface. A provider can support several clients, and a client can support several providers. A given pair needs a compatible way to communicate.

## Two exchanges

**Registration** links an account at the service to an account at the chosen provider. The Requester creates a short-lived challenge. You send it to your provider through your client. The Resolver discovers the Requester's callback from the Requester's own domain and returns registration details there. Repeat this for each unrelated service.

**Participation** starts when the Requester sends a typed question through that link. It follows the request by ID and checks the returned evidence. If the service requires a direct response, a rule or delegate cannot satisfy that policy. A missing answer gives the service no decision to act on.

## What a reader can check

A signed response records the request ID, decision and reported resolution method. Additional device evidence can establish that an enrolled key signed the response. A person could also be using a shared device, or software could control a signing key. Each service needs a policy for the evidence it will accept.

[Compare the roles](02-roles.md) · [Walk through the messages](03-how-it-works.md) · [Read the specification](../04-specification/README.md)
