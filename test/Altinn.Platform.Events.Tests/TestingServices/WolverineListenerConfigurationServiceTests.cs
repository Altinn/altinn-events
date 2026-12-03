using System;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.BackgroundServices;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Services.Interfaces;

using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Wolverine.AzureServiceBus;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Altinn.Platform.Events.Tests.TestingServices;

public class WolverineListenerConfigurationServiceTests
{
    [Fact]
    public async Task RefreshAsync_ScalesPausesAndReenablesOnlyEnabledListeners()
    {
        var settings = new WolverineSettings { EnableRegistrationListener = true, RegistrationQueueName = "registration" };
        var config = new Mock<IDynamicConfigService>();
        config.SetupSequence(x => x.GetListenerCountsAsync(settings, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((3, 5, 5)).ReturnsAsync((3, 5, 5)).ReturnsAsync((0, 5, 5)).ReturnsAsync((2, 5, 5));
        var endpoint = new AzureServiceBusQueue(new AzureServiceBusTransport(), "registration") { ListenerCount = 5 };
        var status = ListeningStatus.Accepting;
        var listener = new Mock<IListeningAgent>();
        listener.SetupGet(x => x.Endpoint).Returns(endpoint);
        listener.SetupGet(x => x.Status).Returns(() => status);
        listener.Setup(x => x.RestartAsync(true)).Returns(() => ValueTask.CompletedTask);
        listener.Setup(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>())).Returns(() =>
        {
            status = ListeningStatus.Paused;
            return ValueTask.CompletedTask;
        });
        listener.Setup(x => x.StartAsync()).Returns(() =>
        {
            status = ListeningStatus.Accepting;
            return ValueTask.CompletedTask;
        });
        var endpoints = new Mock<IEndpointCollection>();
        endpoints.Setup(x => x.FindListeningAgent(endpoint.Uri)).Returns(listener.Object);
        var runtime = new Mock<IWolverineRuntime>();
        runtime.SetupGet(x => x.Endpoints).Returns(endpoints.Object);
        using var service = new WolverineListenerConfigurationService(runtime.Object, config.Object, settings, NullLogger<WolverineListenerConfigurationService>.Instance);

        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, endpoint.ListenerCount);
        await service.RefreshAsync(TestContext.Current.CancellationToken);
        listener.Verify(x => x.RestartAsync(true), Times.Once);
        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ListeningStatus.Paused, status);
        listener.Verify(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>()), Times.Once);
        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, endpoint.ListenerCount);
        Assert.Equal(ListeningStatus.Accepting, status);
        listener.Verify(x => x.StartAsync(), Times.Once);
        endpoints.Verify(x => x.FindListeningAgent(It.IsAny<Uri>()), Times.Exactly(4));
    }

    [Fact]
    public async Task RefreshAsync_RetriesFailedRestartWithoutBlockingOtherQueues()
    {
        var settings = new WolverineSettings { EnableRegistrationListener = true, RegistrationQueueName = "registration", EnableOutboundListener = true, OutboundQueueName = "outbound" };
        var config = new Mock<IDynamicConfigService>();
        config.SetupSequence(x => x.GetListenerCountsAsync(settings, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((2, 3, 0)).ReturnsAsync((5, 3, 0));
        var transport = new AzureServiceBusTransport();
        var registration = new AzureServiceBusQueue(transport, "registration") { ListenerCount = 5 };
        var outbound = new AzureServiceBusQueue(transport, "outbound") { ListenerCount = 5 };
        var first = new Mock<IListeningAgent>();
        first.SetupGet(x => x.Endpoint).Returns(registration);
        first.SetupGet(x => x.Status).Returns(ListeningStatus.Accepting);
        first.SetupSequence(x => x.RestartAsync(true))
            .Returns(() => ValueTask.FromException(new InvalidOperationException("restart failed")))
            .Returns(() => ValueTask.CompletedTask);
        var second = new Mock<IListeningAgent>();
        second.SetupGet(x => x.Endpoint).Returns(outbound);
        second.SetupGet(x => x.Status).Returns(ListeningStatus.Accepting);
        second.Setup(x => x.RestartAsync(true)).Returns(() => ValueTask.CompletedTask);
        var endpoints = new Mock<IEndpointCollection>();
        endpoints.Setup(x => x.FindListeningAgent(registration.Uri)).Returns(first.Object);
        endpoints.Setup(x => x.FindListeningAgent(outbound.Uri)).Returns(second.Object);
        var runtime = new Mock<IWolverineRuntime>();
        runtime.SetupGet(x => x.Endpoints).Returns(endpoints.Object);
        using var service = new WolverineListenerConfigurationService(runtime.Object, config.Object, settings, NullLogger<WolverineListenerConfigurationService>.Instance);

        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, outbound.ListenerCount);
        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, registration.ListenerCount);
        first.Verify(x => x.RestartAsync(true), Times.Exactly(2));
        second.Verify(x => x.RestartAsync(true), Times.Once);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("start")]
    [InlineData("restart")]
    public async Task RefreshAsync_CancellationStopsWaitingAndReconcilesPendingOperation(string operation)
    {
        var settings = new WolverineSettings { EnableRegistrationListener = true, RegistrationQueueName = "registration" };
        int desired = operation == "start" ? 0 : operation == "pause" ? 0 : 2;
        var config = new Mock<IDynamicConfigService>();
        config.Setup(x => x.GetListenerCountsAsync(settings, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (desired, 0, 0));
        var endpoint = new AzureServiceBusQueue(new AzureServiceBusTransport(), "registration") { ListenerCount = 5 };
        var status = ListeningStatus.Accepting;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new Mock<IListeningAgent>();
        listener.SetupGet(x => x.Endpoint).Returns(endpoint);
        listener.SetupGet(x => x.Status).Returns(() => status);
        listener.Setup(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>())).Returns(() =>
            new ValueTask(TransitionAsync("pause", ListeningStatus.Paused)));
        listener.Setup(x => x.StartAsync()).Returns(() => new ValueTask(TransitionAsync("start", ListeningStatus.Accepting)));
        listener.Setup(x => x.RestartAsync(true)).Returns(() => new ValueTask(TransitionAsync("restart", ListeningStatus.Accepting)));
        var endpoints = new Mock<IEndpointCollection>();
        endpoints.Setup(x => x.FindListeningAgent(endpoint.Uri)).Returns(listener.Object);
        var runtime = new Mock<IWolverineRuntime>();
        runtime.SetupGet(x => x.Endpoints).Returns(endpoints.Object);
        using var service = new WolverineListenerConfigurationService(runtime.Object, config.Object, settings, NullLogger<WolverineListenerConfigurationService>.Instance);

        if (operation == "start")
        {
            await service.RefreshAsync(TestContext.Current.CancellationToken);
            desired = 2;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task refresh = service.RefreshAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        desired = operation == "pause" ? 2 : 3;
        Task nextRefresh = service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.False(nextRefresh.IsCompleted);
        finish.TrySetResult();
        await nextRefresh.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ListeningStatus.Accepting, status);
        Assert.Equal(desired, endpoint.ListenerCount);
        listener.Verify(x => x.StartAsync(), Times.Exactly(operation == "pause" || operation == "start" ? 1 : 0));
        listener.Verify(x => x.RestartAsync(true), Times.Exactly(operation == "start" || operation == "restart" ? 1 + (operation == "restart" ? 1 : 0) : 0));

        async Task TransitionAsync(string kind, ListeningStatus newStatus)
        {
            if (kind == operation && !entered.Task.IsCompleted)
            {
                entered.TrySetResult();
                await finish.Task;
            }

            status = newStatus;
        }
    }
}
