# Three ways to explain OHPP

## Email explains the roles

A shop sends a question. Your chosen provider handles delivery, much as Gmail or another mail provider receives a message. You use a compatible client to answer. The shop can ask without building a special app for your phone.

The analogy ends at the provider boundary. OHPP defines the exchange with the service asking the question. It leaves the client connection to the provider. Switching providers in the demos involves an explicit new link with each service.

## An authenticator app explains registration

When you set up a service in Google Authenticator, a QR code can transfer setup information between devices. An OHPP registration challenge can travel that way too. In the [Flutter walkthrough](../06-getting-started/01-quick-start.md#try-one-flutter-client-with-pizza-and-insurance), you paste a link instead.

Once linked, the client can collect a choice, a date or a written response. The service can check which request the response belongs to.

## A household explains delegation

Imagine Robbie asks his wife to handle delivery slots while he is away. They use different providers. A provider supporting cross-provider delegation could forward a question and return a record marked `delegated`. The shop would decide whether a delegate may answer this particular question. Delegation that can be verified in this revision stays within one trusted provider and carries signed evidence of the delegate's answer to the same request.

The cross-provider version is a design example. The [provider substitution demo](../../demo/interop/README.md) switches providers through registration. It does not forward a live request between them.

[See the protocol boundary](02-roles.md) · [Read the federation design](../04-specification/02-ceremonies.md#federation-cross-provider-delegation)
