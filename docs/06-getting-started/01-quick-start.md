# Quick start

## Run the demo

The fastest way to see OHPP in action is one command, with nothing else to install besides Docker:

```bash
make dev
```

This builds all images from source and starts the full ecosystem. First run takes a couple of minutes; subsequent runs are near-instant thanks to Docker layer caching.

When it's done, `make dev` prints a single URL — the **front door**:

### 👉 http://localhost:8888 — OHPP World

Open it and you get a get-started walkthrough plus links to everything below, grouped by
purpose. You don't need to memorize any of the individual URLs; the landing page is the map.
(`make urls` prints the full list in your terminal.)

The full set of services `make dev` starts:

| Service | URL | What it is |
|---------|-----|------------|
| **OHPP World (front door)** | **http://localhost:8888** | **The landing page — your map to everything below** |
| Resolver | http://localhost:5050 | OHPP Participation Service (routes requests, manages devices, issues attestations) |
| Portal | http://localhost:3000 | Management dashboard (register devices, view history, manage apps) |
| Bank | http://localhost:5010 | Demo bank with Overview, Payments, Payees, Transactions, and Settings |
| Insurance Claims | http://localhost:5020 | Demo claims app with OHPP claim decisions |
| Pizza | http://localhost:5030 | Demo pizza app (Node SDK) with a sequential OHPP flow |
| Marketplace | http://localhost:5040 | Demo marketplace (Node SDK) with signature verification for high-value buys |
| CLI | `make cli` | Development attester simulator for terminal approvals |
| Grafana | http://localhost:3001 | Single pane for logs, traces, and metrics across every service |
| GlitchTip | http://localhost:8000 | Crash/error reporting |
| Umami | http://localhost:8001 | Product analytics (opt-in: `make dev-analytics`; login `admin`/`umami`) |
| PostgreSQL | localhost:5432 | The single World database for the platform and demo app schemas |

`postgres` is the only database container. New volumes are initialized by the PostgreSQL entrypoint, and `make dev` runs the same idempotent World database SQL inside that container before starting the applications. The old one-shot `world-database-init` service is no longer needed.

Every service-to-service hop runs over HTTPS/TLS in dev using a local Certificate Authority
(step-ca), and each service streams logs, traces, and metrics into Grafana via OpenTelemetry.
See [the observability guide](../../platform/observability/README.md) for setup.

### What to try

1. Open the Bank at http://localhost:5010 and sign in with `demo` / `demo`. Make a payment. It completes immediately without OHPP.
2. Open the Resolver's Swagger UI at http://localhost:5050/swagger and explore the API.
3. Register a user and device via the Portal at http://localhost:3000.
4. Connect the Bank to OHPP from its Settings page.
5. Make another payment. This time it waits for your approval.
6. For terminal testing, run `make cli` and follow the setup and response prompts. The CLI simulates an attester during development.
7. In a development stack, open Protocol Lab from Portal to create, resolve, and inspect all seven request types in the browser. The Lab is disabled by default in unconfigured and production builds.

### Try one Flutter client with Pizza and Insurance

This uses the ordinary Flutter app on a simulator (no Bank) against Node Pizza and
.NET Insurance through the same local Resolver: set the app up once and reuse it.

1. Start the three services with `make dev-apps-up STACK_ID=0 APP_SERVICES="resolver pizza insurance-claims"`, then `make urls STACK_ID=0` (Pizza `:5030`,
   Insurance `:5020`, Resolver `:5050`). An auto-allocated tenant shifts host ports.
   Use `make urls` to check them. Run
   `make flutter-play-sim` with a simulator booted; sign in as `demo` / `demo`.
2. Connect Pizza: sign in as `demo` / `demo` (`Sign In`), open Settings, click
   `Connect OHPP`, and copy the `ohpp://` link. In Flutter `Apps` → `+` →
   `Connect an app` → `Paste link`, paste it, and tap `Register`.
3. Connect Insurance the same way: `OHPP settings` → `Generate connection link`, copy
   the challenge URI, and paste + `Register` it in Flutter.
4. Pizza: `Quick Order via OHPP` → `Start OHPP Pizza Order`. In Flutter `Pending`,
   open each request and tap `Submit Response`: pick any pizza/size; at Extra
   Toppings select only `Mushrooms` and `Crispy Bacon`; enter `None` for special
   instructions, pick tomorrow, enter `0` for tip, then choose `Confirm Order (...)`.
   Check both toppings under Selections. After confirmation, open Orders and check the confirmed order marked `Via OHPP`.
