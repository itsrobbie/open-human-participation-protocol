# Design principles

## Make independent implementation possible

Publish the message formats, registration flow and verification rules. The shared boundary runs between Requesters and Resolvers. Let providers choose how to reach their clients. Test provider choice and client choice separately. Document any relinking required.

## Keep the question generic

Use the input type that expresses the answer. A date picker can serve a delivery company or a clinic. The Requester supplies the meaning, decides when to ask and owns the effect of a response. A client should need no knowledge of a particular customer to display its choices.

## Preserve the person's choice

Let the person choose a compatible provider and client. An agent can initiate work. A service can ask for participation directly. A provider can offer rules and delegation where supported. Describe which method actually produced the result and let the Requester decide whether it is sufficient.

## Make the evidence inspectable

Bind a response to its request ID and verify signatures before acting. Preserve the original signed bytes and trusted public keys if later verification matters. Keep identity, device provenance, local authentication, direct participation and comprehension distinct.

## Leave room for stronger evidence

A new device may support a stronger confirmation mechanism. An application that needs that property should require evidence for it and decline an unsupported result. Preserve compatibility for callers that only need the baseline. See [versioning](../04-specification/04-versioning.md) and [proposed evidence requirements](../04-specification/05-proposals.md#evidence-requirements-and-strict-transport-future-work).

[Meet the three roles](../03-the-protocol/01-overview.md)
