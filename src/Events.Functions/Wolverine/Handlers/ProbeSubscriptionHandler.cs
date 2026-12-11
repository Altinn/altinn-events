using System.Text;

using Altinn.Platform.Events.Functions.Configuration;
using Altinn.Platform.Events.Functions.Wolverine.Commands;
using Altinn.Platform.Events.Functions.Wolverine.Extensions;
using Altinn.Platform.Events.Functions.Wolverine.Models;
using Altinn.Platform.Events.Models;

using Microsoft.Extensions.Options;

using Wolverine.Attributes;

namespace Altinn.Platform.Events.Functions.Wolverine.Handlers;

/// <summary>
/// Wolverine handler that posts a subscription validation event to a subscriber endpoint and logs the
/// outcome. It is read-only: it never marks the subscription valid, never reports back to the Events API
/// and never throws, so a failing endpoint is not retried or dead-lettered.
/// Whether the request carries a bearer token is decided by the <c>SendBearerToken</c> setting, which
/// selects the http client registered in <c>AddSubscriptionProbeHttpClient</c>.
/// </summary>
[WolverineHandler]
public class ProbeSubscriptionHandler
{
    /// <summary>Name of the named <see cref="HttpClient"/> used by this handler.</summary>
    public const string HttpClientName = nameof(ProbeSubscriptionHandler);

    private readonly HttpClient _client;
    private readonly PlatformSettings _platformSettings;
    private readonly SubscriptionProbeSettings _probeSettings;
    private readonly ILogger<ProbeSubscriptionHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProbeSubscriptionHandler"/> class. Takes
    /// <see cref="IHttpClientFactory"/> rather than a typed client for the same Wolverine code
    /// generation reason as <c>AsbWebhookService</c>.
    /// </summary>
    public ProbeSubscriptionHandler(
        IHttpClientFactory httpClientFactory,
        IOptions<PlatformSettings> platformSettings,
        IOptions<SubscriptionProbeSettings> probeSettings,
        ILogger<ProbeSubscriptionHandler> logger)
    {
        _probeSettings = probeSettings.Value;
        _platformSettings = platformSettings.Value;
        _logger = logger;
        _client = httpClientFactory.CreateClient(HttpClientName);
        _client.Timeout = TimeSpan.FromSeconds(_probeSettings.RequestTimeoutSeconds);
    }

    /// <summary>
    /// Handles the <see cref="ProbeSubscriptionCommand"/> by posting a validation event to the
    /// subscription endpoint and logging the result.
    /// </summary>
    public async Task Handle(ProbeSubscriptionCommand message, CancellationToken cancellationToken)
    {
        Subscription subscription = message.Subscription;

        try
        {
            CloudEventEnvelope envelope = ValidationEventHandler.CreateValidateEvent(subscription, _platformSettings);
            using StringContent content = new(envelope.CloudEvent!.Serialize(), Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await _client.PostAsync(subscription.EndPoint, content, cancellationToken);

            LogResult(subscription, response.IsSuccessStatusCode, (int)response.StatusCode, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogResult(subscription, false, null, e.GetType().Name);
        }
    }

    // Only the host is logged: the full endpoint may carry a secret in its path or query string.
    private void LogResult(Subscription subscription, bool success, int? statusCode, string? error)
    {
        const string template = "SubscriptionProbe result: SubscriptionId={SubscriptionId} Host={Host} BearerTokenEnabled={BearerTokenEnabled} Success={Success} StatusCode={StatusCode} Error={Error}";

        _logger.Log(
            success ? LogLevel.Information : LogLevel.Warning,
            template,
            subscription.Id,
            subscription.EndPoint.Host,
            _probeSettings.SendBearerToken,
            success,
            statusCode,
            error);
    }
}
