#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Repository;
using Altinn.Platform.Events.Services;

using Microsoft.Extensions.Logging;

using Moq;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingServices;

/// <summary>
/// Tests for <see cref="DynamicConfigService"/>.
/// </summary>
public class DynamicConfigServiceTests
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task GetDynamicConfigAsync_UsesCaseInsensitiveOverrideAndScalesToPods()
    {
        Mock<IDynamicConfigRepository> repository = new();
        List<Guid> ids = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, TimeSpan, CancellationToken>((id, _, _) => ids.Add(id))
            .Returns(() => Task.FromResult(ids.Count == 1 ? 5 : 3));
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("eventsprocessingsettings:taskcount", "2")))
            .ReturnsAsync(Config(("EVENTSPROCESSINGSETTINGS:TASKCOUNT", "8")));
        DynamicConfigService service = CreateService(repository);

        (int TaskCount, int PodCount) first = await service.GetDynamicConfigAsync(11, RefreshInterval, CancellationToken.None);
        (int TaskCount, int PodCount) second = await service.GetDynamicConfigAsync(11, RefreshInterval, CancellationToken.None);

        Assert.Equal((5, 5), first);
        Assert.Equal((8, 3), second);
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(7, GetGuidVersion(ids[0]));
        repository.Verify(r => r.GetPodCountAsync(ids[0], RefreshInterval + TimeSpan.FromSeconds(30), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetDynamicConfigAsync_RemovesStaleOverrideAndPreservesStaticTaskCount()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "9")))
            .ReturnsAsync(Config())
            .ReturnsAsync(Config());
        DynamicConfigService service = CreateService(repository);

        (int TaskCount, int PodCount) withOverride = await service.GetDynamicConfigAsync(3, RefreshInterval, CancellationToken.None);
        (int TaskCount, int PodCount) afterRemoval = await service.GetDynamicConfigAsync(3, RefreshInterval, CancellationToken.None);

        Assert.Equal((9, 4), withOverride);
        Assert.Equal((4, 4), afterRemoval);

        (int TaskCount, int PodCount) zeroStaticCount = await service.GetDynamicConfigAsync(0, RefreshInterval, CancellationToken.None);
        Assert.Equal((0, 4), zeroStaticCount);
    }

    [Fact]
    public async Task GetDynamicConfigAsync_ZeroOverrideDisablesAllTasks()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);
        repository.Setup(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "0")));
        DynamicConfigService service = CreateService(repository);

        (int TaskCount, int PodCount) result = await service.GetDynamicConfigAsync(12, RefreshInterval, CancellationToken.None);

        Assert.Equal((0, 5), result);
    }

    [Fact]
    public async Task GetDynamicConfigAsync_InvalidOverrideLogsAndUsesStaticCount()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);
        repository.Setup(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "-1")));
        Mock<ILogger<DynamicConfigService>> logger = new();
        DynamicConfigService service = new(repository.Object, logger.Object);

        (int TaskCount, int PodCount) result = await service.GetDynamicConfigAsync(6, RefreshInterval, CancellationToken.None);

        Assert.Equal((6, 2), result);
        logger.Verify(
            log => log.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state != null && (state.ToString() ?? string.Empty).Contains("invalid dynamic task count", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    [InlineData("2147483648")]
    public async Task GetDynamicConfigAsync_InvalidNewOverrideRestoresStaticValue(string invalidValue)
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "12")))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", invalidValue)));
        DynamicConfigService service = CreateService(repository);

        Assert.Equal((12, 2), await service.GetDynamicConfigAsync(6, RefreshInterval, CancellationToken.None));
        Assert.Equal((6, 2), await service.GetDynamicConfigAsync(6, RefreshInterval, CancellationToken.None));
    }

    [Fact]
    public async Task GetListenerCountsAsync_UsesIndependentOverridesRetainsFailuresAndRestoresDefaults()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.SetupSequence(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3).ThrowsAsync(new InvalidOperationException()).ReturnsAsync(4);
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("wolverinesettings:registrationlistenercount", "8"), ("WolverineSettings:OutboundListenerCount", "0"), ("WolverineSettings:ValidationListenerCount", "2")))
            .ThrowsAsync(new InvalidOperationException())
            .ReturnsAsync(Config(("WolverineSettings:RegistrationListenerCount", "invalid"), ("WolverineSettings:OutboundListenerCount", "-1")));
        var settings = new WolverineSettings { RegistrationListenerCount = 12, OutboundListenerCount = 5, ValidationListenerCount = 0 };
        DynamicConfigService service = CreateService(repository);

        Assert.Equal((2, 0, 1), await service.GetListenerCountsAsync(settings, RefreshInterval, CancellationToken.None));
        Assert.Equal((2, 0, 1), await service.GetListenerCountsAsync(settings, RefreshInterval, CancellationToken.None));
        Assert.Equal((3, 1, 0), await service.GetListenerCountsAsync(settings, RefreshInterval, CancellationToken.None));
    }

    [Fact]
    public async Task GetListenerCountsAsync_UsesTwoPodsBeforeFirstSuccessfulLookup()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException());
        repository.Setup(r => r.GetConfigAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException());
        var settings = new WolverineSettings { RegistrationListenerCount = 10, OutboundListenerCount = 1, ValidationListenerCount = 0 };

        Assert.Equal((5, 1, 0), await CreateService(repository).GetListenerCountsAsync(settings, RefreshInterval, CancellationToken.None));
    }

    [Fact]
    public async Task GetDynamicConfigAsync_TimeoutWithoutRequestedCancellationUsesLastValues()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("Database timeout"));
        repository.Setup(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("Database timeout"));
        DynamicConfigService service = CreateService(repository);

        Assert.Equal((4, 2), await service.GetDynamicConfigAsync(4, RefreshInterval, CancellationToken.None));
    }

    [Fact]
    public async Task GetDynamicConfigAsync_RepositoryFailuresUseDefaultsThenRecover()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.SetupSequence(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Pod count unavailable"))
            .ReturnsAsync(6);
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Config unavailable"))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "3")));
        Mock<ILogger<DynamicConfigService>> logger = new();
        DynamicConfigService service = new(repository.Object, logger.Object);

        (int TaskCount, int PodCount) fallback = await service.GetDynamicConfigAsync(4, RefreshInterval, CancellationToken.None);
        (int TaskCount, int PodCount) recovered = await service.GetDynamicConfigAsync(4, RefreshInterval, CancellationToken.None);

        Assert.Equal((4, 2), fallback);
        Assert.Equal((6, 6), recovered);
        logger.Verify(
            log => log.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task GetDynamicConfigAsync_FailuresPreserveLastSuccessfulPodCountAndOverride()
    {
        Mock<IDynamicConfigRepository> repository = new();
        repository.SetupSequence(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5)
            .ThrowsAsync(new InvalidOperationException("Pod count unavailable"));
        repository.SetupSequence(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Config(("EventsProcessingSettings:TaskCount", "8")))
            .ThrowsAsync(new InvalidOperationException("Config unavailable"));
        DynamicConfigService service = CreateService(repository);

        (int TaskCount, int PodCount) first = await service.GetDynamicConfigAsync(2, RefreshInterval, CancellationToken.None);
        (int TaskCount, int PodCount) afterFailures = await service.GetDynamicConfigAsync(2, RefreshInterval, CancellationToken.None);

        Assert.Equal((8, 5), first);
        Assert.Equal((8, 5), afterFailures);
    }

    [Fact]
    public async Task GetDynamicConfigAsync_PropagatesCancellationFromPodLookup()
    {
        using CancellationTokenSource source = new();
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                source.Cancel();
                return Task.FromCanceled<int>(source.Token);
            });
        DynamicConfigService service = CreateService(repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetDynamicConfigAsync(4, RefreshInterval, source.Token));
        repository.Verify(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), source.Token), Times.Once);
        repository.Verify(r => r.GetConfigAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDynamicConfigAsync_PropagatesCancellationFromConfigLookup()
    {
        using CancellationTokenSource source = new();
        Mock<IDynamicConfigRepository> repository = new();
        repository.Setup(r => r.GetPodCountAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);
        repository.Setup(r => r.GetConfigAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                source.Cancel();
                return Task.FromCanceled<IReadOnlyDictionary<string, string>>(source.Token);
            });
        DynamicConfigService service = CreateService(repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetDynamicConfigAsync(4, RefreshInterval, source.Token));
        repository.Verify(r => r.GetConfigAsync(source.Token), Times.Once);
    }

    private static DynamicConfigService CreateService(Mock<IDynamicConfigRepository> repository)
        => new(repository.Object, Mock.Of<ILogger<DynamicConfigService>>());

    private static Dictionary<string, string> Config(params (string Key, string Value)[] values)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach ((string key, string value) in values)
        {
            result.Add(key, value);
        }

        return result;
    }

    private static int GetGuidVersion(Guid value)
    {
        byte[] bytes = value.ToByteArray();
        return bytes[7] >> 4;
    }
}
