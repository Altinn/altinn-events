using System.Text.Json;

using Altinn.Platform.Events.Tools.PlatformMocks.Configuration;
using Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

using Microsoft.Extensions.Logging;

using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;

namespace Altinn.Platform.Events.Tools.PlatformMocks.Mocks;

/// <summary>
/// A subscriber's webhook. Use <c>https://localhost:{port}/webhooks/{anything}?{behavior}</c> as a subscription's endpoint. The URL
/// decides how the receiver answers (see <see cref="WebhookBehavior"/>), so each subscription can have its own, and the receiver needs no
/// setup:
/// <list type="bullet">
/// <item><c>POST /webhooks/...</c> receives a delivery and answers as the URL says. 200 by default.</item>
/// <item><c>GET /webhooks/{path}</c> returns the latest deliveries to the path, so a test can check what arrived.</item>
/// <item><c>GET /webhooks</c> lists the paths with deliveries.</item>
/// <item><c>DELETE /webhooks/{path}</c> forgets the deliveries to the path and the paths under it. <c>DELETE /webhooks</c> forgets all.</item>
/// </list>
/// </summary>
internal sealed class WebhooksMock(WebhooksMockSettings settings, ILogger logger) : IPlatformMock
{
    internal const string ValidationEventType = "platform.events.validatesubscription";

    private const string Prefix = "/webhooks";

    private readonly WebhookRecorder _recorder = new(settings.MaxDeliveriesPerPath, settings.MaxPaths);
    private int _pathLimitWarned;

    public string System => "webhooks";

    public void AddMappings(WireMockServer server)
    {
        server
            .Given(Request.Create().WithPath(Prefix + "*").UsingAnyMethod())
            .RespondWith(Response.Create().WithCallback(HandleAsync));
    }

    private async Task<IResponseMessage> HandleAsync(IRequestMessage request)
    {
        string? path = RelativePath(request.Path);
        if (path is null)
        {
            return Json(404, new { error = "Not a webhook path." });
        }

        switch (request.Method.ToUpperInvariant())
        {
            case "POST":
            case "PUT":
                return await ReceiveAsync(request, path);
            case "GET" when path.Length == 0:
                return Json(200, _recorder.List());
            case "GET":
                return _recorder.Get(path) is { } summary
                    ? Json(200, summary)
                    : Json(200, new WebhookPathSummary(path, 0, []));
            case "DELETE":
                return Json(200, new { cleared = _recorder.Clear(path) });
            default:
                return Json(405, new { error = $"{request.Method} is not supported." });
        }
    }

    private async Task<IResponseMessage> ReceiveAsync(IRequestMessage request, string path)
    {
        var query = (request.Query ?? new Dictionary<string, WireMockList<string>>())
            .ToDictionary(q => q.Key, q => q.Value.LastOrDefault() ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        string queryText = request.RawQuery?.TrimStart('?') ?? string.Empty;

        JsonElement? body = ReadJson(request.Body);
        string? eventId = Property(body, "id");
        string? eventType = Property(body, "type");
        bool validation = eventType == ValidationEventType;

        WebhookBehavior behavior;
        try
        {
            behavior = WebhookBehavior.Parse(path, query, settings);
        }
        catch (FormatException e)
        {
            logger.LogWarning("Webhook {WebhookPath} has an invalid endpoint: {Error}", path, e.Message);
            Record(path, new WebhookDelivery(request.DateTime, eventId, eventType, 0, "invalid", 400, 0, queryText, body));
            WebhookMetrics.Record(path, eventType, 1, "invalid", 400, 0);
            return Json(400, new { error = e.Message });
        }

        // The deliveries of one event are counted by its id. Without one, every request is a first delivery.
        int attempt = _recorder.NextAttempt(path + (validation ? "#validation" : string.Empty), eventId ?? Guid.NewGuid().ToString());

        WebhookOutcome outcome = validation
            ? new WebhookOutcome(WebhookOutcomeKind.Validation, behavior.ValidationStatus, 0)
            : behavior.Decide(path + "\n" + eventId, attempt);

        Record(path, new WebhookDelivery(
            request.DateTime,
            eventId,
            eventType,
            attempt,
            Name(outcome.Kind),
            outcome.Status,
            outcome.DelayMilliseconds,
            queryText,
            body));

        WebhookMetrics.Record(path, eventType, attempt, Name(outcome.Kind), outcome.Status, outcome.DelayMilliseconds);

        logger.LogInformation(
            "Webhook {WebhookPath} {EventType} {EventId} attempt {Attempt}: {Outcome} {StatusCode} after {DelayMs} ms",
            path,
            eventType,
            eventId,
            attempt,
            Name(outcome.Kind),
            outcome.Status,
            outcome.DelayMilliseconds);

        if (outcome.DelayMilliseconds > 0)
        {
            await Task.Delay(outcome.DelayMilliseconds);
        }

        // WireMock's own faults leave the request hanging or answer 200 with a garbled body, which HTTP clients accept. A status
        // code below 100 is rejected by the client, so the sender sees the same HttpRequestException as on a broken connection.
        return outcome.Status is >= 200 and < 300 || outcome.Kind == WebhookOutcomeKind.Fault
            ? new ResponseMessage { StatusCode = outcome.Status }
            : Text(outcome.Status, $"The webhook mock answers {outcome.Status} on purpose ({Name(outcome.Kind)}).");
    }

    private void Record(string path, WebhookDelivery delivery)
    {
        if (!_recorder.Record(path, delivery) && Interlocked.Exchange(ref _pathLimitWarned, 1) == 0)
        {
            logger.LogWarning(
                "The webhook receiver keeps deliveries for {MaxPaths} paths, and no more are kept until some are cleared with DELETE /webhooks",
                settings.MaxPaths);
        }
    }

    // "/webhooks/ok/a" is "ok/a", "/webhooks" and "/webhooks/" are "". Null when the path only starts with the same letters.
    private static string? RelativePath(string requestPath)
    {
        if (!requestPath.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string rest = requestPath[Prefix.Length..];
        return rest.Length == 0 || rest[0] == '/' ? rest.Trim('/') : null;
    }

    private static JsonElement? ReadJson(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(body);
        }
    }

    private static string? Property(JsonElement? body, string name)
    {
        return body is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string Name<T>(T value)
        where T : struct, Enum
    {
        string name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static ResponseMessage Json(int status, object value)
    {
        var response = new ResponseMessage
        {
            StatusCode = status,
            BodyData = new BodyData { DetectedBodyType = BodyType.String, BodyAsString = MockJson.Write(value) },
        };
        response.AddHeader("Content-Type", "application/json");
        return response;
    }

    private static ResponseMessage Text(int status, string text)
    {
        var response = new ResponseMessage
        {
            StatusCode = status,
            BodyData = new BodyData { DetectedBodyType = BodyType.String, BodyAsString = text },
        };
        response.AddHeader("Content-Type", "text/plain");
        return response;
    }
}
