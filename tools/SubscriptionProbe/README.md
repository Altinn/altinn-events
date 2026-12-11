# SubscriptionProbe

Console tool that tests whether existing subscription endpoints still accept the subscription validation event when it carries a Maskinporten bearer token. Used to find out whether authentication can be turned on for webhook delivery without subscribers rejecting calls (see issue #1203).

Requires the .NET 11.0 SDK (11.0.100 or later, as specified in the repository's `global.json`).

## How it works

Many subscribers have allowlisted only the Events function app's outbound IP, so the request itself must be sent from the function app. This tool therefore only reads the **validated** subscriptions from the Events database and sends one `ProbeSubscriptionCommand` per subscription to the probe Service Bus queue. The function app's `ProbeSubscriptionHandler` posts the validation event to each endpoint and logs the result. It is read-only: it doesn't mark subscriptions valid, report back to the Events API, or retry failures.

Because only already validated subscriptions are probed, the endpoint has accepted a validation event without an Authorization header before, so the header is the only new variable.

## Function app settings

| Setting | Purpose |
| --- | --- |
| `WolverineSettings:EnableProbeListener` | Enables the listener on the probe queue (`altinn.events.subscription.probe`). Only takes effect when `EnableOutboundListener` or `EnableValidationListener` is also enabled, as those configure the Service Bus transport. |
| `SubscriptionProbe:SendBearerToken` | `false` sends the probe without a token, `true` adds a Maskinporten bearer token. Requires `EventsWebhookClient:MaskinportenSettings`. Restart the app after changing it. |
| `SubscriptionProbe:RequestTimeoutSeconds` | Request timeout, default 30. |

## Procedure

1. Enable the probe listener on the function app with `SubscriptionProbe:SendBearerToken` = `false`.
2. Run the tool (below) and wait for the queue to drain.
3. Set `SubscriptionProbe:SendBearerToken` = `true`, restart the function app, and run the tool again.
4. In Application Insights, look for failed probes (logged at `Warning`) from the run with the token enabled. Only failures are recorded; successful probes are logged at `Information` and are not captured by default.

Any non-2xx response counts as a failed call. A subscription that fails with the token enabled will break if authentication is enabled.

```
traces
| where message startswith "SubscriptionProbe result"
| project timestamp, SubscriptionId = tostring(customDimensions.SubscriptionId), Host = tostring(customDimensions.Host),
          BearerTokenEnabled = tostring(customDimensions.BearerTokenEnabled), Success = tostring(customDimensions.Success),
          StatusCode = tostring(customDimensions.StatusCode), Error = tostring(customDimensions.Error)
```

The probe's own log line contains only the endpoint host, since an endpoint URL may contain a secret. Use the subscription id to look up the full endpoint. Note that Application Insights dependency telemetry for the outbound HTTP calls may still record the full request URL, including path and query, in the `dependencies` table, so restrict access to that workspace accordingly.

## Configuration

Settings are needed, via user secrets (from the project directory):

```
dotnet user-secrets set "EventsDbSettings:ConnectionString" "<postgresql connection string>"
dotnet user-secrets set "ServiceBusSettings:ConnectionString" "<service bus connection string>"
```

The defaults in `appsettings.json` are placeholders: the database password is the literal `{0}`, and the Service Bus key is `SAS_KEY_VALUE`. Override both connection strings as above for your environment. The probe queue is not defined in the Service Bus emulator config (`emulator/config.json`), so point the tool at a Service Bus namespace where `altinn.events.subscription.probe` exists, or add the queue to the emulator config yourself. `ServiceBusSettings:ProbeQueueName` defaults to `altinn.events.subscription.probe`.

## Running

```
dotnet run -- [--limit <n>] [--dry-run]
```

- `--limit <n>` only probes the first `n` validated subscriptions (by id). Handy for a trial run.
- `--dry-run` lists the subscriptions that would be probed without sending anything. It doesn't need Service Bus access.
