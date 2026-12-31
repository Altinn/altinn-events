using System.Globalization;

using Altinn.Platform.Events.Tools.PlatformMocks.Configuration;

namespace Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

/// <summary>
/// How the webhook receiver answers a subscription's endpoint. It is read from the endpoint's URL, so each subscription has its own
/// behavior and the receiver needs no setup: the first path segment can be a shortcut (<c>fail</c>, <c>slow</c>, <c>unvalidated</c>),
/// and the query parameters set or override the rest.
/// </summary>
internal sealed record WebhookBehavior
{
    /// <summary>
    /// The status code of a fault. HTTP clients reject status codes below 100, as they would a broken response.
    /// </summary>
    internal const int InvalidStatus = 99;

    /// <summary>
    /// The status every event gets, unless a failure applies. 200 by default.
    /// </summary>
    public int Status { get; init; } = 200;

    /// <summary>
    /// The status the validation event gets. 200 by default, so the subscription is validated and the events are sent.
    /// </summary>
    public int ValidationStatus { get; init; } = 200;

    /// <summary>
    /// The least and most time to wait before answering an event. Equal for a fixed delay.
    /// </summary>
    public (int Min, int Max) DelayMilliseconds { get; init; }

    /// <summary>
    /// How many deliveries of each event fail before it gets <see cref="Status"/>.
    /// </summary>
    public int FailFirst { get; init; }

    /// <summary>
    /// The share of deliveries, from 0 to 1, that fail at random.
    /// </summary>
    public double FailRate { get; init; }

    /// <summary>
    /// The status a failed delivery gets.
    /// </summary>
    public int FailStatus { get; init; } = 503;

    /// <summary>
    /// The share of deliveries, from 0 to 1, that are held for <see cref="TimeoutSeconds"/>, so the sender times out.
    /// </summary>
    public double TimeoutRate { get; init; }

    /// <summary>
    /// How long a delivery that times out is held.
    /// </summary>
    public int TimeoutSeconds { get; init; }

    /// <summary>
    /// The share of deliveries, from 0 to 1, that get an answer the sender's HTTP client cannot read (status code 99), so it fails
    /// with an <c>HttpRequestException</c> as on a broken connection.
    /// </summary>
    public double FaultRate { get; init; }

    /// <summary>
    /// Makes the random choices repeatable: with a seed, the same event gets the same outcome on the same delivery attempt.
    /// </summary>
    public int? Seed { get; init; }

    /// <summary>
    /// Reads the behavior from the path after <c>/webhooks/</c> and the query parameters.
    /// </summary>
    /// <exception cref="FormatException">A parameter has a value that is not valid.</exception>
    public static WebhookBehavior Parse(string path, IReadOnlyDictionary<string, string> query, WebhooksMockSettings settings)
    {
        var behavior = new WebhookBehavior { TimeoutSeconds = settings.TimeoutSeconds };

        behavior = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() switch
        {
            "fail" => behavior with { Status = 503 },
            "slow" => behavior with { DelayMilliseconds = (settings.SlowSeconds * 1000, settings.SlowSeconds * 1000) },
            "unvalidated" => behavior with { ValidationStatus = 400 },
            _ => behavior,
        };

        foreach (var (name, value) in query)
        {
            behavior = name.ToLowerInvariant() switch
            {
                "status" => behavior with { Status = StatusCode(name, value) },
                "validationstatus" => behavior with { ValidationStatus = StatusCode(name, value) },
                "delay" => behavior with { DelayMilliseconds = Range(name, value) },
                "failfirst" => behavior with { FailFirst = NonNegative(name, value) },
                "failrate" => behavior with { FailRate = Rate(name, value) },
                "failstatus" => behavior with { FailStatus = StatusCode(name, value) },
                "timeoutrate" => behavior with { TimeoutRate = Rate(name, value) },
                "timeoutseconds" => behavior with { TimeoutSeconds = NonNegative(name, value) },
                "faultrate" => behavior with { FaultRate = Rate(name, value) },
                "seed" => behavior with { Seed = Integer(name, value) },

                // Other parameters are the subscriber's own, like a code or a key.
                _ => behavior,
            };
        }

        return behavior;
    }

