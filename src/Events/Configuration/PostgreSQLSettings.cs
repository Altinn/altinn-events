namespace Altinn.Platform.Events.Configuration
{
    /// <summary>
    /// Settings for Postgres database
    /// </summary>
    public class PostgreSqlSettings
    {
        /// <summary>
        /// Connection string for the postgres db
        /// </summary>
        public string ConnectionString { get; set; }

        /// <summary>
        /// Password for app user for the postgres db
        /// </summary>
        public string EventsDbPwd { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether Npgsql logs parameter values.
        /// </summary>
        public bool LogParameters { get; set; } = false;

        /// <summary>
        /// Minimum duration, in milliseconds, for repeated non-error SQL commands to be recorded in telemetry.
        /// </summary>
        public int TelemetryMinDurationMs { get; set; } = 100;

        /// <summary>
        /// Gets or sets a value indicating whether SQL text is always included in telemetry.
        /// </summary>
        public bool TelemetryAlwaysLogSqlText { get; set; } = false;

        /// <summary>
        /// Gets or sets a value indicating whether SQL parameters are included in parent activity statistics.
        /// </summary>
        public bool TelemetryLogSqlParametersOnParent { get; set; } = false;

        /// <summary>
        /// Gets or sets a value indicating whether SQL parameters are retained on database activities after parent aggregation.
        /// </summary>
        public bool TelemetryLogSqlParametersOnDbActivity { get; set; } = false;

        /// <summary>
        /// Gets or sets the alternate database provider name reported by telemetry.
        /// </summary>
        public string TelemetryAlternateDbProviderName { get; set; }
    }
}
