#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.IntegrationTests.Infrastructure;
using Altinn.Platform.Events.IntegrationTests.Utils;
using Altinn.Platform.Events.Repository;

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Altinn.Platform.Events.IntegrationTests.Repository;

[Collection(nameof(IntegrationTestContainersCollection))]
public class DynamicConfigRepositoryTests(IntegrationTestContainersFixture fixture)
{
    [Fact]
    public async Task GetPodCountAsync_RefreshesCurrentPodAndRemovesExpiredPods()
    {
        await using var factory = new IntegrationTestWebApplicationFactory(fixture).Initialize();
        var repository = new DynamicConfigRepository(factory.Host.Services.GetRequiredService<NpgsqlDataSource>());
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        Guid current = Guid.NewGuid();
        Guid expired = Guid.NewGuid();
        CancellationToken token = TestContext.Current.CancellationToken;

        try
        {
            await using (var insert = admin.CreateCommand("""
                INSERT INTO events.podstate (id, created, lastrefreshed)
                VALUES (@current, now() - interval '1 minute', now() - interval '1 minute'),
                       (@expired, now() - interval '3 minutes', now() - interval '3 minutes')
                """))
            {
                insert.Parameters.AddWithValue("current", current);
                insert.Parameters.AddWithValue("expired", expired);
                await insert.ExecuteNonQueryAsync(token);
            }

            int count = await repository.GetPodCountAsync(current, TimeSpan.FromMinutes(2), token);
            Assert.True(count >= 1);
            await using var check = admin.CreateCommand("""
                SELECT (SELECT lastrefreshed > created FROM events.podstate WHERE id = @current),
                       EXISTS (SELECT FROM events.podstate WHERE id = @expired)
                """);
            check.Parameters.AddWithValue("current", current);
            check.Parameters.AddWithValue("expired", expired);
            await using var reader = await check.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.GetBoolean(0));
            Assert.False(reader.GetBoolean(1));
        }
        finally
        {
            await using var delete = admin.CreateCommand("DELETE FROM events.podstate WHERE id IN (@current, @expired)");
            delete.Parameters.AddWithValue("current", current);
            delete.Parameters.AddWithValue("expired", expired);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetPodCountAsync_ConcurrentHeartbeatsRegisterEveryPod()
    {
        await using var factory = new IntegrationTestWebApplicationFactory(fixture).Initialize();
        var repository = new DynamicConfigRepository(factory.Host.Services.GetRequiredService<NpgsqlDataSource>());
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        Guid[] pods = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        CancellationToken token = TestContext.Current.CancellationToken;

        try
        {
            int[] counts = await Task.WhenAll(pods.Select(id => repository.GetPodCountAsync(id, TimeSpan.FromMinutes(2), token)));
            Assert.All(counts, count => Assert.True(count > 0));
            Assert.True(counts.Max() >= pods.Length);
            await using var check = admin.CreateCommand("SELECT count(*) FROM events.podstate WHERE id = ANY(@ids)");
            check.Parameters.AddWithValue("ids", pods);
            Assert.Equal((long)pods.Length, (long)(await check.ExecuteScalarAsync(token))!);
        }
        finally
        {
            await using var delete = admin.CreateCommand("DELETE FROM events.podstate WHERE id = ANY(@ids)");
            delete.Parameters.AddWithValue("ids", pods);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetConfigAsync_ReturnsCaseInsensitiveKeys_AndSchemaEnforcesUniquenessAndGrants()
    {
        await using var factory = new IntegrationTestWebApplicationFactory(fixture).Initialize();
        var repository = new DynamicConfigRepository(factory.Host.Services.GetRequiredService<NpgsqlDataSource>());
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        string key = $"IntegrationTests:{Guid.NewGuid():N}:TaskCount";
        CancellationToken token = TestContext.Current.CancellationToken;

        try
        {
            await using (var insert = admin.CreateCommand("INSERT INTO events.config (key, value) VALUES (@key, '24')"))
            {
                insert.Parameters.AddWithValue("key", key);
                await insert.ExecuteNonQueryAsync(token);
            }

            IReadOnlyDictionary<string, string> config = await repository.GetConfigAsync(token);
            Assert.Equal("24", config[key.ToLowerInvariant()]);

            await using (var duplicate = admin.CreateCommand("INSERT INTO events.config (key, value) VALUES (@key, '25')"))
            {
                duplicate.Parameters.AddWithValue("key", key.ToLowerInvariant());
                var exception = await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync(token));
                Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
            }

            await using var grants = admin.CreateCommand("""
                SELECT has_table_privilege('platform_events', 'events.podstate', 'SELECT')
                       AND has_table_privilege('platform_events', 'events.podstate', 'INSERT')
                       AND has_table_privilege('platform_events', 'events.podstate', 'UPDATE')
                       AND has_table_privilege('platform_events', 'events.podstate', 'DELETE'),
                       has_table_privilege('platform_events', 'events.config', 'SELECT'),
                       NOT has_table_privilege('platform_events', 'events.config', 'INSERT'),
                       has_function_privilege('platform_events', 'events.get_pod_count(uuid,interval)', 'EXECUTE'),
                       has_function_privilege('platform_events', 'events.get_config()', 'EXECUTE')
                """);
            await using var reader = await grants.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            for (int i = 0; i < 5; i++)
            {
                Assert.True(reader.GetBoolean(i));
            }
        }
        finally
        {
            await using var delete = admin.CreateCommand("DELETE FROM events.config WHERE key = @key");
            delete.Parameters.AddWithValue("key", key);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