    /// <summary>
    /// Decides the outcome of one delivery of an event.
    /// </summary>
    /// <param name="key">What identifies the event at this endpoint, so a seed gives each event its own sequence.</param>
    /// <param name="attempt">The number of this delivery of the event, from 1.</param>
    public WebhookOutcome Decide(string key, int attempt)
    {
        int roll = 0;
        double Next() => Seed is int seed ? Hash(seed, key, attempt, roll++) : Random.Shared.NextDouble();

        int delay = DelayMilliseconds.Max > DelayMilliseconds.Min
            ? DelayMilliseconds.Min + (int)(Next() * (DelayMilliseconds.Max - DelayMilliseconds.Min + 1))
            : DelayMilliseconds.Min;

        // Every roll is made, whatever the earlier ones gave, so a seed gives the same outcome when only one rate changes.
        bool failRoll = Next() < FailRate;
        bool timeoutRoll = Next() < TimeoutRate;
        bool faultRoll = Next() < FaultRate;

        if (faultRoll)
        {
            return new WebhookOutcome(WebhookOutcomeKind.Fault, InvalidStatus, delay);
        }

        if (timeoutRoll)
        {
            return new WebhookOutcome(WebhookOutcomeKind.Timeout, 200, delay + (TimeoutSeconds * 1000));
        }

        if (attempt <= FailFirst)
        {
            return new WebhookOutcome(WebhookOutcomeKind.FailFirst, FailStatus, delay);
        }

        if (failRoll)
        {
            return new WebhookOutcome(WebhookOutcomeKind.FailRate, FailStatus, delay);
        }

        return new WebhookOutcome(Status is >= 200 and < 300 ? WebhookOutcomeKind.Ok : WebhookOutcomeKind.Status, Status, delay);
    }

    // FNV-1a over the inputs, as a number in [0, 1). string.GetHashCode differs between processes.
    private static double Hash(int seed, string key, int attempt, int roll)
    {
        uint hash = 2166136261;
        foreach (char c in $"{seed}|{key}|{attempt}|{roll}")
        {
            hash = (hash ^ c) * 16777619;
        }

        // FNV-1a's low bits are poorly mixed for short inputs, so finish with a murmur3 mixer.
        hash ^= hash >> 16;
        hash *= 0x85ebca6b;
        hash ^= hash >> 13;
        hash *= 0xc2b2ae35;
        hash ^= hash >> 16;
        return hash / (double)uint.MaxValue * (1 - 1e-9);
    }

    private static int Integer(string name, string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            ? result
            : throw new FormatException($"{name} must be a whole number, not '{value}'.");
    }

    private static int NonNegative(string name, string value)
    {
        int result = Integer(name, value);
        return result >= 0 ? result : throw new FormatException($"{name} must be 0 or more, not '{value}'.");
    }

    private static int StatusCode(string name, string value)
    {
        int result = Integer(name, value);
        return result is >= 100 and <= 599 ? result : throw new FormatException($"{name} must be an HTTP status code, not '{value}'.");
    }

    private static double Rate(string name, string value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) && result is >= 0 and <= 1
            ? result
            : throw new FormatException($"{name} must be a number from 0 to 1, not '{value}'.");
    }

    private static (int Min, int Max) Range(string name, string value)
    {
        string[] parts = value.Split('-', 2);
        int min = NonNegative(name, parts[0]);
        int max = parts.Length == 2 ? NonNegative(name, parts[1]) : min;
        return max >= min ? (min, max) : throw new FormatException($"{name} must be milliseconds or a range like 500-3000, not '{value}'.");
    }
}

/// <summary>
/// Why a delivery got the answer it got.
/// </summary>
internal enum WebhookOutcomeKind
{
    Ok,
    Status,
    FailFirst,
    FailRate,
    Timeout,
    Fault,
    Validation,
}

/// <summary>
/// The answer to one delivery: its status, and how long to wait first.
/// </summary>
internal sealed record WebhookOutcome(WebhookOutcomeKind Kind, int Status, int DelayMilliseconds);
