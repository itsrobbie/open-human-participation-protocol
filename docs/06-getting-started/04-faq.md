# Frequently asked questions

## Do I need an AI agent to use OHPP?

No. A scheduling service can ask you to choose a date. A shop can ask you to select toppings. An agent is one reason a service might need a separate channel to ask you directly.

## Why would I want another app?

The aim is to let you use one compatible client across services. Once you link each service, requests arrive in the same place. Services decide when to ask. You can decide how to answer or leave a question unanswered. The service determines what happens at expiry.

## Does OHPP replace sign-in or multi-factor authentication?

You still sign in to the service. The service still decides what your account can do. OHPP carries a particular question and its response. A provider can ask you to authenticate again when you respond.

## Does a valid signature prove a person was present?

No. Start by asking which key signed what. A Resolver can sign an answer produced by a rule. A software client can sign an answer automatically. Even a verified device signature alone cannot tell you whether someone read or understood the question. [See the evidence checks](../04-specification/02-ceremonies.md#verification).

## Can a rule or another person respond?

The protocol distinguishes `direct`, `auto-approved` and `delegated`. Support depends on the provider. Check the [SDK compatibility notes](../04-specification/01-message-schemas.md#resolution-methods) before relying on rule-based responses. If an action requires the original person to participate, the Requester must reject an automated or delegated result. It must also decide what evidence it needs beyond the method label.

## Can I change providers or use a different phone app?

Check whether the client supports the provider's delivery and enrollment interface. The [local demonstration](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) changes one variable at a time and explicitly relinks each account. It does not migrate registrations automatically. You can also [delegate one choice across providers](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers) without changing your own registration. That requires support for the optional evidence profile at your provider and the original service.

## Can I try it without a phone?

Yes. Use [Protocol Lab](01-quick-start.md) in a browser or the [terminal simulator](https://github.com/ohpp-org/world/blob/main/demo/client-cli/README.md). Both are development tools. The [Flutter client](https://github.com/ohpp-org/platform/blob/main/client-app/README.md) also has a physical device path.

## What if the service is unavailable or the question expires?

A timeout supplies no answer. Check the original request's status before retrying a business action. When participation is required, keep the action on hold or close it without acting. A new question gets its own ID.

## Can I verify a response later?

Retain the original request, signed envelope, applicable policy and trusted verification keys subject to your retention policy. The live key set may change. [Offline verification](../04-specification/02-ceremonies.md#offline-verification) has different prerequisites from using the SDK against a live Resolver.

## Who can implement OHPP?

Anyone can read the [specification](../04-specification/README.md) and build a compatible implementation. See the protocol’s [license terms](../../LICENSE). Start with the [Requester](02-integrate-requester.md) or [Resolver](03-run-resolver.md) guide.
