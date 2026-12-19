# OHPP World

Try one scripted agent with four companies. Start with Pizza and see what changes when you connect a provider. Then try the same client with a different company or provider.

All accounts and outcomes are simulated. No orders ship and no money changes hands. The agent runs preset tasks without a language model.

## Start a private session

1. Use the [local prerequisites](../README.md#run-it-locally) with Docker Compose supporting `!override`. Leave port 8180 free for World’s own sign-in service. Use a free stack number and keep the same `STACK_ID` throughout.
2. From the repository root, run `make world` instead of `make dev`. Use the printed addresses. Open **Agent** and **Pizza** in separate tabs.
3. In Agent, select **Pizza** and sign in with the local Pizza account (`demo` / `demo`). Before linking, keep the first pizza and choose **Start agent run**. Look for immediate confirmation. Find that ID in Pizza’s **My Orders**, then choose **Reset** in Agent.

Use the local demo sign-in at each company. Use the same customer account in that company and Agent. The agent can submit the selected task and check progress. You control connections and grants. The agent cannot answer for you.

## Start as a new participant

Open the address printed by `make world`. On stack 0, that is [OHPP World](http://localhost:8888). Use invented details. The local identity service does not verify a real mailbox.

1. Choose **Create a web account**. Enter an unused synthetic email address such as `sam@example.test` and a test password. Use the same email and password if you sign in on another device. No browser enrolment is needed.
2. In **Pizza**, use the separate company account `demo` / `demo`. In **Settings**, select **Connect OHPP**. Leave the QR code on screen for a phone, or choose **Copy connection link** for the browser or simulator. If the company already has a connection, finish outstanding orders before disconnecting it.
3. In the web app, choose **Connect a service** and paste the private link. On a phone, open **Services**, tap **+**, then scan the code or paste the link. Review the domain before connecting. It should match `pizza.demo.test`. Confirm only if you initiated it. Return to Pizza and wait for **Connected**.
4. Place a standard order. Open **Questions** in OHPP, choose an option and send it. Closing without sending leaves the question open. Compare **History** with **My Orders** in Pizza. The company decides the result.
5. To try mobile, start a booted iPhone simulator on a Mac and run `make flutter-play-sim STACK_ID=0` with World on stack 0. Create your account there instead of step 1 for a phone-only journey. Paste a fresh link from the service into the app. To try both screens, use your existing OHPP sign-in and send another request after phone setup.

When you first add a phone, check the account and provider. On later sign-ins the Reference provider checks that the same app installation and signing key are still linked to that account. If they match, you go straight to **Questions**. Signing out leaves the phone linked. If you removed it in **Devices**, you must choose to add it again. A different account needs its own setup.

Adding a phone with a key disables browser replies and new browser assignments for that account. The simulator uses a software key and simulated biometric checks. Use only synthetic data. This is a local preview with no real email delivery, production recovery service or proof of physical presence.

## Connect and answer one question with the CLI

1. In another terminal run `make world-cli`. Choose the **number** beside your Resolver’s origin. These addresses are internal to Docker.
   - **Reference** (`https://resolver:8443`, local account `demo@ohpp.dev` / `demo`) offers Portal, saved choices and enrolled devices.
   - **Alternate** (`https://alternate:8443`, local account `guest@example.test` / `guest`) is a separate in-memory provider with one synthetic user. Restarting it loses registrations and signing keys.
2. Sign in and accept the device name. In Pizza **Settings**, choose **Connect OHPP**. Copy the full private `ohpp://` link into the CLI. Check the connected provider in Pizza.
3. Start the same order promptly. The CLI waits about a minute for one new single-choice request. Check the sender and order, then enter the option number. Compare the second order with the first in Pizza.
4. Keep the CLI open at the provider prompt. For each new company, select it in Agent, sign in, then repeat the link and answer steps. In Marketplace, choose the same provider as the CLI before generating a link. Refresh Agent’s choices after linking if needed. Run one task at a time. For another CLI round at the same company, follow the disconnect steps below.

| Company and connection | Agent task | What to check at the company |
| --- | --- | --- |
| Pizza, Settings | Order a menu item | Direct confirmation completes checkout. Cancellation, a rule or a delegate stops it. |
| Marketplace, Settings | Buy one in-stock item under £100 including shipping | Confirmation completes the purchase. Cancellation leaves stock unchanged. Eligible rules and delegates can answer too. |
| Bank, OHPP registration | Send £12.50 to an existing payee from a linked account | Approve on the enrolled device and check for one debit. Deny and check for none. |
| Insurance, OHPP settings | Submit a £100 water damage claim on an active policy | Choose **Request More Information** on the enrolled device. Look for `MoreInformationRequired` in claim history. |

Each company verifies the reply and owns its records. Match the order, purchase, transfer request or claim ID before trying again. **Reset** clears the display only. If polling stops, check the company first. A claim can remain submitted even if the question failed.

## Choose who answers

For the [browser comparison](../docs/06-getting-started/01-quick-start.md#watch-an-agent-wait-for-you), use an eligible Reference account without an enrolled key. Connect through Portal instead of the CLI. Keep browser users separate from device users.

- In [Marketplace](../docs/06-getting-started/01-quick-start.md#try-participation-choices-with-marketplace), save an automatic answer for future matching requests. Disable it in **Saved choices** and check that the next purchase waits. Try assigning one pending choice to another Portal user. Compare the methods in **History**.
- Bank agent transfers and Insurance decisions require a direct device signature. Browser answers, rules and delegates cannot substitute. Ordinary Bank browser transfers have a separate policy. If no eligible device is available, leave the request unanswered and check expiry at the company. A signature cannot establish physical presence, identity or biometric use.

For those two tasks, World’s Reference provider [explicitly allows the CLI’s software key](../docs/06-getting-started/03-run-resolver.md#participation-controls) as well as the iPhone client. Use one enrolled device per account. If you set your own iPhone-only rule for a matching request, the CLI cannot answer it. To try the phone, use a separate account on a reachable, trusted Reference instance and enrol the phone before starting the task. The Docker hostnames are private to the containers.

### Delegate a Marketplace purchase across providers

Use separate accounts for the Alternate owner and the Reference delegate. The following commands act as the synthetic Alternate owner inside this local stack. They do not give Agent any additional rights.

1. With Marketplace linked to Alternate, run `make world-owner ACTION=link`. Give the short-lived link only to your chosen Reference delegate. They register it in Portal under **Connected services** with web approvals enabled. Do this once per session.
2. Start a Marketplace task in Agent. In the Marketplace account, open the pending purchase and copy the **Request** ID under **Purchase participation**.
3. Run `make world-owner ACTION=grant REQUEST_ID=<id>`, replacing `<id>` with that request ID. Paste the JSON receipt into the purchase and apply it **before** the delegate answers.
4. The delegate reviews the forwarded question in Portal. After they respond, check the purchase for the reported method and compare the result with Agent.

To withdraw a pending assignment, withdraw at the purchase first, then run `make world-owner ACTION=withdraw REQUEST_ID=<id>`. To ask again, repeat step 3 and use the fresh receipt. A late reply to the old request cannot complete the purchase. The [separate workshop example](interop/README.md#delegate-across-providers) automates this exchange with two synthetic accounts.

## Switch providers and finish

Finish pending requests or let them expire and refresh the company status. Disconnect at the company, generate a fresh link and pick the other origin in the same CLI. Repeat the task and compare the original provider and result with the new record.

World keeps one login and device key per provider in memory. Check the displayed account and origin before pasting each link. If sign-in expires, enter the password again for that same account. Check the company’s connection, then choose the provider again and paste a fresh link if needed. The CLI does not retry automatically.

Quitting loses these keys without removing the enrolments. Use a fresh provider account or restart the isolated World after teardown to start over. This mode supports direct single choices only. Other clients need compatible provider interfaces.

Disconnecting locally does not revoke access at the old provider. Revoke there separately where supported. Rules, grants, device keys and provider history stay separate. Company history stays with the company during the session.

Enter `q` at the provider prompt. Run `make world-stop` to stop the isolated stack and **delete World data**.
