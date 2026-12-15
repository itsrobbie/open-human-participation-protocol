# Three questions to test a design

## What if the person changes apps?

A supplier asks a customer to choose an appointment. Replace the phone app with a terminal client. Can both display the same request and return an answer the supplier can verify? If the second client needs supplier-specific code, look for business logic that belongs in the supplier's system.

## What if a rule answers?

A household uses a rule for routine delivery slots. One parcel requires a direct answer. Can the sender tell how the question was resolved and decline to use the rule-based result? A yes-or-no value alone loses that distinction.

## What if the question changes?

A service receives an answer after the quoted price changes. Can it find the original terms? Can it distinguish a reply about the previous offer from a reply about the new one? Keep a separate ID for each question. If the decision depends on evidence of the exact terms presented, check whether the evidence actually covers them.

[Design principles](04-design-principles.md) · [Evidence proposals](../04-specification/05-proposals.md)
