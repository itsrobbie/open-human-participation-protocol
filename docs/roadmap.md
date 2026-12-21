# OHPP roadmap

Our goal is for anyone to choose a participation provider and compatible app, use them across services and decide when to answer personally, use a rule or delegate. Services check the signed reply and decide which methods and evidence they accept.

## An open way to ask for a decision

**Available to try**

Read the [open specification](04-specification/README.md) or [run the reference system](06-getting-started/01-quick-start.md). A service can ask a question and check a signed response. The 1.0 specification is still in development. A message version says which format a system uses.

## One app across unrelated services

**Demonstrated on an iPhone**

One person used a single app and one enrolled key for seven steps of a pizza order and one insurance decision. The services verified all eight signed replies. The participant reported seeing both services in the app’s history. [Read the results](../README.md#what-works-today).

## A choice of providers and clients

**Demonstrated locally**

We changed the provider while keeping the client, then changed the client while keeping the provider. The [interoperability demo](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md) uses one insurance question, two providers and two compatible clients. Each change requires an explicit link. The Flutter step runs on a computer. A client still needs to support the provider’s own delivery interface.

## An agent that waits for a decision

**Demonstrated locally**

[Run the same order twice](06-getting-started/01-quick-start.md#watch-an-agent-wait-for-you). A scripted agent can finish on its own before you link your account. Once linked, Pizza waits for a verified direct reply. The local browser test uses synthetic accounts and automates the answer in Portal.

## Knowing how a question was answered

**Checked in both SDKs**

The reference Resolver can report a direct reply, apply a saved rule or pass a single choice to another person on the same provider. Both SDKs check the [signed method and its evidence](04-specification/01-message-schemas.md#resolution-methods). In a local check, both SDKs accepted signed examples of rule and delegate replies and rejected them when a direct reply was required. The separate [cross-provider demo](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers) covers one forwarded choice with the Node.js SDK.

## Control over how requests are answered

**Demonstrated locally**

In [one Marketplace session](06-getting-started/01-quick-start.md#try-participation-choices-with-marketplace), a browser test answered a purchase request directly and assigned another to a second user on the same provider. A saved rule confirmed the next purchase automatically. After the owner disabled the rule, the next purchase waited for a reply and the owner cancelled it. Portal history showed which method returned each answer.

## Keeping selected decisions on your phone

**Demonstrated on an iPhone**

The reference provider can [reserve selected questions for an enrolled device](06-getting-started/03-run-resolver.md#participation-controls), even when a saved rule matches. Portal cannot answer or delegate those questions.

In a separate synthetic Insurance run, the reference iPhone client used its local Face ID path. Insurance checked a direct device signature for the expected request before accepting the choice to request more information. The signed evidence identifies the enrolled key. It cannot tell Insurance which biometric was used or who answered.

## Stronger evidence for decisions that need it

**Experimental**

A service should be able to say what evidence it needs before asking a question. If it needs a person to confirm exact terms, it must be able to stop when that evidence is missing. The [first .NET components](04-specification/05-proposals.md#current-net-state) explore this policy locally. A shared way to request and verify stronger evidence across systems is still [a proposal](04-specification/05-proposals.md#evidence-requirements-and-strict-transport-future-work).

We want people to have accessible ways to participate without biometrics and to benefit from new device capabilities as they become available.

## Milestone 1 — Protocol conformance

**Available to try**

Teams can [test their own implementation](04-specification/06-conformance.md) against published schemas and signed examples. The Node.js and .NET SDKs read five replies from a separate Resolver covering single choice, multiple choice and text. Both refuse automated and delegated replies when a service requires direct participation or device evidence.

The [compatibility matrix](04-specification/06-conformance.md#compatibility-matrix) distinguishes these offline checks from live exchanges. The examples use software keys. We have yet to test a provider built outside this project.

## Milestone 2 — Changing providers

**Demonstrated locally**

You can stay with your provider and ask someone on another provider to answer one question. In the [delegation demo](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers), two providers sign their own parts of the exchange. The service checks both signatures and knows a delegate answered. A service that needs your direct answer can decline that evidence.

You can also [change your own provider](https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#what-changes-when-you-switch). In the Insurance demo, the same client and service account work after relinking. Insurance keeps its own history. Pending questions must settle before you disconnect. Rules, grants and device enrolments stay with the provider where you set them up.

**Still open**

The examples cover one forwarded choice with synthetic accounts and two implementations from this project. The next interoperability test is an independently built implementation using only the public specification and examples.

## Milestone 3: One agent across four companies

**Available to try locally**

In [OHPP World](https://github.com/ohpp-org/world/blob/main/README.md#run-it-locally), one scripted agent can order a pizza, start a purchase, request a transfer or submit an insurance claim. The agent can follow the outcome. It cannot answer the question or change your provider.

You can [start with a new account](https://github.com/ohpp-org/world/blob/main/demo/world.md#start-as-a-new-participant) using an email address and password in the reference web or mobile app. The reference app recognises a returning phone when the account, installation and signing key still match an active registration. Scan a service’s QR code on a phone or paste its invitation link, review the connection and compare your answer with the company’s own record.

Try switching providers in one command-line client. Pizza requires a direct choice for checkout. Marketplace also accepts saved rules and delegated answers, including a decision forwarded to a second provider. Bank and Insurance require signed device replies for these tasks. Each company keeps its own history.

The local walkthrough uses synthetic accounts and software keys. It tests how the systems work together. A software signature alone cannot establish who was present.
