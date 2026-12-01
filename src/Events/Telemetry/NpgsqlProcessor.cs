using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using Altinn.Platform.Events.Configuration;
using OpenTelemetry;

namespace Altinn.Platform.Events.Telemetry
{
    /// <summary>
    /// Suppresses short repeated database spans and aggregates database statistics on root activities.
    /// </summary>
    /// <param name="postgreSqlSettings">Database telemetry settings.</param>
    public class NpgsqlProcessor(PostgreSqlSettings postgreSqlSettings) : BaseProcessor<Activity>
    {
        private const string _dbStatsBaggagePrefix = "npgsql.processor.hash.";

        /// <summary>
        /// Processes completed database spans and root activities before export.
        /// </summary>
        /// <param name="data">The completed activity.</param>
        public override void OnEnd(Activity data)
        {
            if (IsNpgsqlActivity(data))
            {
                var minimumDuration = TimeSpan.FromMilliseconds(postgreSqlSettings.TelemetryMinDurationMs);
                bool isFirstHash = data.GetCustomProperty("firsthash") is true;
                if (data.Duration < minimumDuration && !isFirstHash)
                {
                    data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
                }

                data.SetCustomProperty("firsthash", null);

                if (data.Duration < minimumDuration && !postgreSqlSettings.TelemetryAlwaysLogSqlText && !postgreSqlSettings.TelemetryAlwaysLogSqlParameters)
                {
                    data.SetTag("db.command.parameters", null);
                    data.SetTag("Parameters", null);
                }

                Activity parent = data.Parent;
                while (parent != null && !IsRequestDbOwner(parent))
                {
                    parent = parent.Parent;
                }

                string hash = data.GetTagItem("db.hash")?.ToString();
                if (parent != null && !string.IsNullOrEmpty(hash))
                {
                    string key = $"{_dbStatsBaggagePrefix}{Guid.CreateVersion7()}";
                    if (postgreSqlSettings.TelemetryAlwaysLogSqlParameters && data.GetTagItem("Parameters") is string parameters)
                    {
                        // Parameter values must not propagate to outgoing requests via baggage.
                        parent.SetCustomProperty(key, parameters);
                    }

                    parent.SetBaggage(key, $"{hash}:{data.Duration.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}");
                }
            }

            if (IsRequestDbOwner(data))
            {
                StringBuilder entries = new();
                long totalDuration = 0;
                var stats = data.Baggage
                    .Where(b => b.Key.StartsWith(_dbStatsBaggagePrefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(b => b.Key)
                    .ToList();

                foreach (var entry in stats)
                {
                    if (entries.Length > 0)
                    {
                        entries.Append(';');
                    }

                    entries.Append(entry.Value);
                    if (postgreSqlSettings.TelemetryAlwaysLogSqlParameters && data.GetCustomProperty(entry.Key) is string parameters)
                    {
                        entries.Append('#').Append(parameters);
                    }

                    string[] parts = entry.Value?.Split(':');
                    if (parts?.Length == 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long duration))
                    {
                        totalDuration += duration;
                    }

                    data.SetBaggage(entry.Key, null);
                    data.SetCustomProperty(entry.Key, null);
                }

                if (stats.Count > 0)
                {
                    string value = $"Count: {stats.Count}, tot dur: {totalDuration:N0}ms, avg dur: {totalDuration / stats.Count:N0}ms," +
                                   $" hashes:duration:{(postgreSqlSettings.TelemetryAlwaysLogSqlParameters ? "#params" : null)} {entries}";
                    data.SetTag("db.stats", value);
                }
            }
        }

        private static bool IsRequestDbOwner(Activity activity)
        {
            return activity.Kind != ActivityKind.Client && activity.Parent == null;
        }

        private static bool IsNpgsqlActivity(Activity activity)
        {
            return activity.Source.Name.Equals("Npgsql", StringComparison.OrdinalIgnoreCase) ||
                   activity.OperationName.Contains("postgresql", StringComparison.OrdinalIgnoreCase);
        }
    }
}
