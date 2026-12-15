# Smart home

A household lets an assistant suggest heating schedules. The controller asks someone at home to choose the evening temperature.

## Illustrative request

```json
{
  "id": "df6c5078-2f42-4688-b65d-3a0c23615120",
  "version": "1.0",
  "requester": {
    "appId": "home.example.org"
  },
  "validation": {
    "userId": "example-user"
  },
  "action": {
    "summary": "What temperature in degrees Celsius would you like at 6 pm?"
  },
  "type": "number",
  "inputValidation": {
    "min": 16,
    "max": 24
  },
  "createdAt": "2026-12-01T09:30:00Z"
}
```

## When nobody answers

The controller checks the signed value and its own operating limits. If the request expires, it keeps the existing schedule. An expiry describes the state of the request. It supplies no signed choice.

For routine settings a provider might support a household rule. An automated result should identify `resolution.method` as `auto-approved` and describe the rule in `resolution.autoApproveRule`. A controller that requires a direct response must decline that result. A guest choosing a temperature has no implied authority over other devices.

[Request fields](../04-specification/01-message-schemas.md#participationrequest) · [All use cases](../README.md)
