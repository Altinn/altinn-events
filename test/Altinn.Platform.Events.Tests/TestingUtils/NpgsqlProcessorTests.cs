using System;
using System.Diagnostics;
using System.Linq;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Extensions;
using Altinn.Platform.Events.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Altinn.Platform.Events.Tests.TestingUtils
{
    public class NpgsqlProcessorTests
    {
        [Theory]
        [InlineData(99, false, ActivityStatusCode.Unset, false)]
        [InlineData(99, false, ActivityStatusCode.Ok, false)]
        [InlineData(99, false, ActivityStatusCode.Error, true)]
        [InlineData(100, false, ActivityStatusCode.Error, true)]
        [InlineData(101, false, ActivityStatusCode.Error, true)]
        [InlineData(100, false, ActivityStatusCode.Unset, true)]
        [InlineData(101, false, ActivityStatusCode.Ok, true)]
        [InlineData(1, true, ActivityStatusCode.Ok, true)]
        [InlineData(1, true, ActivityStatusCode.Error, true)]
        public void OnEnd_SuppressesOnlyShortRepeatedNonErrorCommands(int durationMs, bool firstHash, ActivityStatusCode status, bool recorded)
        {
            using var processor = CreateProcessor();
            using var activity = CreateStoppedActivity("postgresql query", durationMs);
            activity.SetCustomProperty("firsthash", firstHash);
            activity.SetStatus(status);

            processor.OnEnd(activity);

            Assert.Equal(recorded, activity.Recorded);
            Assert.Equal(status, activity.Status);
            Assert.Null(activity.GetCustomProperty("firsthash"));
        }

        [Theory]
        [InlineData(false, false, false, 99)]
        [InlineData(false, false, false, 100)]
        [InlineData(false, false, true, 99)]
        [InlineData(false, false, true, 100)]
        [InlineData(false, true, false, 99)]
        [InlineData(false, true, false, 100)]
        [InlineData(false, true, true, 99)]
        [InlineData(false, true, true, 100)]
        [InlineData(true, false, false, 99)]
        [InlineData(true, false, false, 100)]
        [InlineData(true, false, true, 99)]
        [InlineData(true, false, true, 100)]
        [InlineData(true, true, false, 99)]
        [InlineData(true, true, false, 100)]
        [InlineData(true, true, true, 99)]
        [InlineData(true, true, true, 100)]
        public void OnEnd_ParameterRetention_OnlyDependsOnDbActivitySetting(bool logSql, bool logParameters, bool logDbParameters, int durationMs)
        {
            using var processor = CreateProcessor(logSql, logParameters, logDbParameters: logDbParameters);
            using var activity = CreateStoppedActivity("postgresql query", durationMs);
            activity.SetTag("Parameters", "parameters");
            activity.SetTag("db.command.parameters", "parameters");

            processor.OnEnd(activity);

            Assert.Equal(logDbParameters ? "parameters" : null, activity.GetTagItem("Parameters"));
            Assert.Equal(logDbParameters ? "parameters" : null, activity.GetTagItem("db.command.parameters"));
        }

        [Fact]
        public void OnEnd_UnrelatedActivity_IsNotSuppressedOrSanitized()
        {
            using var processor = CreateProcessor();
            using var activity = CreateStoppedActivity("http request", 1);
            activity.SetTag("Parameters", "keep");

            processor.OnEnd(activity);

            Assert.True(activity.Recorded);
            Assert.Equal("keep", activity.GetTagItem("Parameters"));
            Assert.Null(activity.GetTagItem("db.stats"));
        }

        [Fact]
        public void OnEnd_InheritedFirstHashBaggage_DoesNotKeepRepeatedSpan()
        {
            using var processor = CreateProcessor();
            using var root = new Activity("request").Start();
            root.SetBaggage("firsthash", "true");
            using var child = CreateStoppedActivity("postgresql query", 1);

            processor.OnEnd(child);

            Assert.False(child.Recorded);
            Assert.Equal("true", root.GetBaggageItem("firsthash"));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void OnEnd_NestedRepeatedCommands_AggregatesDurationsAndOptionalParametersAndCleansTemporaryState(bool logParameters, bool logDbParameters)
        {
            const string firstParameters = "[{\"Value\":\"value:with#delimiters;\"}]";
            const string secondParameters = "[{\"Value\":2}]";
            using var processor = CreateProcessor(logParameters: logParameters, logDbParameters: logDbParameters);
            using var root = new Activity("request").Start();
            root.SetBaggage("unrelated", "keep");
            root.SetCustomProperty("unrelated", "keep local");
            using var nested = new Activity("nested").Start();
            using var first = CreateStoppedActivity("postgresql query", 10);
            first.SetTag("db.hash", "same-hash");
            first.SetTag("Parameters", firstParameters);
            processor.OnEnd(first);
            using var second = CreateStoppedActivity("postgresql query", 20);
            second.SetTag("db.hash", "same-hash");
            second.SetTag("Parameters", secondParameters);
            processor.OnEnd(second);
            var entries = root.Baggage.Where(b => b.Key.StartsWith("npgsql.processor.hash.", StringComparison.Ordinal)).ToList();
            var firstEntry = Assert.Single(entries, e => e.Value == "same-hash:10");
            var secondEntry = Assert.Single(entries, e => e.Value == "same-hash:20");
            Assert.Equal(logParameters ? firstParameters : null, root.GetCustomProperty(firstEntry.Key));
            Assert.Equal(logParameters ? secondParameters : null, root.GetCustomProperty(secondEntry.Key));
            Assert.Equal(logDbParameters ? firstParameters : null, first.GetTagItem("Parameters"));
            Assert.Equal(logDbParameters ? secondParameters : null, second.GetTagItem("Parameters"));
            using (var outgoing = new Activity("outgoing").Start())
            {
                Assert.DoesNotContain(outgoing.Baggage, b => b.Value.Contains("Value", StringComparison.Ordinal));
                Assert.Null(outgoing.GetCustomProperty(firstEntry.Key));
            }

            processor.OnEnd(root);

            string stats = Assert.IsType<string>(root.GetTagItem("db.stats"));
            string firstStat = $"same-hash:10{(logParameters ? $"#{firstParameters}" : string.Empty)}";
            string secondStat = $"same-hash:20{(logParameters ? $"#{secondParameters}" : string.Empty)}";
            string header = $"Count: 2, tot dur: 30ms, avg dur: 15ms, hashes:duration:{(logParameters ? "#params" : string.Empty)} ";
            Assert.Contains(stats, new[] { $"{header}{firstStat};{secondStat}", $"{header}{secondStat};{firstStat}" });
            Assert.All(entries, e => Assert.Null(root.GetCustomProperty(e.Key)));
            var remaining = Assert.Single(root.Baggage);
            Assert.Equal("unrelated", remaining.Key);
            Assert.Equal("keep", remaining.Value);
            Assert.Equal("keep local", root.GetCustomProperty("unrelated"));
            Assert.Null(nested.GetTagItem("db.stats"));
        }

        [Fact]
        public void OnEnd_CommandWithoutHash_DoesNotAddStats()
        {
            using var processor = CreateProcessor();
            using var root = new Activity("request").Start();
            using var child = CreateStoppedActivity("postgresql query", 10);

            processor.OnEnd(child);
            processor.OnEnd(root);

            Assert.Empty(root.Baggage);
            Assert.Null(root.GetTagItem("db.stats"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OnEnd_PostgreSqlActivity_EnrichmentAndSuppressionRunBeforeExporter(bool parentRecorded)
        {
            using var competingProvider = Sdk.CreateTracerProviderBuilder()
                .AddSource("Npgsql")
                .AddProcessor(CreateProcessor(minDurationMs: int.MaxValue))
                .Build();
            using var parent = new Activity("request").Start();
            parent.ActivityTraceFlags = parentRecorded ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None;

            // Activity listeners are process-wide; application test hosts also subscribe to Npgsql.
            using var source = new ActivitySource($"{nameof(NpgsqlProcessorTests)}.{Guid.NewGuid():N}");
            using var enricher = new DbEnricher(NullLogger<DbEnricher>.Instance, Options.Create(new PostgreSqlSettings()));
            using var exporter = new CapturingExporter();
            using var provider = Sdk.CreateTracerProviderBuilder()
                .AddSource(source.Name)
                .SetSampler(new AlwaysOnSampler())
                .AddProcessor(CreateProcessor(minDurationMs: int.MaxValue))
                .AddProcessor(new SimpleActivityExportProcessor(exporter))
                .Build();
            using var command = new NpgsqlCommand("SELECT @p");
            command.Parameters.AddWithValue("p", 42);
            using (var first = source.StartActivity("postgresql query", ActivityKind.Client))
            {
                Assert.NotNull(first);
                first.DisplayName = "eventsdb";
                enricher.Enrich(first, command);
            }

            using (var repeated = source.StartActivity("postgresql query", ActivityKind.Client))
            {
                Assert.NotNull(repeated);
                repeated.DisplayName = "eventsdb";
                enricher.Enrich(repeated, command);
            }

            Assert.Equal(1, exporter.Count);
            Assert.NotNull(exporter.Last);
            Assert.Equal("SELECT @p", exporter.Last.GetTagItem("db.statement0"));
            Assert.Equal("eventsdb", exporter.Last.DisplayName);
            Assert.Null(exporter.Last.GetTagItem("Parameters"));
            Assert.Null(exporter.Last.GetCustomProperty("firsthash"));

            using (var failed = source.StartActivity("postgresql query", ActivityKind.Client))
            {
                Assert.NotNull(failed);
                enricher.Enrich(failed, command);
                failed.SetStatus(ActivityStatusCode.Error, "database error");
            }

            Assert.Equal(2, exporter.Count);
            Assert.Equal(ActivityStatusCode.Error, exporter.Last.Status);
            Assert.Equal("database error", exporter.Last.StatusDescription);
            Assert.Null(exporter.Last.GetTagItem("Parameters"));
        }

        [Fact]
        public void PostgreSqlSettings_Defaults_DisableSqlParameterLogging()
        {
            var settings = new PostgreSqlSettings();

            Assert.Equal(100, settings.TelemetryMinDurationMs);
            Assert.False(settings.TelemetryAlwaysLogSqlText);
            Assert.False(settings.TelemetryLogSqlParametersOnParent);
            Assert.False(settings.TelemetryLogSqlParametersOnDbActivity);
            Assert.False(settings.LogParameters);
            Assert.Null(settings.TelemetryAlternateDbProviderName);
        }

        private static NpgsqlProcessor CreateProcessor(bool logSql = false, bool logParameters = false, int minDurationMs = 100, bool logDbParameters = false)
        {
            return new NpgsqlProcessor(new PostgreSqlSettings
            {
                TelemetryMinDurationMs = minDurationMs,
                TelemetryAlwaysLogSqlText = logSql,
                TelemetryLogSqlParametersOnParent = logParameters,
                TelemetryLogSqlParametersOnDbActivity = logDbParameters
            });
        }

        private static Activity CreateStoppedActivity(string name, int durationMs)
        {
            var activity = new Activity(name).Start();
            activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            activity.SetEndTime(activity.StartTimeUtc.AddMilliseconds(durationMs));
            activity.Stop();
            return activity;
        }

        private sealed class CapturingExporter : BaseExporter<Activity>
        {
            public int Count { get; private set; }

            public Activity Last { get; private set; }

            public override ExportResult Export(in Batch<Activity> batch)
            {
                foreach (var activity in batch)
                {
                    Count++;
                    Last = activity;
                }

                return ExportResult.Success;
            }
        }
    }
}
