using System.Collections.Concurrent;
using System.Text.Json;

namespace Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

/// <summary>
/// Counts the deliveries of each event to each endpoint, and keeps the latest deliveries to each path so a test can check what
/// arrived. Kept in memory only, so it is empty after a restart.
/// </summary>
internal sealed class WebhookRecorder(int maxDeliveriesPerPath, int maxPaths)
{
    private readonly ConcurrentDictionary<string, int> _attempts = new();
    private readonly ConcurrentDictionary<string, PathLog> _paths = new();

    /// <summary>
    /// Counts a delivery of an event to a path, and returns which delivery it is, from 1.
    /// </summary>
    public int NextAttempt(string path, string eventKey)
    {
        // A load test sends many events. The counts are only needed while an event is being retried, so start over at the limit.
        if (_attempts.Count >= maxPaths * maxDeliveriesPerPath)
        {
            _attempts.Clear();
        }

        return _attempts.AddOrUpdate(path + "\n" + eventKey, 1, (_, attempt) => attempt + 1);
    }

    /// <summary>
    /// Keeps a delivery. Returns false when the path is new and the receiver already keeps <c>maxPaths</c> paths.
    /// </summary>
    public bool Record(string path, WebhookDelivery delivery)
    {
        if (!_paths.TryGetValue(path, out var log))
        {
            if (_paths.Count >= maxPaths)
            {
                return false;
            }

            log = _paths.GetOrAdd(path, _ => new PathLog());
        }

        lock (log)
        {
            log.Deliveries.Enqueue(delivery);
            log.Total++;
            while (log.Deliveries.Count > maxDeliveriesPerPath)
            {
                log.Deliveries.Dequeue();
            }
        }

        return true;
    }

    /// <summary>
    /// The deliveries kept for a path, oldest first, or none.
    /// </summary>
    public WebhookPathSummary? Get(string path)
    {
        if (!_paths.TryGetValue(path, out var log))
        {
            return null;
        }

        lock (log)
        {
            return new WebhookPathSummary(path, log.Total, [.. log.Deliveries]);
        }
    }

    /// <summary>
    /// Every path with deliveries, and how many each has had.
    /// </summary>
    public IReadOnlyList<WebhookPathCount> List()
    {
        return [.. _paths.Select(p =>
        {
            lock (p.Value)
            {
                return new WebhookPathCount(p.Key, p.Value.Total, p.Value.Deliveries.LastOrDefault()?.ReceivedAt);
            }
        }).OrderBy(p => p.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Forgets the deliveries to a path and to the paths under it, and their delivery counts. An empty path forgets everything.
    /// </summary>
    public int Clear(string path)
    {
        string prefix = path.TrimEnd('/') + "/";
        bool Matches(string p) => path.Length == 0 || p == path || p.StartsWith(prefix, StringComparison.Ordinal);

        int removed = 0;
        foreach (string key in _paths.Keys.Where(Matches))
        {
            removed += _paths.TryRemove(key, out _) ? 1 : 0;
        }

        foreach (string key in _attempts.Keys.Where(k => Matches(k[..k.IndexOf('\n')])))
        {
            _attempts.TryRemove(key, out _);
        }

        return removed;
    }

    private sealed class PathLog
    {
        public Queue<WebhookDelivery> Deliveries { get; } = new();

        public int Total { get; set; }
    }
}

/// <summary>
/// One request to the receiver, and how it was answered.
/// </summary>
internal sealed record WebhookDelivery(
    DateTimeOffset ReceivedAt,
    string? EventId,
    string? EventType,
    int Attempt,
    string Outcome,
    int Status,
    int DelayMilliseconds,
    string Query,
    JsonElement? Body);

/// <summary>
/// The deliveries kept for one path. <c>Total</c> also counts the ones that no longer are kept.
/// </summary>
internal sealed record WebhookPathSummary(string Path, int Total, IReadOnlyList<WebhookDelivery> Deliveries);

/// <summary>
/// How many deliveries a path has had, and when the last one came.
/// </summary>
internal sealed record WebhookPathCount(string Path, int Total, DateTimeOffset? LastReceivedAt);
