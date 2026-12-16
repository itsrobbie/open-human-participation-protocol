# Follow a question from start to finish

Imagine a shop offering two collection times. An assistant has already filled the basket. The shop wants the customer to choose a slot directly.

## Link the shop

The customer signs in to the shop and asks to connect OHPP. The shop creates a short-lived challenge tied to that account. The customer transfers the link to a compatible app. A QR code can carry the same link. The reference walkthrough uses **Paste link**.

The app passes the challenge to the customer's Resolver. The Resolver reads the shop's metadata at the shop's domain. It uses the callback path it finds there to return the registration. The shop matches the challenge to the account and retains the link details, including the Resolver origin, registration ID, provider user ID and access token. Keep the token private.

A helper can present a link. Seeing the link or delivering it does not count as answering a question.

## Ask for a time

The shop discovers the Resolver's endpoints. It creates a `select` request with its own unique ID, a summary and two options. Here is just the part the customer sees.

```json
{
  "action": { "summary": "When would you like to collect your order?" },
  "type": "select",
  "options": [
    { "key": "morning", "label": "Tomorrow, 9 am to noon" },
    { "key": "afternoon", "label": "Tomorrow, noon to 4 pm" }
  ]
}
```

A complete [request](../04-specification/01-message-schemas.md#participationrequest) also carries its identifiers, version, user reference and creation time. The shop keeps the original choices so a later edit to its catalogue cannot change the meaning of a response.

## Check the response

The customer picks the afternoon slot. The app signs an answer and the provider returns an attestation, a signed record of the result. The shop reads the status and checks the record.

| Question | Evidence |
| --- | --- |
| Did this Resolver sign the result? | Verify the outer signature with a trusted key from that Resolver. |
| Does it answer this question? | Match the signed request ID to the open request and check the answer against the original choices and validity window. |
| How was it resolved? | Check `resolution.method` and its evidence. A rule or a delegate cannot fulfil a direct-only requirement, and a direct label alone is not device proof. |
| Did an enrolled device key sign it? | Require and verify the [embedded proof](../04-specification/01-message-schemas.md#deviceattestation-optional-embedded-device-verification) if the decision depends on it. |

The shop uses the signed option key `afternoon`. It still has to check slot availability and avoid creating a second booking on a retry. If the question expires unanswered, the shop can offer a new choice.

The signature binds the response to a request ID. It does not show the exact pixels displayed or whether the person understood the offer. Keep the original question and the evidence needed for later checks.

[See an HTTP example](../06-getting-started/02-integrate-requester.md) · [Read the ceremonies](../04-specification/02-ceremonies.md)
