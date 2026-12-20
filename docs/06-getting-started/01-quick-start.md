# Quick start

Send yourself a question in the browser, answer it, then inspect the signed result. You can try this without a phone or an external account.

## Start the local demo

Use a development machine with Git, Make, Python 3, Docker and Compose v2. Start the Docker engine first. On Windows use a Linux shell such as WSL2 or the [development container](05-development.md). The demo includes synthetic data, shared test accounts and local HTTP endpoints. Keep it on a private development machine.

```sh
git clone https://github.com/itsrobbie/open-human-participation-protocol.git
cd open-human-participation-protocol
make check
make dev
make urls
```

Already have a checkout? Start at `make check` in its root. Fix any missing prerequisites it reports before building. The first run downloads images, builds the applications and initializes databases. Allow time for the services to start.

**Upgrading a username-based demo?** Update the reference Resolver, Portal, CLI and phone app together. Reload old browser tabs and install the matching phone build before signing in. Use an email address and password. For a username-only demo account, create a new test account. Previous connections and history stay with the old account.

**Use the addresses from `make urls`.** The setup check prints a default address before the stack is running. Stack 0 uses `http://localhost:8888` for OHPP World and `http://localhost:3000` for Portal. Other stacks have different ports. For the separate [four-company World walkthrough](../../demo/world.md), use `make world` instead of `make dev`. World uses its own local sign-in service on port 8180.

## Send a question to yourself

Use a fresh local account or isolated demo stack for this walkthrough. If the account already has an enrolled device key, Portal requires the device to answer.

1. Open **Portal** and sign in with `demo@ohpp.dev` / `demo`, or create an account with a synthetic email address and a test password. The local provider does not verify control of the mailbox.
2. Open **Protocol Lab**. If prompted, choose **Enable browser approvals** and **Register Protocol Lab**. The Lab acts as a Requester in the local development stack.
3. Choose **Select**, load the preset and read the question and option keys in **Protocol JSON**. Choose **Send over protocol**. Note the request ID shown under **Requester SDK status**.
4. Open **Questions**, select an answer and submit it. Return to **Protocol Lab**.
5. Once the status is resolved, open **Signed attestation envelope**. Compare `innerAttestation.requestId` with the ID you noted and `innerAttestation.decision.selectedOption` with the key you chose. The separate status fields above the envelope are unsigned.

