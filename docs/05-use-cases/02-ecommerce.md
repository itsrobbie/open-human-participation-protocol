# Commerce

A shopping assistant has filled a basket. When the usual item is unavailable, the shop can ask the customer which substitutions are acceptable. The customer can use the same app for a question from a different shop.

## Illustrative request

```json
{
  "id": "a633ab10-b910-4950-8881-5de5682eb443",
  "version": "1.0",
  "requester": {
    "appId": "shop.example.org"
  },
  "validation": {
    "userId": "example-user"
  },
  "action": {
    "summary": "Which toppings would you like on the large pizza?"
  },
  "type": "multiselect",
  "options": [
    {
      "key": "bacon",
      "label": "Crispy Bacon"
    },
    {
      "key": "mushrooms",
      "label": "Mushrooms"
    },
    {
      "key": "olives",
      "label": "Olives"
    }
  ],
  "createdAt": "2026-12-01T09:30:00Z"
}
```

## From choices to an order

The signed `selectedOptions` might contain `["bacon", "mushrooms"]`. The shop checks those keys against this menu. Selecting toppings answers one question. It leaves the order open until the customer confirms the final offer.

In the [working example](../06-getting-started/01-quick-start.md#try-one-flutter-client-with-pizza-and-insurance), Pizza also asks for a size, instructions, a date and a tip. The shop sequences the questions and creates the order. The same phone app then handles a claim decision from Insurance.

The same pattern could let a marketplace offer “Buy”, “Save” or “Skip”, or a subscription service offer different plans. The vendor decides how to interpret each choice and how long the offer remains valid.

[Request fields](../04-specification/01-message-schemas.md#participationrequest) · [All use cases](../README.md)
