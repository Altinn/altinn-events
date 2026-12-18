using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

/// <summary>
/// Metrics for the deliveries to the webhook receiver, exported with OpenTelemetry when the mocks run in the Aspire app host.
/// </summary>
/// <remarks>
/// The tags are kept to a small set of values, so a load test with many subscriptions does not make a time series for each. That is
/// why the path is reduced to its first segment, the group. Use the first segment to tell test runs apart, e.g. <c>k6-run-42/...</c>.
/// </remarks>
internal static class WebhookMetrics
{
    internal const string MeterName = "Altinn.Platform.Events.Tools.PlatformMocks.Webhooks";

    internal const string DeliveriesName = "webhook.deliveries";
    internal const string DelayName = "webhook.delay";

    internal const string GroupTag = "webhook.group";
    internal const string OutcomeTag = "webhook.outcome";
    internal const string RetryTag = "webhook.retry";
    internal const string EventTypeTag = "event.type";
    internal const string StatusCodeTag = "http.response.status_code";

    private static readonly Meter _meter = new(MeterName);

    private static readonly Counter<long> _deliveries = _meter.CreateCounter<long>(
        DeliveriesName,
        "{delivery}",
        "Deliveries to the webhook receiver, by how they were answered");

    // The delays go from none to the timeouts of more than 5 minutes.
    private static readonly Histogram<double> _delay = _meter.CreateHistogram(
        DelayName,
        "s",
        "How long the webhook receiver waited before it answered a delivery",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600] });

    /// <summary>
    /// Counts a delivery and records its delay.
    /// </summary>
    internal static void Record(string path, string? eventType, int attempt, string outcome, int status, int delayMilliseconds)
    {
        var tags = new TagList
        {
            { GroupTag, Group(path) },
            { EventTypeTag, eventType ?? "unknown" },
            { OutcomeTag, outcome },
            { StatusCodeTag, status },
            { RetryTag, attempt > 1 },
        };

        _deliveries.Add(1, tags);
        _delay.Record(delayMilliseconds / 1000.0, tags);
    }

    /// <summary>
    /// The first segment of the path, or <c>(root)</c> for deliveries to <c>/webhooks</c> itself.
    /// </summary>
    internal static string Group(string path)
    {
        int slash = path.IndexOf('/');
        string group = slash < 0 ? path : path[..slash];
        return group.Length == 0 ? "(root)" : group;
    }
}
