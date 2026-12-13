using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Altinn.Platform.Events.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Altinn.Platform.Events.Extensions
{
    /// <summary>
    /// Enriches database spans with command hashes, selected SQL text, and parameters.
    /// </summary>
    public class DbEnricher : IDisposable
    {
        private static readonly MemoryCacheEntryOptions _cacheOptions = new()
        {
            SlidingExpiration = TimeSpan.FromHours(6)
        };

        private readonly ILogger<DbEnricher> _logger;
        private readonly PostgreSqlSettings _options;
        private readonly MemoryCache _sqlHashCache = new(new MemoryCacheOptions());
        private readonly object _cacheLock = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="DbEnricher"/> class.
        /// </summary>
        /// <param name="logger">Logger for SQL hash decoding messages.</param>
        /// <param name="options">Database telemetry settings.</param>
        public DbEnricher(ILogger<DbEnricher> logger, IOptions<PostgreSqlSettings> options)
        {
            _logger = logger;
            _options = options.Value;
        }

        /// <summary>
        /// Enriches a database activity using its command.
        /// </summary>
        /// <param name="activity">The database activity.</param>
        /// <param name="command">The executed command.</param>
        public void Enrich(Activity activity, NpgsqlCommand command)
        {
            if (command.Parameters.Count > 0)
            {
                var parameters = command.Parameters.Select((p, i) => new { Id = i, p.ParameterName, p.Value });
                activity.SetTag("Parameters", JsonSerializer.Serialize(parameters));
            }

            activity.SetTag("db.connection_id", null);
            activity.SetTag("db.connection_string", null);
            activity.SetTag("db.name", null);
            activity.SetTag("db.user", null);
            activity.SetTag("net.peer.ip", null);
            activity.SetTag("net.peer.name", null);
            activity.SetTag("net.transport", null);
            activity.SetTag("db.query.text", null);
            if (!string.IsNullOrEmpty(_options.TelemetryAlternateDbProviderName))
            {
                activity.SetTag("db.system.name", _options.TelemetryAlternateDbProviderName);
            }

            // Match Notifications' hash over the UTF-16 bytes of the command text.
            ulong hash = System.IO.Hashing.XxHash64.HashToUInt64(MemoryMarshal.AsBytes(command.CommandText.AsSpan()));
            bool firstHash;
            lock (_cacheLock)
            {
                firstHash = !_sqlHashCache.TryGetValue(hash, out _);
                if (firstHash)
                {
                    _sqlHashCache.Set(hash, 0, _cacheOptions);
                }
            }

            if (firstHash || _options.TelemetryAlwaysLogSqlText)
            {
                _logger.LogDebug("Enriching first observed SQL hash {DbHash}.", hash);
                if (firstHash)
                {
                    activity.SetCustomProperty("firsthash", true);
                }

                const int maxTags = 8;
                const int maxTagLength = 8192;
                var commandSpan = command.CommandText.AsSpan();
                for (int i = 0; i < maxTags; i++)
                {
                    int offset = i * maxTagLength;
                    string fragment = commandSpan.Slice(offset, Math.Min(maxTagLength, commandSpan.Length - offset)).ToString();
                    activity.SetTag($"db.statement{i}", fragment);
                    if (firstHash)
                    {
                        _logger.LogWarning("Db decode {Index} for {DbHash}: {CommandFragment}.", i, hash, fragment);
                    }

                    if (offset + maxTagLength >= commandSpan.Length)
                    {
                        break;
                    }
                }
            }

            activity.SetTag("db.hash", hash.ToString(CultureInfo.InvariantCulture));
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _sqlHashCache.Dispose();
        }
    }
}
