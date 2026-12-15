# Enterprise

A team has prepared a software release. The deployment service knows which people can authorize it. It asks an on-call engineer to choose a release window.

## Illustrative request

```json
{
  "id": "43ad9ec8-ec69-4d79-8f0c-126e84dfa2dd",
  "version": "1.0",
  "requester": {
    "appId": "releases.example.org"
  },
  "validation": {
    "userId": "example-user"
  },
  "action": {
    "summary": "When should we release the inventory update, build 281?"
  },
  "type": "select",
  "options": [
    {
      "key": "now",
      "label": "Release now"
    },
    {
      "key": "next-window",
      "label": "Use the next maintenance window"
    },
    {
      "key": "hold",
      "label": "Hold for review"
    }
  ],
  "createdAt": "2026-12-01T09:30:00Z"
}
```

## Authority can change

An engineer may be on call when the question arrives and off duty when the answer returns. The deployment service checks the person's current authority, the build identifier and the release policy before it schedules anything. If a delegate responds, the service has to decide whether that delegate is eligible.

The same pattern can collect an expense decision or escalate an access request. Each team owns its workflow. A drawn signature supplied through the `signature` input type is content. The cryptographic signature on a response is a separate part of the evidence.

[Request fields](../04-specification/01-message-schemas.md#participationrequest) · [All use cases](../README.md)
