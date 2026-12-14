# Change provider, then change client

One Insurance Claims account asks the same kind of question three times. The requester verifies each direct response before applying its own business rule. The first two rounds use one running CLI. The last two use one account on the same reference Resolver.

| Round | Provider | Client | Change |
| --- | --- | --- | --- |
| 1 | Alternate | .NET CLI | Establish the first link |
| 2 | Reference | Same CLI | Switch providers in the running client |
| 3 | Same reference account | Flutter on the host | Enroll a different client |

## Run locally

Use a fresh development checkout with the [project prerequisites](../../README.md), Docker Compose supporting `!override`, and Flutter. The demo uses the normal shared development Postgres, Keycloak and test CA. Use an isolated development machine and synthetic users only. The app services use this checkout's tenant. Avoid running the ordinary app stack in the same tenant during this exercise.

1. Run `make substitution-up`. Open the Insurance URL it prints. Sign in using the seeded Insurance account `demo` / `demo`.
2. In Insurance, open OHPP settings and generate a challenge. Copy the full registration URI. Keep it private.
3. Follow the client step for the current round below. Refresh the connection in Insurance until it shows connected.
4. Submit a new claim with an incident date in the past, a short description unique to this round and an amount of 500. In Claim History, choose **Select next action** for that claim and click **Request human participation**.
5. Answer **Request More Information** on the CLI. In the Flutter round, the host driver selects the option you specified when you started it. Refresh participation status in Insurance. Check for `MoreInformationRequired` and `more-information` on that claim.
6. After each completed round, disconnect in Insurance before generating another challenge. Keep the services and browser session running. Use a new claim each time so all three receipts remain in history.

### Round 1

Run `make substitution-cli`. Choose `https://alternate:8443` and sign in with the isolated fixture account `guest` / `guest`. Accept the default device name and paste the registration URI. Start the claim promptly. The CLI waits about one minute for a matching select request.

### Round 2

At the same CLI prompt choose `https://resolver:8443`. Use the reference demo account `demo` / `demo`, accept the device name and paste the new URI. The CLI creates a fresh device key for this provider. After answering, enter `q` at the provider prompt.

### Round 3

Run `make substitution-flutter OHPP_OPTION=more-information` and paste the third URI. The existing Flutter widget harness signs in as the reference demo user and enrolls a different software key. Start a new claim within 90 seconds. The driver uses the app's paste and select controls and checks the corresponding resolved entry in its history. This command is opt-in and requires no phone.

When finished, disconnect and run `make substitution-stop`. This stops the three tenant services. The shared backing services and claim history remain. Alternate stores its registrations and signing key in memory. After an Alternate restart, refresh any waiting claim. If the registration or request is gone, Insurance ends its local wait as `Expired` without applying an answer. Disconnect and generate a fresh link. Older keys are unavailable for later discovery. During a request, wait for the operation to finish before disconnecting. The local demo runs a single Insurance process and handles one change to a link at a time.

## What changes on the wire

The requester explicitly trusts two development origins. It follows registration, metadata, participation, status and key discovery at the chosen provider. Each provider retrieves the requester's app metadata over HTTPS using a local mapping for the demo domain. Client credentials stay with that provider. The reference Resolver can reuse an existing registration ID when a new challenge links the same user and app.

| Public metadata field | Alternate | Reference |
| --- | --- | --- |
| `participate` | `/questions` | `/api/participate` |
| `participate_status` | `/responses/{requestId}/status` | `/api/participate/{requestId}/status` |
| `keys` | `/keys` | `/.well-known/ohpp/keys` |

Alternate is a separate Node implementation for one synthetic user, one configured requester and single-choice requests with simple option keys. It accepts the [published message shape](../../docs/04-specification/01-message-schemas.md) and the .NET SDK's JSON `payload` wrapper. It has its own state and signing key. Insurance checks the request ID, the provider signature and the enclosed device signature. Only Insurance interprets the selected key.

The two providers deliberately support a compatible client transport. The CLI uses the provider login and profile endpoints, enrolls a device and ES256 key, forwards a challenge, polls the device inbox and submits signed UTF-8 JSON. These device endpoints remain provider-specific. The base protocol stays generic.

This exercise demonstrates explicit relinking for one compatible request type. Third-party support, federation, automatic migration, device identity, protected display and physical human participation remain untested. Both clients here use software keys. The host driver automates the interaction.
