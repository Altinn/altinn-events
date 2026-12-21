# PlatformMocks

WireMock.Net servers for the Altinn platform APIs the Events API calls, and a webhook receiver to use as subscription endpoint. The [Aspire app host](../../aspire/README.md) starts them as `wiremock-platform`. Every request and response is logged with its body, under the caller's trace.

| System | Port | Endpoints |
| :--- | :--- | :--- |
| `register` | 5082 | `POST /register/api/v1/parties/lookup`, `POST /register/api/v2/internal/parties/query`, `POST /register/api/v2/internal/parties/main-units` |
| `authorization` | 5083 | `POST /authorization/api/v1/decision` |
| `webhooks` | 5084, https | `POST /webhooks/{path}?{behavior}`, and `GET`/`DELETE` to see and clear what arrived |

Each system has `Enabled` and `Port` under `PlatformMocksSettings:<System>`.

## Register

Every organisation and person exists.

* The parties in `KnownParties` keep their ids. `appsettings.json` has the ones from the Bruno test data, which are tt02 party ids.
* Other organisations get party id `500000000 + organisation number`, so a lookup by party id finds the organisation again.
* Other persons get a stable id made from the national identity number. A lookup by that party id finds them once they have been looked up by number.
* `MainUnits` maps a subunit's organisation number to its main unit's. Other organisations have no main unit.

## Authorization

Permits every request in a XACML multi-request, except when a subject attribute has a value in `DeniedSubjects`, e.g. a user id or an org code. Each result has the attributes the request marked with `IncludeInResult`, like the real PDP, since the API matches the results to consumers and events by them.

## Webhooks

A subscriber's endpoint. Serves https, since the API only accepts https subscription endpoints. `Webhooks:CertificatePath` and `CertificatePassword` point to a PKCS#12 file. The app host uses the exported ASP.NET Core development certificate.

Use `https://localhost:5084/webhooks/{any path}?{behavior}` as a subscription's endpoint. The URL decides how the receiver answers, so each subscription has its own behavior, and nothing needs to be set up first. That suits both deterministic tests (Bruno) and load tests with many subscriptions (k6).

| Request | What it does |
| :--- | :--- |
| `POST /webhooks/{path}?{behavior}` | Receives a delivery and answers as the URL says. 200 by default. |
| `GET /webhooks/{path}` | The latest deliveries to the path, oldest first, with how each was answered |
| `GET /webhooks` | The paths with deliveries, with the number of deliveries and the time of the last one |
| `DELETE /webhooks/{path}` | Forgets the deliveries to the path and the paths under it, and their delivery counts. `DELETE /webhooks` forgets everything. |

### Behavior

The query parameters below set the behavior. Other parameters, like a subscriber's own `code=`, are ignored. Parameters can be combined, e.g. `?failRate=0.1&delay=200-2000&seed=1`. A parameter with an invalid value gets 400 with the reason, also for the validation event, so the subscription is not validated.

| Parameter | Effect |
| :--- | :--- |
| `status=410` | Every event gets this status |
| `delay=2000` or `delay=500-3000` | Wait this many milliseconds, or a random number of them in the range, before answering |
| `failFirst=2` | The first 2 deliveries of each event get `failStatus`, then it gets `status`. Deliveries are counted per event id and path. |
| `failRate=0.2` | 20 % of the deliveries get `failStatus`, at random |
| `failStatus=500` | The status of a failed delivery. 503 by default. |
| `timeoutRate=0.05` | 5 % of the deliveries are held for `timeoutSeconds` before 200, so the sender times out |
| `timeoutSeconds=60` | How long a delivery that times out is held. `Webhooks:TimeoutSeconds` (310) by default, longer than the webhook timeout of both the API (45 s) and Events.Functions (300 s) |
| `faultRate=0.05` | 5 % of the deliveries get an answer the sender cannot read (status code 99), so its HTTP client fails with an `HttpRequestException`, as on a broken connection |
| `validationStatus=400` | The status the validation event (`platform.events.validatesubscription`) gets. 200 by default. |
| `seed=42` | Makes the random choices repeatable: the same event gets the same outcome on the same attempt at the same path |

Only `validationStatus` applies to the validation event, so a subscription is validated, and its events are sent, whatever the rest of the behavior is.

When an event gets more than one outcome, a fault comes first, then a timeout, then `failFirst`, then `failRate`, then `status`.

The first path segment can be a shortcut, which the query can override:

| Path | Same as |
| :--- | :--- |
| `/webhooks/fail/...` | `status=503` |
| `/webhooks/slow/...` | `delay=` `Webhooks:SlowSeconds` (10) seconds |
| `/webhooks/unvalidated/...` | `validationStatus=400`, so the subscription is never validated |

### Checking what arrived

`GET /webhooks/{path}` (without the query) returns the latest `Webhooks:MaxDeliveriesPerPath` (100) deliveries to the path, and `total` counts all of them:

```json
{
  "path": "bruno/0f8e...",
  "total": 3,
  "deliveries": [
    { "receivedAt": "...", "eventId": "...", "eventType": "automated.test.created", "attempt": 1, "outcome": "failFirst", "status": 503, "delayMilliseconds": 0, "query": "failFirst=2", "body": { "id": "...", "specversion": "1.0" } }
  ]
}
```

`outcome` is `ok`, `status`, `failFirst`, `failRate`, `timeout`, `fault`, `validation` or `invalid`. A test can use a new path for each run, e.g. with a GUID, so it starts from empty counts without clearing anything. The [Bruno folder `Webhook receiver`](../../../test/bruno/Webhook%20receiver) does this: it subscribes with `?failFirst=2`, publishes an event, and checks that it was delivered on the third attempt.

The receiver keeps deliveries for up to `Webhooks:MaxPaths` (10 000) paths. Deliveries to more paths are answered but not kept, until some are cleared. Everything is kept in memory only, so it is gone when the mocks restart.

### Logs

Each delivery is logged with the fields `WebhookPath`, `EventType`, `EventId`, `Attempt`, `Outcome`, `StatusCode` and `DelayMs`, so the dashboard's structured logs can be filtered by them, e.g. to count the outcomes after a load test. As for the other mocks, the request and response with their bodies are also logged under the sender's trace.

### Metrics

When the mocks run in the Aspire app host, the receiver exports two metrics with OpenTelemetry, from the meter `Altinn.Platform.Events.Tools.PlatformMocks.Webhooks`. They are under **Metrics** for `wiremock-platform` in the dashboard.

| Metric | What it measures |
| :--- | :--- |
| `webhook.deliveries` | The number of deliveries |
| `webhook.delay` | How long the receiver waited before it answered, in seconds |

Both have these tags, so a load test's deliveries can be split by outcome, status and retry:

| Tag | Value |
| :--- | :--- |
| `webhook.group` | The first segment of the path, e.g. `k6-run-42` for `/webhooks/k6-run-42/subscriber-7`. Use it to tell test runs apart. The rest of the path is left out, so a test with many subscriptions does not make a time series for each. |
| `webhook.outcome` | `ok`, `status`, `failFirst`, `failRate`, `timeout`, `fault`, `validation` or `invalid`, as in `GET /webhooks/{path}` |
| `http.response.status_code` | The status the delivery got |
| `webhook.retry` | `true` from the second delivery of an event on |
| `event.type` | The event's `type` |

The delay is the one the behavior chose. The time the sender waited also includes the network and the receiver's own work.
