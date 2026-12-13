using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Altinn.Platform.Events.BackgroundServices;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Altinn.Platform.Events.Tests.TestingServices;

public class RegisteredEventsDynamicWorkersTests
{
    [Fact]
    public async Task RefreshWorkers_ChangesPodAllocationAndCanDisableAndReenableProcessing()
    {
        var calls = Channel.CreateUnbounded<CancellationToken>();
        int callCount = 0;
        var processing = new Mock<IRegisteredEventsProcessingService>();
        processing.Setup(p => p.TryProcessEvent(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    return true;
                }

                await calls.Writer.WriteAsync(token, token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return false;
            });
        using var services = new ServiceCollection()
            .AddSingleton(processing.Object)
            .BuildServiceProvider();
        var dynamicConfig = new Mock<IDynamicConfigService>();
        dynamicConfig.SetupSequence(d => d.GetDynamicConfigAsync(0, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()))
            .ReturnsAsync((0, 2))
            .ReturnsAsync((4, 2))
            .ReturnsAsync((8, 2))
            .ReturnsAsync((2, 2))
            .ReturnsAsync((0, 2))
            .ReturnsAsync((2, 2));
        using var service = new RegisteredEventsBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new EventsProcessingSettings { TaskCount = 0, RampUpLimit = 1, AdditionalTasksIdleDelaySeconds = 0 }),
            NullLogger<RegisteredEventsBackgroundService>.Instance,
            dynamicConfig.Object);
        var tokens = new List<CancellationToken>();

        try
        {
            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, callCount);

            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            tokens.Add(await ReadCallAsync(calls));
            tokens.Add(await ReadCallAsync(calls));
            Assert.All(tokens, token => Assert.False(token.IsCancellationRequested));

            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            tokens.Add(await ReadCallAsync(calls));
            tokens.Add(await ReadCallAsync(calls));
            Assert.Equal(4, tokens.Count);
            Assert.All(tokens, token => Assert.False(token.IsCancellationRequested));

            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            Assert.Single(tokens, token => !token.IsCancellationRequested);

            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));

            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            var reenabledToken = await ReadCallAsync(calls);
            Assert.False(reenabledToken.IsCancellationRequested);
            tokens.Add(reenabledToken);
            dynamicConfig.Verify(d => d.GetDynamicConfigAsync(0, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()), Times.Exactly(6));
        }
        finally
        {
            dynamicConfig.Setup(d => d.GetDynamicConfigAsync(0, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()))
                .ReturnsAsync((0, 2));
            await service.RefreshWorkersAsync(CancellationToken.None);
        }

        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
    }

    [Fact]
    public async Task ExecuteAsync_RefreshesOnStartupAndStopsWorkerOnShutdown()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = new Mock<IRegisteredEventsProcessingService>();
        processing.Setup(p => p.TryProcessEvent(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                started.TrySetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return false;
            });
        using var services = new ServiceCollection().AddSingleton(processing.Object).BuildServiceProvider();
        var dynamicConfig = new Mock<IDynamicConfigService>();
        dynamicConfig.Setup(d => d.GetDynamicConfigAsync(0, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()))
            .ReturnsAsync((2, 2));
        using var service = new RegisteredEventsBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new EventsProcessingSettings { TaskCount = 0 }),
            NullLogger<RegisteredEventsBackgroundService>.Instance,
            dynamicConfig.Object);

        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var workerToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await service.StopAsync(TestContext.Current.CancellationToken);
            Assert.True(workerToken.IsCancellationRequested);
            dynamicConfig.Verify(d => d.GetDynamicConfigAsync(0, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefreshWorkers_RestartsUnexpectedlyFaultedWorker()
    {
        var calls = Channel.CreateUnbounded<CancellationToken>();
        var processing = new Mock<IRegisteredEventsProcessingService>();
        processing.Setup(p => p.TryProcessEvent(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token =>
            {
                calls.Writer.TryWrite(token);
                return Task.FromResult(false);
            });
        using var services = new ServiceCollection().AddSingleton(processing.Object).BuildServiceProvider();
        var settings = new EventsProcessingSettings { TaskCount = 1, PrimaryTaskIdleDelaySeconds = -2 };
        using var service = new RegisteredEventsBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(settings),
            NullLogger<RegisteredEventsBackgroundService>.Instance);

        try
        {
            await service.RefreshWorkersAsync(TestContext.Current.CancellationToken);
            CancellationToken originalToken = await ReadCallAsync(calls);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            CancellationToken restartedToken;
            while (!calls.Reader.TryRead(out restartedToken))
            {
                await Task.Delay(20, timeout.Token);
                await service.RefreshWorkersAsync(timeout.Token);
            }

            Assert.True(originalToken.IsCancellationRequested);
            Assert.NotEqual(originalToken, restartedToken);
        }
        finally
        {
            settings.TaskCount = 0;
            await service.RefreshWorkersAsync(CancellationToken.None);
        }
    }

    private static async Task<CancellationToken> ReadCallAsync(Channel<CancellationToken> calls)
    {
        return await calls.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
