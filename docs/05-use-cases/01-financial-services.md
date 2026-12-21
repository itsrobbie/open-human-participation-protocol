# Financial services

A bank can use the same question format as a shop. The bank decides which transfer needs a response, what evidence to require and whether it can post a debit. All values here are fictional.

## Illustrative request

```json
{
  "id": "52d72b90-385a-465f-ad53-1b521f45a660",
  "version": "1.0",
  "requester": {
    "appId": "bank.example.org"
  },
  "validation": {
    "userId": "example-user"
  },
  "action": {
    "summary": "Send NZ$42.00 to Harbour Books from the account ending 0134?"
  },
  "type": "select",
  "options": [
    {
      "key": "send",
      "label": "Send NZ$42.00"
    },
    {
      "key": "stop",
      "label": "Do not send"
    }
  ],
  "createdAt": "2026-12-01T09:30:00Z"
}
```

## What the bank still owns

The bank keeps the exact terms, the account permissions and the original request ID. If a bank requires evidence that the person reviewed those terms, a signed `send` answer bound to the request ID alone is insufficient. Changed terms need a fresh review. The bank must withhold posting when required evidence is missing, uncertain or invalid.

A separate question might ask for a payee nickname using `text` with `inputValidation`. A third might offer a choice of limits. A transaction ID can group questions for display. Each still has its own request ID and none grants the others' permissions.

The [synthetic lab](../06-getting-started/05-development.md#synthetic-lab) explores posting and retry behaviour. The ordinary phone demonstration used Pizza and Insurance. This example makes no claim of banking qualification.

[Request fields](../04-specification/01-message-schemas.md#participationrequest) · [All use cases](../README.md)
