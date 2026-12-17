#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.BackgroundServices;
using Altinn.Platform.Events.Extensions;
using Altinn.Platform.Events.IntegrationTests.Data;
using Altinn.Platform.Events.IntegrationTests.Infrastructure;
using Altinn.Platform.Events.IntegrationTests.Utils;
using Altinn.Platform.Events.Repository;
using Altinn.Platform.Events.Wolverine.Commands;
using Azure.Messaging.ServiceBus;
using CloudNative.CloudEvents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Npgsql;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Altinn.Platform.Events.IntegrationTests.TestingServiceBus;

[Collection(nameof(IntegrationTestContainersCollection))]
public class DynamicListenerTests(IntegrationTestContainersFixture fixture)
{
    [Fact]
    public async Task DisposedHost_RemovesPodHeartbeats()
    {
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        await using var count = admin.CreateCommand("SELECT count(*) FROM events.podstate");
        CancellationToken token = TestContext.Current.CancellationToken;

        await using (var factory = new IntegrationTestWebApplicationFactory(fixture).Initialize())
        {
            var controller = factory.Host.Services.GetServices<IHostedService>().OfType<WolverineListenerConfigurationService>().Single();
            await controller.RefreshAsync(token);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync(token))!);
        }

        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(token))!);
    }

    [Fact]
    public async Task ZeroStaticListenerCount_StartsAndCanBeEnabledByDatabaseOverride()
    {
        await using var factory = new IntegrationTestWebApplicationFactory(fixture)
            .WithConfiguration("WolverineSettings:RegistrationListenerCount", "0")
            .WithConfiguration("WolverineSettings:OutboundListenerCount", "0")
            .WithConfiguration("WolverineSettings:ValidationListenerCount", "0")
            .Initialize();
        var services = factory.Host.Services;
        var controller = services.GetServices<IHostedService>().OfType<WolverineListenerConfigurationService>().Single();
        var runtime = services.GetRequiredService<IWolverineRuntime>();
        var uri = new Uri($"asb://queue/{Uri.EscapeDataString(factory.WolverineSettings.RegistrationQueueName)}");
        var listener = Assert.IsType<ListeningAgent>(runtime.Endpoints.FindListeningAgent(uri));
        const string key = "WolverineSettings:RegistrationListenerCount";
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);

        try
        {
            await controller.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ListeningStatus.Paused, listener.Status);
            await SetOverrideAsync(admin, key, "1", TestContext.Current.CancellationToken);
            await controller.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ListeningStatus.Accepting, listener.Status);
            Assert.Equal(1, listener.Endpoint.ListenerCount);
        }
        finally
        {
            await using var delete = admin.CreateCommand("DELETE FROM events.config WHERE key = @key");
            delete.Parameters.AddWithValue("key", key);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DatabaseOverride_PausesAndRestartsActualServiceBusListener()
    {
        await using var factory = new IntegrationTestWebApplicationFactory(fixture).Initialize();
        var services = factory.Host.Services;
        var controller = services.GetServices<IHostedService>().OfType<WolverineListenerConfigurationService>().Single();
        var runtime = services.GetRequiredService<IWolverineRuntime>();
        var uri = new Uri($"asb://queue/{Uri.EscapeDataString(factory.WolverineSettings.RegistrationQueueName)}");
        var listener = Assert.IsType<ListeningAgent>(runtime.Endpoints.FindListeningAgent(uri));
        const string key = "WolverineSettings:RegistrationListenerCount";
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);

        try
        {
            await SetOverrideAsync(admin, key, "0", TestContext.Current.CancellationToken);
            await controller.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ListeningStatus.Paused, listener.Status);

            var cloudEvent = CloudEventTestData.CreateTestCloudEvent();
            await factory.PublishMessageAsync(new RegisterEventCommand(cloudEvent.Serialize(), Guid.NewGuid()));
            await using (var client = new ServiceBusClient(fixture.ServiceBusConnectionString))
            await using (var receiver = client.CreateReceiver(factory.WolverineSettings.RegistrationQueueName))
            {
                Assert.NotNull(await receiver.PeekMessageAsync(cancellationToken: TestContext.Current.CancellationToken));
            }

            await SetOverrideAsync(admin, key, "1", TestContext.Current.CancellationToken);
            await controller.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ListeningStatus.Accepting, listener.Status);
            Assert.Equal(1, listener.Endpoint.ListenerCount);
            using var saved = await PostgresTestUtils.GetEventFromDatabaseAsync(fixture.PostgresConnectionString, cloudEvent.Id!);
            Assert.NotNull(saved);
            Assert.Equal(cloudEvent.Id, saved.RootElement.GetProperty("id").GetString());

            await using var countCommand = admin.CreateCommand("SELECT count(*) FROM events.podstate");
            long podCount = (long)(await countCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
            await SetOverrideAsync(admin, key, (2 * podCount).ToString(System.Globalization.CultureInfo.InvariantCulture), TestContext.Current.CancellationToken);
            await controller.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, listener.Endpoint.ListenerCount);
            Assert.Equal(ListeningStatus.Accepting, listener.Status);
            Assert.IsType<ParallelListener>(listener.Listener);
        }
        finally
        {
            await using var delete = admin.CreateCommand("DELETE FROM events.config WHERE key = @key");
            delete.Parameters.AddWithValue("key", key);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DatabaseOverride_WaitsForInFlightMessageBeforePausing()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken testCancellation = TestContext.Current.CancellationToken;
        var repository = new Mock<ICloudEventRepository>();
        repository.Setup(x => x.CreateEvent(It.IsAny<CloudEvent>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(testCancellation);
                return true;
            });
        await using var factory = new IntegrationTestWebApplicationFactory(fixture)
            .ReplaceService(_ => repository.Object)
            .Initialize();
        var controller = factory.Host.Services.GetServices<IHostedService>().OfType<WolverineListenerConfigurationService>().Single();
        await using var admin = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        const string key = "WolverineSettings:RegistrationListenerCount";
        Task? pause = null;

        try
        {
            var cloudEvent = CloudEventTestData.CreateTestCloudEvent();
            await factory.PublishMessageAsync(new RegisterEventCommand(cloudEvent.Serialize(), Guid.NewGuid()));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            await SetOverrideAsync(admin, key, "0", TestContext.Current.CancellationToken);
            pause = controller.RefreshAsync(TestContext.Current.CancellationToken);
            Task completed = await Task.WhenAny(pause, Task.Delay(500, TestContext.Current.CancellationToken));
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            Assert.NotSame(pause, completed);

            finish.TrySetResult();
            await pause.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            repository.Verify(x => x.CreateEvent(It.IsAny<CloudEvent>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            finish.TrySetResult();
            try
            {
                if (pause != null)
                {
                    await pause.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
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

    private static async Task SetOverrideAsync(NpgsqlDataSource admin, string key, string value, CancellationToken cancellationToken)
    {
        await using var command = admin.CreateCommand("INSERT INTO events.config (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value");
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
