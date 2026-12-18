# Aspire app host

Runs the Events API locally from one command, with everything it calls running as local containers or mocks, so nothing needs at22, Azure or secrets. Logs and resources are in the Aspire dashboard.

The same idea as the app hosts in altinn-profile and altinn-notifications (`tools/aspire` in both).

## Prerequisites

* [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
* [Aspire CLI](https://aspire.dev/get-started/install-cli/) 17 or later. Update with `aspire update --self`.
* Docker or [Podman](https://podman.io/). Aspire uses whichever is running, or the one in `ASPIRE_CONTAINER_RUNTIME`.
* [Azure Functions Core Tools](https://learn.microsoft.com/azure/azure-functions/functions-run-local#install-the-azure-functions-core-tools) 4.17 or later (`func`), which Aspire runs Events.Functions with. On Windows: `winget install Microsoft.Azure.FunctionsCoreTools`. Not needed when both listeners run in the API, see [Where the listeners run](#where-the-listeners-run).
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
| `functions` | `src/Events.Functions`, run with the Functions Core Tools, with the outbound and validation listeners | Aspire's choice |
| `functions-storage` | Azurite, the Functions host's storage (`AzureWebJobsStorage`) and the retry queue | Aspire's choice |
| `postgres` | PostgreSQL (Aspire's default image) with `platform_events_admin`/`platform_events` and `eventsdb`. The API runs the migrations when it starts. | 5440 |
| `servicebus` | The Service Bus emulator with the queues in [`emulator/config.json`](../../emulator/config.json), and its SQL Server (`servicebus-mssql`) | 5673 |
| `keyvault` | [Lowkey Vault](https://github.com/nagyesta/lowkey-vault) in place of Azure Key Vault | 5085 (https), 5086 (token) |
| `mock-auth` | The [mock token issuer](../src/Altinn.Platform.Events.Tools.MockAuth/README.md) the API trusts | 5081 |
| `wiremock-platform` | The [platform mocks](../src/Altinn.Platform.Events.Tools.PlatformMocks/README.md): Register, Authorization (PDP) and a webhook receiver | 5082, 5083, 5084 (https) |

* `postgres` and `servicebus` are persistent containers bound to 127.0.0.1. They keep running, with their data, when the app host stops. They have their own names and ports, so they run next to `emulator/docker-compose.yaml` and the emulators of other repositories.
* The API waits until the containers are healthy and the mocks have started.
* The API's **Run tests** and **Run integration tests** commands run `test/Altinn.Platform.Events.Tests` and `test/Altinn.Platform.Events.IntegrationTests`. `functions` has one for `test/Altinn.Platform.Events.Functions.Tests`, and `wiremock-platform` one for `tools/Altinn.Platform.Events.Tools.slnx`.
* When a file under `src/Events` or `src/Events.Functions` changes, the dashboard offers to rebuild the API or Functions.

### Where the listeners run

The API publishes to Service Bus and runs the registration listener. In the cluster, the outbound and subscription validation listeners run in Events.Functions today, and move to the API once subscribers have whitelisted the API's IP (#1076). The app host does the same by default, and `Listeners:Outbound` and `Listeners:Validation` move them:

| Value | Listener runs in |
| :--- | :--- |
| `Functions` (default) | Events.Functions, as in the cluster today |
| `Api` | The API, as after #1076 |

With both set to `Api`, Events.Functions and Azurite are not started, and the Core Tools are not needed.

The flow is: `POST /events` → `altinn.events.register` → stored → `altinn.events.outbound` → webhook. A new subscription goes through `altinn.events.subscription.validation`: the validation event is sent to the endpoint, and the subscription is marked as validated (by Functions through `PUT /subscriptions/validate/{id}` with a platform access token, or by the API itself).

Nothing in the flow uses Storage Queues. The publishers use Service Bus by default, and the background processor sends to `altinn.events.outbound`. Azurite is only there because the Functions host needs storage, and Functions still sends retries of its legacy queue triggers to Queue Storage. Those triggers (`EventsRegistration`, `EventsOutbound`, `SubscriptionValidation`) are turned off.

### Key Vault

The API needs a vault even locally: `Altinn.Common.AccessToken` builds its Key Vault client for every authorized request and fails without `kvSetting:SecretUri`. Lowkey Vault runs at `https://events.dev.localhost:5085/`:

* The Key Vault SDK only talks to a vault whose host ends with the resource in the vault's auth challenge. Lowkey answers `dev.localhost`, and the development certificate covers `*.dev.localhost`. .NET resolves `*.localhost` to 127.0.0.1 itself.
* `IDENTITY_ENDPOINT` and `IDENTITY_HEADER` make the API's `DefaultAzureCredential` get its token from Lowkey.
* The app host puts `platform-access-token-public-cert` and `ttd-access-token-public-cert` in the vault, the public part of the test certificates in `test/Altinn.Platform.Events.Tests`. `mock-auth` signs platform access tokens with the same certificates, so app events and the other endpoints that take a `PlatformAccessToken` work.
* It also imports `platform-access-token-private-cert`, the private key of the same `platform` certificate, which Events.Functions signs its calls to the API with.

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
| `Listeners:Outbound`, `Listeners:Validation` | `Functions` | Where the listeners run, `Functions` or `Api`. See [Where the listeners run](#where-the-listeners-run). |
| `Api:SubscriptionCachingLifetimeInSeconds` | `5` | How long the API caches subscriptions. It is an hour in the API's own settings, which would hide a new subscription from the next event. |
| `Postgres:Port` | `5440` | Host port for the database. The containers are persistent and named after the checkout, so the app host in a second worktree needs other ports for `Postgres:Port` and `ServiceBus:Port` (and its own `Postgres:Volume`) while the first one's containers run. |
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

The endpoint's URL tells the webhook receiver how to answer, e.g. `?failFirst=2` to fail each event twice before it is delivered, `?failRate=0.1&delay=200-2000` for random failures and slow answers in a load test, or `?faultRate=0.05` for broken responses. `curl -k https://localhost:5084/webhooks/demo` shows what arrived at `/webhooks/demo` and how each delivery was answered, and the **Webhook deliveries** link on `wiremock-platform` lists the paths. The dashboard's metrics for `wiremock-platform` count the deliveries by outcome and status (`webhook.deliveries`) and show the delays (`webhook.delay`). See the [platform mocks](../src/Altinn.Platform.Events.Tools.PlatformMocks/README.md#webhooks).

Each step is in `events.trace_log`: `EndpointValidationSuccess`, `Registered`, `OutboundQueue` and `WebhookPostResponse`.

## Bruno

Select the `Aspire` environment in the `test/bruno` collection. On every start the app host writes `test/bruno/.env.Aspire` with `TOKEN_URL`, the token issuer's credentials, and `ALTINN_SLACK_WEBHOOK` pointing to the webhook receiver. Bruno builds that read `.env.<environment name>` files use it while `Aspire` is selected. Otherwise copy the values to your `.env`.

Two folders run against the stack only, with the webhook receiver as subscriber, and check what arrived with `GET` on the subscription's path:

* `End to end` runs the whole flow, from subscription to delivery and search. It subscribes as ttd to a main unit with its subunits, as ttd to app events from `ttd/apps-test`, and as a person to themselves, and checks that each subscription gets its own event and no other. It also deletes a subscription and checks that it gets no events, searches for the generic and the app events, and deletes its subscriptions at the end. It takes about a minute, since search only finds events registered more than 30 seconds ago.
* `Webhook receiver` subscribes with `{{WebhookReceiverUrl}}/bruno/<new path>?failFirst=2`, publishes an event, and checks that the event failed twice and was delivered on the third attempt.

Bruno 2.12 and later trust the certificates the operating system trusts, so the receiver's https works once the development certificate is trusted (`dotnet dev-certs https --trust`). Older versions need SSL verification turned off in Bruno's settings, or `--insecure` for the CLI.

The requests under `Subscriptions` have their own endpoints (webhook.site). Change them to `https://localhost:5084/webhooks/...` to see the events in `wiremock-platform`.

## Not included

* **The legacy Storage Queue triggers** in Events.Functions. They are turned off, since nothing sends to those queues.
* **Telemetry in the dashboard.** The API and Functions only export to Azure Monitor. The dashboard shows their console logs, and the mocks' logs, traces and metrics.
* **Use cluster**, the `kubectl port-forward` switch in the Profile and Notifications app hosts.