This walkthrough lets you inspect a Resolver-signed answer. The Lab displays the envelope without verifying it. See [how to verify the signature](02-integrate-requester.md#verify-the-answer-for-your-request). The browser supplies no device signature. To try the same client with unrelated services, continue below. To inspect a response without running the stack, open the [signed example](../04-specification/examples/device-attestation.json).

## Stop or troubleshoot

- **Wrong page or connection refused**. Run `make urls` again from the same checkout. Check `make dev-logs` for startup errors.
- **No Protocol Lab**. Use the development Portal in this checkout. Other deployments can disable the Lab.
- **Finished**. `make dev-apps-down` stops this stack's applications. On a dedicated machine, `make dev-down` also brings down shared backing services used by other stacks. Use the same `STACK_ID` if you supplied one.

## Watch an agent wait for you

Use the same account and task twice. The [scripted order agent](../../demo/agent/README.md) picks the first available pizza and submits a synthetic order. No model subscription, real payment or phone is needed.

If you reuse an older Keycloak realm, check the `ohpp-order-agent` client in the [Pizza realm configuration](../../platform/resolver/keycloak/realm-pizza-export.json). Stack 0 needs the web origin `http://localhost:5070` and redirect URI `http://localhost:5070/callback`. Update the local client to match the file or use a fresh demo stack. Restarting Keycloak alone can leave the old settings in place.

1. Start with Pizza unlinked and browser approvals enabled in Portal. Use the addresses from `make urls`. In **Agent**, sign in with the local Pizza account `demo` / `demo`.
2. Select **Start agent run**. Pizza confirms the order immediately. Note the order ID.
3. Sign in to **Pizza** with the same account. In **Settings**, choose **Connect OHPP** and copy the `ohpp://` link. In **Portal**, open **Connect a service**, paste the link and choose **Review connection** and confirm the correct domain. Wait for Pizza to show **Connected**.
4. In **Agent**, select **Reset**, then **Start agent run**. Leave it waiting. Open **Questions** in Portal, read the order and choose **Confirm Order** and send the answer. The agent sees the order change to confirmed. Check both order IDs in Pizza’s **My Orders** and find the second decision in Portal’s **History**.
5. To stop a new order, run the agent again and choose **Cancel this order** in Portal and send the answer. Pizza also declines a rule or delegate answering on your behalf, even if the answer says to confirm.

Pizza checks the Resolver’s signature, the request ID, the reported method and the signed choice. A browser reply satisfies this example’s policy. It cannot prove who was at the keyboard. The agent can submit orders and check their status. Only Pizza decides when an answer is required.

## Try participation choices with Marketplace

Use the clean local stack above and a Portal account without an active keyed device. Keep this walkthrough to synthetic purchases. A saved answer matches a service, category, option key and exact option label. Prices and descriptions can still change. Recreate older choices that lack a label. This rule sets no spending limit.

1. Sign in to **Marketplace** with `demo` / `demo` and **Portal** with `demo@ohpp.dev` / `demo`. Use an account without an enrolled device key. In Marketplace, open **Settings**, choose **Generate Connection Challenge** and copy the challenge URI. In Portal, paste it under **Connect a service** and choose **Review connection** and confirm the correct domain. Wait for Marketplace to show **Connected**.
2. In Marketplace, open **Organic Cotton T-Shirt Pack (3)** and choose **Buy Now**. Open the purchase request in Portal’s **Questions** inbox. Choose **Save a choice for next time**, select **Answer automatically**, and pick the offered **Confirm Purchase** option. Check the displayed app ID and category, acknowledge the scope and choose **Save choice**. Answer the current request separately.
3. Buy the same item again. Check that Marketplace shows the purchase as confirmed without a reply from you. In **Questions**, open **Saved choices** and choose **Disable**. Buy the item again, then choose **Cancel** on the new pending request. You can re-enable or remove the rule in **Saved choices**.
4. To delegate a fresh pending purchase, create a second Portal account in a separate browser session without an enrolled device key. Copy its Resolver user ID from **Questions**. On the owner’s purchase card, choose **Assign to a delegate instead**, enter that ID, review and confirm. The delegate answers from their own **Questions** inbox. Check the purchase status in Marketplace and look for the resolved request in the owner’s **History**.

On an eligible single-select request with a category, **Require my enrolled device** is also available under **Save a choice for next time**. It applies to future requests with the exact app ID and category shown. Device-required requests stay unanswered if no eligible enrollment is available. Use **Saved choices** to review, disable, re-enable or remove the choice. Check **History** for the method used on each resolved request. See how the provider applies these controls in the [Resolver guide](03-run-resolver.md#participation-controls).

## Try one Flutter client with Pizza and Insurance

The two services run independently. Keep one Flutter installation, one provider account and one enrollment across both registrations. Choose a simulator or the physical iPhone path below.

1. For the simulator, use a free stack 0. The simulator target expects the Resolver at `localhost:5050`. If you already started the full demo on stack 0, reuse it. Otherwise run `make dev-apps-up STACK_ID=0 APP_SERVICES="resolver pizza insurance-claims"` and `make urls STACK_ID=0`. With an iOS simulator booted, run `make flutter-play-sim`. Sign in as `demo@ohpp.dev` / `demo` and finish phone setup.

2. Connect Pizza: sign in as `demo` / `demo` (`Sign In`), open Settings, click
   `Connect OHPP`, and copy the `ohpp://` link. In OHPP, open **Services** → **+** → **Paste link**. Review the invitation and connect only if you recognise the service.
3. Connect Insurance the same way: `OHPP settings` → `Generate connection link`, copy
   the invitation link and review it in OHPP before connecting.
4. Pizza: `Quick Order via OHPP` → `Start OHPP Pizza Order`. In OHPP **Questions**,
   review and send each answer in turn. First, pick any pizza and size. At Extra
   Toppings select only `Mushrooms` and `Crispy Bacon`. Enter `None` for special
   instructions, pick tomorrow, enter `0` for tip, then choose `Confirm Order (...)`.
   Check both toppings under Selections. After confirmation, open Orders and check the confirmed order marked `Via OHPP`.
5. Insurance: `New claim` → fill Policy, Claimant name, Incident date, Incident
   description, Estimated amount → `Submit claim`. On the card leave the scenario at
   `Select next action`, click `Request human participation`, then in Flutter
   **Questions** choose **Request More Information** and send the answer. If the claim still shows as pending, choose `Refresh participation status` on the claim. The claim shows
   `MoreInformationRequired` (`More information required` filter), answer `more-information`.
6. In Flutter `History`, the Pizza steps and Insurance answer are listed. Tap one
   to see the result and any recorded answer.

## Use a physical iPhone

The simulator uses a development test signer. To try the same flow on an
iPhone with Face ID enabled, use a private HTTPS origin for the Resolver
that the phone can reach and whose certificate it trusts. Keep the requester
sites on the development machine. Use an Xcode development team and profile
that cover the client and the connected phone.

Start the services as above, using the Resolver port for your chosen stack. For step 1, connect the iPhone by USB and unlock it. Run the following
command with your device ID and Resolver origin to launch the app on the phone.

```sh
make flutter-play-device FLUTTER_DEVICE_ID='<device-id>' \
  FLUTTER_RESOLVER_URL='https://resolver.example.org:8443'
```

Supply only the HTTPS scheme, hostname and optional port. This setting
takes precedence over `FLUTTER_DEVICE_HOST` for manual runs. Sign in with your email and password. The first time you use this phone with your account, choose whether to add it. On later sign-ins, the Reference provider takes you straight to **Questions** if this installation and signing key are still linked. If you removed the phone or replaced its key, review the account before linking it again.

Open **Services** → **Connect** on the phone and scan the fresh QR code shown by the service. If you prefer, transfer the private link using Universal Clipboard and choose **Paste link**. Both routes show the service and account before you decide whether to connect. Review each request before submitting it and use the
system prompt on the phone. Use synthetic data throughout.

The app signs responses with the enrolled device key. A witnessed interaction
and a verified signature are separate observations. Neither establishes
who responded or proves the screen contents. The automated device target
uses a test signer and cannot demonstrate this manual flow.

## Next

[Build a Requester](02-integrate-requester.md) · [Run a Resolver](03-run-resolver.md) · [Change providers and clients](../../demo/interop/README.md) · [Development commands](05-development.md)
