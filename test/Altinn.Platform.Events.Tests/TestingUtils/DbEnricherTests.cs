using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using Xunit;

namespace Altinn.Platform.Events.Tests.TestingUtils
{
    public class DbEnricherTests
    {
        [Fact]
        public void Enrich_FirstAndRepeatedCommand_LogsDecodeOnlyOnceAndUsesStableHash()
        {
            var logger = new Mock<ILogger<DbEnricher>>();
            using var enricher = new DbEnricher(logger.Object, Options.Create(new PostgreSqlSettings()));
            using var command = new NpgsqlCommand("SELECT @p");
            using var first = new Activity("db");
            using var second = new Activity("db");

            enricher.Enrich(first, command);
            enricher.Enrich(second, command);

            string expectedHash = System.IO.Hashing.XxHash64.HashToUInt64(MemoryMarshal.AsBytes(command.CommandText.AsSpan())).ToString(CultureInfo.InvariantCulture);
            Assert.Equal(expectedHash, first.GetTagItem("db.hash"));
            Assert.Equal(expectedHash, second.GetTagItem("db.hash"));
            Assert.Equal(true, first.GetCustomProperty("firsthash"));
            Assert.Null(second.GetCustomProperty("firsthash"));
            Assert.Equal(command.CommandText, first.GetTagItem("db.statement0"));
            Assert.Null(second.GetTagItem("db.statement0"));
            Assert.Null(first.GetTagItem("Parameters"));
            var warning = Assert.Single(logger.Invocations, i => i.Method.Name == "Log" && (LogLevel)i.Arguments[0] == LogLevel.Warning);
            var state = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object>>>(warning.Arguments[2]).ToDictionary(p => p.Key, p => p.Value);
            Assert.Equal(expectedHash, state["DbHash"].ToString());
            Assert.Equal("SELECT @p", state["CommandFragment"]);
            Assert.Equal(0, state["Index"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Enrich_RepeatedCommand_OnlyIncludesStatementWhenEnabled(bool logSql)
        {
            using var enricher = CreateEnricher(new PostgreSqlSettings { TelemetryAlwaysLogSqlText = logSql });
            using var command = new NpgsqlCommand("SELECT 1");
            using var first = new Activity("db");
            using var second = new Activity("db");
            enricher.Enrich(first, command);

            enricher.Enrich(second, command);

            Assert.Equal(logSql ? command.CommandText : null, second.GetTagItem("db.statement0"));
            Assert.Null(second.GetCustomProperty("firsthash"));
        }

        [Fact]
        public void Enrich_Parameters_PreservesIdsNamesAndValuesWithoutAffectingSqlHash()
        {
            using var enricher = CreateEnricher();
            using var command = new NpgsqlCommand("SELECT @number, @message");
            command.Parameters.AddWithValue("number", 42);
            command.Parameters.AddWithValue("message", "value:with#delimiters;and\"quotes");
            using var first = new Activity("db");
            using var second = new Activity("db");

            enricher.Enrich(first, command);
            command.Parameters[0].Value = 43;
            enricher.Enrich(second, command);

            using var document = JsonDocument.Parse(Assert.IsType<string>(first.GetTagItem("Parameters")));
            var items = document.RootElement;
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(0, items[0].GetProperty("Id").GetInt32());
            Assert.Equal("number", items[0].GetProperty("ParameterName").GetString());
            Assert.Equal(42, items[0].GetProperty("Value").GetInt32());
            Assert.Equal(1, items[1].GetProperty("Id").GetInt32());
            Assert.Equal("message", items[1].GetProperty("ParameterName").GetString());
            Assert.Equal("value:with#delimiters;and\"quotes", items[1].GetProperty("Value").GetString());
            Assert.Equal(first.GetTagItem("db.hash"), second.GetTagItem("db.hash"));
            Assert.Null(second.GetCustomProperty("firsthash"));
        }

        [Theory]
        [InlineData(null, "postgresql")]
        [InlineData("custom-postgres", "custom-postgres")]
        public void Enrich_RemovesRedundantTagsAndOptionallyOverridesProvider(string provider, string expectedProvider)
        {
            using var enricher = CreateEnricher(new PostgreSqlSettings { TelemetryAlternateDbProviderName = provider });
            using var command = new NpgsqlCommand("SELECT 1");
            using var activity = new Activity("db");
            string[] removedTags = ["db.connection_id", "db.connection_string", "db.name", "db.user", "net.peer.ip", "net.peer.name", "net.transport", "db.query.text"];
            foreach (string tag in removedTags)
            {
                activity.SetTag(tag, "remove");
            }

            activity.SetTag("db.system.name", "postgresql");
            activity.SetTag("unrelated", "keep");

            enricher.Enrich(activity, command);

            Assert.All(removedTags, tag => Assert.Null(activity.GetTagItem(tag)));
            Assert.Equal(expectedProvider, activity.GetTagItem("db.system.name"));
            Assert.Equal("keep", activity.GetTagItem("unrelated"));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(8192)]
        [InlineData(8193)]
        [InlineData(65536)]
        [InlineData(65537)]
        public void Enrich_SqlText_IsSplitIntoAtMostEightBoundedTags(int length)
        {
            using var enricher = CreateEnricher();
            string sql = new('x', length);
            using var command = new NpgsqlCommand(sql);
            using var activity = new Activity("db");

            enricher.Enrich(activity, command);

            var statements = activity.TagObjects.Where(t => t.Key.StartsWith("db.statement", StringComparison.Ordinal)).ToList();
            Assert.Equal(Math.Max(1, Math.Min(8, (length + 8191) / 8192)), statements.Count);
            Assert.All(statements, t => Assert.InRange(Assert.IsType<string>(t.Value).Length, 0, 8192));
            Assert.Equal(sql[..Math.Min(length, 65536)], string.Concat(statements.Select(t => t.Value)));
            Assert.Null(activity.GetTagItem("db.statement8"));
        }

        private static DbEnricher CreateEnricher(PostgreSqlSettings settings = null)
        {
            return new DbEnricher(new Mock<ILogger<DbEnricher>>().Object, Options.Create(settings ?? new PostgreSqlSettings()));
        }
    }
}
