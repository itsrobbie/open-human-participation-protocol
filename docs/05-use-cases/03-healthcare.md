# Healthcare

A clinic could ask for a preferred appointment date without including a diagnosis or clinical notes. The scheduling service knows what the appointment is for. The participation app only needs to render a date picker.

## Illustrative request

```json
{
  "id": "90c641f6-7033-47e6-b81f-d725585f32b8",
  "version": "1.0",
  "requester": {
    "appId": "clinic.example.org"
  },
  "validation": {
    "userId": "example-user"
  },
  "action": {
    "summary": "Which day would you prefer for a return call?"
  },
  "type": "date",
  "createdAt": "2026-12-01T09:30:00Z"
}
```

## A preference still needs a booking

The response carries a date in `decision.value`. The clinic checks its calendar and contacts the person with a confirmed slot. An unanswered request leaves the preference unknown.

A more sensitive exchange might offer “I have questions” and “Contact me”. Do not infer informed consent from a signature or a selected option. Clinical judgement, the consent process and the decision about what information may be shared stay with the organisation. This is a scheduling illustration, with no real patient data.

[Request fields](../04-specification/01-message-schemas.md#participationrequest) · [All use cases](../README.md)
