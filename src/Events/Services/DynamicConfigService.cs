using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Repository;
using Altinn.Platform.Events.Services.Interfaces;

using Microsoft.Extensions.Logging;

namespace Altinn.Platform.Events.Services;

/// <summary>
/// Resolves dynamic processing settings from the shared configuration repository.
/// </summary>
public sealed class DynamicConfigService : IDynamicConfigService
{
    private const string TaskCountConfigKey = "EventsProcessingSettings:TaskCount";
    private static readonly TimeSpan HeartbeatGracePeriod = TimeSpan.FromSeconds(30);

    private readonly IDynamicConfigRepository _repository;
    private readonly ILogger<DynamicConfigService> _logger;
    private readonly Guid _instanceId = Guid.CreateVersion7();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private int _podCount = 2;
    private int? _taskCountOverride;

    /// <summary>
    /// Initializes a new instance of the <see cref="DynamicConfigService"/> class.
    /// </summary>
    /// <param name="repository">The repository used to retrieve pod and config information.</param>
    /// <param name="logger">The logger.</param>
    public DynamicConfigService(IDynamicConfigRepository repository, ILogger<DynamicConfigService> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<(int TaskCount, int PodCount)> GetDynamicConfigAsync(
        int staticTaskCount,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            await RefreshPodCountAsync(refreshInterval, cancellationToken);
            await RefreshTaskCountOverrideAsync(cancellationToken);

            int taskCount = Math.Max(0, _taskCountOverride ?? staticTaskCount);
            if (taskCount > 0)
            {
                taskCount = Math.Max(taskCount, _podCount);
            }

            return (taskCount, _podCount);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RefreshPodCountAsync(TimeSpan refreshInterval, CancellationToken cancellationToken)
    {
        try
        {
            _podCount = await _repository.GetPodCountAsync(
                _instanceId,
                refreshInterval + HeartbeatGracePeriod,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to refresh Events pod count; retaining the last successful count of {PodCount}.", _podCount);
        }
    }

    private async Task RefreshTaskCountOverrideAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyDictionary<string, string> configuration = await _repository.GetConfigAsync(cancellationToken);
            bool foundTaskCount = false;
            string taskCountValue = string.Empty;

            foreach (KeyValuePair<string, string> setting in configuration)
            {
                if (string.Equals(setting.Key, TaskCountConfigKey, StringComparison.OrdinalIgnoreCase))
                {
                    foundTaskCount = true;
                    taskCountValue = setting.Value;
                    break;
                }
            }

            if (!foundTaskCount)
            {
                _taskCountOverride = null;
                return;
            }

            if (int.TryParse(taskCountValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int taskCount)
                && taskCount >= 0)
            {
                _taskCountOverride = taskCount;
                return;
            }

            _taskCountOverride = null;
            _logger.LogWarning(
                "Ignoring invalid dynamic task count value {TaskCountValue}; using static configuration.",
                taskCountValue);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to refresh Events dynamic configuration; retaining the last successful task count override.");
        }
    }
}