5. Insurance: `New claim` → fill Policy, Claimant name, Incident date, Incident
   description, Estimated amount → `Submit claim`. On the card leave the scenario at
   `Select next action`, click `Request human participation`, then in Flutter
   `Pending` choose `Request More Information` → `Submit Response`. The claim shows
   `MoreInformationRequired` (`More information required` filter), answer `more-information`.
6. In Flutter `History`, the Pizza steps and Insurance answer are listed; tap one
   to see `Resolved` and `YOUR RESPONSE`.

The simulator uses a development test signer. To try the same flow on an
iPhone with Face ID enabled, use a private HTTPS origin for the Resolver
that the phone can reach and whose certificate it trusts. Keep the requester
sites on the development machine. Use an Xcode development team and profile
that cover the client and the connected phone.

For step 1, connect the iPhone by USB and unlock it. Run the following
command with your device ID and Resolver origin to launch the app on the phone.

```sh
make flutter-play-device FLUTTER_DEVICE_ID='<device-id>' \
  FLUTTER_RESOLVER_URL='https://resolver.example.org:8443'
```

Supply only the HTTPS scheme, hostname and optional port. This setting
takes precedence over `FLUTTER_DEVICE_HOST` for manual runs. Sign in once
and transfer each fresh link privately to the same app, for example using
Universal Clipboard. Review each request before submitting it and use the
system prompt on the phone. Use synthetic data throughout.

The app signs responses with the enrolled device key. A witnessed interaction
and a verified signature are separate observations. Neither establishes
who responded or proves the screen contents. The automated device target
uses a test signer and cannot demonstrate this manual flow.

---

## What's in this repository

| Directory | What it contains |
|-----------|-----------------|
| `/docs/` | Protocol specification (problem, concepts, formal spec, use cases) |
| `/platform/resolver/` | OHPP Resolver — the reference Participation Service (.NET 8) |
| `/platform/portal/` | Management dashboard (React + TypeScript) |
| `/sdks/dotnet/` | .NET SDKs (OHPP.Protocol, OHPP.Sdk, OHPP.Sdk.Server) |
| `/demo/client-cli/` | Development CLI attester simulator (.NET 8) |
| `/demo/mock-apps/dotnet/bank/` | Demo bank app with OHPP-enabled payments (.NET 8) |
| `/demo/mock-apps/dotnet/insurance-claims/` | Demo insurance claims app with OHPP decisions (.NET 8) |
| `/docker-compose.backing.yml` and `/docker-compose.apps.yml` | One-command demo orchestration |

---

## Reading the protocol spec

If you're evaluating OHPP as a protocol (not the implementation):

| If you want to... | Read |
|-------------------|------|
| Understand the problem | [01 - The problem](../01-the-problem/01-human-participation-problem.md) |
| Understand the approach | [02 - Concepts](../02-concepts/01-participation-vs-intent.md) |
| See how it works at a high level | [03 - The protocol](../03-the-protocol/01-overview.md) |
| Read the formal specification | [04 - Specification](../04-specification/01-message-schemas.md) |
| See industry-specific scenarios | [05 - Use cases](../05-use-cases/01-financial-services.md) |

---

## Integrating OHPP into your app

The .NET SDK makes integration straightforward:

```csharp
// In your Program.cs
builder.Services.AddOhppRequester(options =>
{
    options.AppId = "your-app.example.com";
    options.AppName = "Your App";
    options.CallbackPath = "/ohpp/callback";
    options.BaseUrl = "https://your-app.example.com";
});
```

Then send a participation request:

```csharp
var request = new ParticipationRequestBuilder()
    .ForUser(userId)
    .FromApp("your-app.example.com")
    .WithSummary("Approve £500 transfer to John")
    .OfType(RequestType.Select)
    .AddOption("approve", "Approve")
    .AddOption("deny", "Deny")
    .ExpiresIn(TimeSpan.FromMinutes(5))
    .Build();

var result = await requesterClient.SendRequestAsync(request, resolverUrl, accessToken);
```

See [Integrate as a Requester](02-integrate-requester.md) for the full guide.

---

## Building a Resolver

If you want to run your own Participation Service:

```csharp
builder.Services.AddOhppResolver<MyResolverServices, MyAuthAccessor>(options =>
{
    options.BaseUrl = "https://resolver.example.com";
    options.Name = "My Resolver";
});

app.UseOhppResolver();
```

The SDK handles all protocol endpoints (metadata, JWKS, participate, status, cancel). You implement `IOhppResolverServices` to wire in your own storage and business logic.

See [Run a Resolver](03-run-resolver.md) for details.

---

## Next

- [Integrate as a Requester →](02-integrate-requester.md)
- [Run a Resolver →](03-run-resolver.md)
- [FAQ →](04-faq.md)
