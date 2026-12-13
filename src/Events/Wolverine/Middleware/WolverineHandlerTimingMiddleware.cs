using System;
using System.Diagnostics;
using System.Globalization;

using Wolverine;

namespace Altinn.Platform.Events.Wolverine.Middleware;

/// <summary>
/// Measures handler execution time and adds it to the current activity.
/// </summary>
public static class WolverineHandlerTimingMiddleware
{
    private const string StartedAtHeader = "wolverine-handler-started-at";

    /// <summary>
    /// Records the handler start time on the envelope.
    /// </summary>
    /// <param name="envelope">The current envelope.</param>
    public static void Before(Envelope envelope)
    {
        envelope.Headers[StartedAtHeader] = Stopwatch.GetTimestamp().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Adds the handler duration to the current activity.
    /// </summary>
    /// <param name="envelope">The current envelope.</param>
    public static void After(Envelope envelope)
    {
        Activity activity = Activity.Current;
        if (activity is null)
        {
            return;
        }

        if (!envelope.Headers.TryGetValue(StartedAtHeader, out string startedAtString)
            || !long.TryParse(startedAtString, NumberStyles.None, CultureInfo.InvariantCulture, out long startedAt))
        {
            return;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);
        activity.SetTag("handle.duration.ms", (int)elapsed.TotalMilliseconds);
        envelope.Headers.Remove(StartedAtHeader);
    }
}
