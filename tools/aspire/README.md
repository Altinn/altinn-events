# Aspire app host

Runs the Events API locally from one command, with everything it calls running as local containers or mocks, so nothing needs at22, Azure or secrets. Logs and resources are in the Aspire dashboard.

The same idea as the app hosts in altinn-profile and altinn-notifications (`tools/aspire` in both).

## Prerequisites

* [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
* [Aspire CLI](https://aspire.dev/get-started/install-cli/) 17 or later. Update with `aspire update --self`.
* Docker or [Podman](https://podman.io/). Aspire uses whichever is running, or the one in `ASPIRE_CONTAINER_RUNTIME`.
* A trusted ASP.NET Core development certificate: `dotnet dev-certs https --trust`. The webhook receiver and the local Key Vault serve https with it. On Linux, see [Trust the certificate on Linux](https://learn.microsoft.com/aspnet/core/security/enforcing-ssl#trust-https-certificate-on-linux).

## Run

```bash
cd tools/aspire
aspire run
```

The dashboard opens on `https://localhost:17080`. Without a trusted certificate for the dashboard, run it over plain HTTP:

```bash
aspire run -lp http
```

The dashboard is then on `http://localhost:15080` with no login token. Use the `http` profile on your own machine only.

## What it starts

| Resource | What it is | Port |
| :--- | :--- | :--- |
| `api` | `src/Events`, with `ASPNETCORE_ENVIRONMENT=Development` | 5080 |
| `postgres` | PostgreSQL (Aspire's default image) with `platform_events_admin`/`platform_events` and `eventsdb`. The API runs the migrations when it starts. | 5440 |
| `servicebus` | The Service Bus emulator with the queues in [`emulator/config.json`](../../emulator/config.json), and its SQL Server (`servicebus-mssql`) | 5673 |
| `keyvault` | [Lowkey Vault](https://github.com/nagyesta/lowkey-vault) in place of Azure Key Vault | 5085 (https), 5086 (token) |
| `mock-auth` | The [mock token issuer](../src/Altinn.Platform.Events.Tools.MockAuth/README.md) the API trusts | 5081 |
| `wiremock-platform` | The [platform mocks](../src/Altinn.Platform.Events.Tools.PlatformMocks/README.md): Register, Authorization (PDP) and a webhook receiver | 5082, 5083, 5084 (https) |

* `postgres` and `servicebus` are persistent containers bound to 127.0.0.1. They keep running, with their data, when the app host stops. They have their own names and ports, so they run next to `emulator/docker-compose.yaml` and the emulators of other repositories.
* The API waits until the containers are healthy and the mocks have started.
* The API's **Run tests** and **Run integration tests** commands run `test/Altinn.Platform.Events.Tests` and `test/Altinn.Platform.Events.IntegrationTests`. `wiremock-platform` has one for `tools/Altinn.Platform.Events.Tools.slnx`.
* When a file under `src` changes, the dashboard offers to rebuild the API.

### Service Bus only, no Azurite

All three Wolverine listeners (registration, subscription validation and outbound) run in the API, as they will once Events.Functions is gone (#1076). The publishers use Service Bus by default, and the background processor sends to `altinn.events.outbound`, so nothing uses Storage Queues and there is no Azurite. Events.Functions is not started.

The flow is: `POST /events` → `altinn.events.register` → stored → `altinn.events.outbound` → webhook. A new subscription goes through `altinn.events.subscription.validation`, which sends the validation event to the endpoint and marks the subscription as validated.

### Key Vault

The API needs a vault even locally: `Altinn.Common.AccessToken` builds its Key Vault client for every authorized request and fails without `kvSetting:SecretUri`. Lowkey Vault runs at `https://events.dev.localhost:5085/`:

* The Key Vault SDK only talks to a vault whose host ends with the resource in the vault's auth challenge. Lowkey answers `dev.localhost`, and the development certificate covers `*.dev.localhost`. .NET resolves `*.localhost` to 127.0.0.1 itself.
* `IDENTITY_ENDPOINT` and `IDENTITY_HEADER` make the API's `DefaultAzureCredential` get its token from Lowkey.
* The app host puts `platform-access-token-public-cert` and `ttd-access-token-public-cert` in the vault, the public part of the test certificates in `test/Altinn.Platform.Events.Tests`. `mock-auth` signs platform access tokens with the same certificates, so app events and the other endpoints that take a `PlatformAccessToken` work.

When `Altinn.Common.AccessToken` can read the certificates from files (Altinn/altinn-accesstoken#280), the vault can go.

### Files the app host writes

All are git-ignored:

| File | What |
| :--- | :--- |
| `tools/aspire/.local/devcert.pfx` | The development certificate, exported on every start with a new password |
| `src/accesstoken/accesstokencredentials.pfx` | A self-signed certificate the API signs its calls to Register with. It looks for it in `<parent of its working folder>/accesstoken`. The Register mock does not check it. An existing file is kept. |
| `test/bruno/.env.Aspire` | The Bruno variables for the `Aspire` environment, see [Bruno](#bruno) |

## Settings

Override `appsettings.json` in a git-ignored `appsettings.Local.json`.

| Setting | Default | Description |
| :--- | :--- | :--- |
| `Api:SubscriptionCachingLifetimeInSeconds` | `5` | How long the API caches subscriptions. It is an hour in the API's own settings, which would hide a new subscription from the next event. |
| `Postgres:Port` | `5440` | Host port for the database |
| `Postgres:Volume` | `altinn-events-aspire-db` | The data volume. Another name gives an empty database. |
| `ServiceBus:Port` | `5673` | Host port for the emulator's AMQP endpoint. Not 5672, so it runs next to another emulator. |
| `KeyVault:Port`, `KeyVault:TokenPort` | `5085`, `5086` | Host ports for the vault and its token endpoint |
| `Auth:Port` | `5081` | Port of `mock-auth` |
| `Mocks:<System>:Enabled` | `true` | `false` turns one mock off: `Register`, `Authorization` or `Webhooks`. The API then uses the endpoint in its own settings (localtest on 5101). |
| `Mocks:<System>:Port` | `5082`, `5083`, `5084` | Port of each mock |

## Ports

The ports are chosen so this app host can run at the same time as the ones in altinn-profile (x230) and altinn-notifications (x193):

| What | Port |
| :--- | :--- |
| API | `5080`, the same as `dotnet run` |
| Mocks | `5081`–`5086` |
| Postgres | `5440` |
| Service Bus (AMQP) | `5673` |
| Dashboard | `17080` (https), `15080` (http) |
| OTLP and resource service | `21080` and `22080` (https), `19080` and `20080` (http) |

## Tokens

`mock-auth` has the test token generator's endpoints with Basic auth. The user is `mock`, and the password is generated the first time the app host runs from a checkout and kept in its Aspire secrets:

```bash
cd tools/aspire
TOKEN=$(curl -s -u "mock:$(aspire secret get Parameters:mock-auth-password)" "http://localhost:5081/api/GetEnterpriseToken?org=ttd&orgNo=991825827&scopes=altinn:events.subscribe")
```

From the repository root, the same password is in `test/bruno/.env.Aspire` as `TOKEN_BASIC_AUTH_PW`.

## Try it

Subscribe with the webhook receiver as endpoint, publish an event, and watch it arrive in the `wiremock-platform` log:

```bash
cd tools/aspire
PW=$(aspire secret get Parameters:mock-auth-password)
SUBSCRIBE=$(curl -s -u "mock:$PW" "http://localhost:5081/api/GetEnterpriseToken?org=ttd&orgNo=991825827&scopes=altinn:events.subscribe")
PUBLISH=$(curl -s -u "mock:$PW" "http://localhost:5081/api/GetEnterpriseToken?org=ttd&orgNo=991825827&scopes=altinn:events.publish")

curl -X POST http://localhost:5080/events/api/v1/subscriptions -H "Authorization: Bearer $SUBSCRIBE" -H "Content-Type: application/json" \
  -d '{"resourceFilter":"urn:altinn:resource:ttd-altinn-events-automated-tests","endpoint":"https://localhost:5084/webhooks/ok/demo"}'

curl -X POST http://localhost:5080/events/api/v1/events -H "Authorization: Bearer $PUBLISH" -H "Content-Type: application/cloudevents+json" \
  -d '{"specversion":"1.0","id":"'$(uuidgen)'","time":"2026-01-01T00:00:00Z","type":"automated.test.created","source":"https://example.com/demo","resource":"urn:altinn:resource:ttd-altinn-events-automated-tests","subject":"urn:altinn:organization:identifier-no:311443755"}'

aspire logs wiremock-platform
```

The webhook receiver answers by path: `/webhooks/fail/...` gets 503 so the API retries, `/webhooks/unvalidated/...` rejects the validation event, and `/webhooks/slow/...` waits before it answers. See the [platform mocks](../src/Altinn.Platform.Events.Tools.PlatformMocks/README.md#webhooks).

Each step is in `events.trace_log`: `EndpointValidationSuccess`, `Registered`, `OutboundQueue` and `WebhookPostResponse`.

## Bruno

Select the `Aspire` environment in the `test/bruno` collection. On every start the app host writes `test/bruno/.env.Aspire` with `TOKEN_URL`, the token issuer's credentials, and `ALTINN_SLACK_WEBHOOK` pointing to the webhook receiver. Bruno builds that read `.env.<environment name>` files use it while `Aspire` is selected. Otherwise copy the values to your `.env`.

The requests under `Subscriptions` have their own endpoints (webhook.site). Change them to `https://localhost:5084/webhooks/ok/...` to see the events in `wiremock-platform`.

## Not included

* **Events.Functions** and its Storage Queue triggers. They are to be deleted in #1076.
* **Telemetry in the dashboard.** The API only exports to Azure Monitor. The dashboard shows its console logs, and the mocks' traces.
* **Use cluster**, the `kubectl port-forward` switch in the Profile and Notifications app hosts.
