# OHPP roadmap

Our goal is for anyone to choose a participation app and use it across services, even when an AI agent does most of the work. Here’s what you can try, what we’ve demonstrated and what we still need to prove.

## An open way to ask for a decision

**Available to try**

Read the [open specification](04-specification/README.md) or [run the reference system](06-getting-started/01-quick-start.md). A service can ask a question and check a signed response. The 1.0 specification is still in development. A message version says which format a system uses.

## One app across unrelated services

**Demonstrated on an iPhone**

One person used a single app and one enrolled key for seven steps of a pizza order and one insurance decision. The services verified all eight signed replies. The participant reported seeing both services in the app’s history. [Read the results](../README.md#what-works-today).

## A choice of providers and clients

**Demonstrated locally**

We changed the provider while keeping the client, then changed the client while keeping the provider. The [interoperability demo](../demo/interop/README.md) uses one insurance question, two providers and two compatible clients. Each change requires an explicit link. The Flutter step runs on a computer. We still need to show that people can move freely between independent providers.

## An agent that waits for a decision

**Demonstrated locally**

[Run the same order twice](06-getting-started/01-quick-start.md#watch-an-agent-wait-for-you). A scripted agent can finish on its own before you link your account. Once linked, Pizza waits for a verified direct reply. The local browser test uses synthetic accounts and automates the answer in Portal.

## Knowing how a question was answered

**Implemented and tested in components**

The reference Resolver can report a direct reply, apply a saved rule or pass a single choice to another person on the same provider. Both SDKs check the [signed method and its evidence](04-specification/01-message-schemas.md#resolution-methods). In a local check, both SDKs accepted signed examples of rule and delegate replies and rejected them when a direct reply was required. We still need to demonstrate those two methods across the full stack. Delegation between independent providers is also ahead.

## Stronger evidence for decisions that need it

**Experimental**

A service should be able to say what evidence it needs before asking a question. If it needs a person to confirm exact terms, it must be able to stop when that evidence is missing. The [first .NET components](04-specification/05-proposals.md#current-net-state) explore this policy locally. A shared way to request and verify stronger evidence across systems is still [a proposal](04-specification/05-proposals.md#evidence-requirements-and-strict-transport-future-work).

We want people to have accessible ways to participate without biometrics and to benefit from new device capabilities as they become available.

## Independent implementations working together

**Next goal**

We want teams building independently from the specification to exchange more kinds of questions across providers and devices. That means checking what happens when a person answers directly, delegates a decision or sets a rule, and when a service requires evidence the provider cannot supply. We’ll report which combinations work and where people still have to relink accounts.
