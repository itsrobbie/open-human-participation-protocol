# OHPP Resolver

The reference implementation of an OHPP Participation Service (Resolver). Routes participation requests from Requester apps to users' devices, manages attestation signing, and serves the protocol endpoints.

## Architecture

The reference service separates request handling from provider infrastructure.

```
Presentation.Api → Services → Domain ← Infrastructure
                                     ← Infrastructure.PostgreSQL
                                     ← Infrastructure.Firebase
                                     ← Infrastructure.DotNet
```

Uses the **OHPP.Sdk.Server** for protocol endpoints (metadata, JWKS, participate, status, cancel).

## Running locally

From the repository root, follow the [quick start](../../docs/06-getting-started/01-quick-start.md). For a smaller application stack with the development backing services, run:

```sh
make check
make dev-apps-up APP_SERVICES="resolver portal"
make urls
```

Open the printed Resolver API address for Swagger. On stack 0 this is `http://localhost:5050/swagger`. Use the [Resolver guide](../../docs/06-getting-started/03-run-resolver.md) when implementing a provider.

### Configuration

| Variable | Description | Default |
|----------|-------------|---------|
| `ConnectionStrings__PostgreSQL` | PostgreSQL connection string | Required |
| `Resolver__BaseUrl` | Public URL of this Resolver | Deployment-specific |
| `Resolver__Name` | Display name | `OHPP Resolver` |
| `Resolver__EncryptionKey` | AES key for private key encryption (min 32 chars) | Required |

## Tests

From the root run `make test-unit-resolver` for service logic and `make test-integration` for the PostgreSQL boundary. The latter requires Docker.

## API endpoints

### Protocol (via SDK Server)
- `GET /.well-known/ohpp/metadata` — service discovery
- `GET /.well-known/ohpp/keys` — JWKS for attestation verification
- `POST /api/participate` — submit participation request
- `GET /api/participate/{id}/status` — poll request status
- `POST /api/participate/{id}/cancel` — cancel request

### Portal (user management)
- `POST /api/users/me` — create/get user profile
- `GET /api/users/me/summary` — dashboard stats
- `GET /api/history` — participation history
- `GET/POST /api/devices` — device management
- `GET/DELETE /api/registrations/apps` — registered app management

### Device (client operations)
- `POST /api/devices/me/keys` — register public key
- `GET /api/devices/me/events` — SSE stream for real-time requests
- `GET /api/devices/me/pending` — fetch pending requests
- `POST /api/devices/me/attestations` — submit signed attestation
