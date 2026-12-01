using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Services.Interfaces;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Wolverine.Runtime;
using Wolverine.Transports;

namespace Altinn.Platform.Events.BackgroundServices;

/// <summary>Applies the shared per-pod listener allocation to the running Wolverine endpoints.</summary>
public sealed class WolverineListenerConfigurationService(
    IWolverineRuntime runtime,
    IDynamicConfigService dynamicConfig,
    WolverineSettings settings,
    ILogger<WolverineListenerConfigurationService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisabledPause = TimeSpan.FromDays(30);
    private readonly Dictionary<Uri, int> _appliedCounts = new();
    private readonly HashSet<Uri> _disabled = new();
    private readonly HashSet<Uri> _pendingRestarts = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(RefreshInterval);
        try
        {
            do
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Failed to refresh Wolverine listener configuration.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Refreshes and applies the listener counts for each enabled queue.</summary>
    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var counts = await dynamicConfig.GetListenerCountsAsync(settings, RefreshInterval, cancellationToken);
            if (settings.EnableRegistrationListener)
            {
                await ApplySafelyAsync(settings.RegistrationQueueName, counts.Registration, cancellationToken);
            }

            if (settings.EnableOutboundListener)
            {
                await ApplySafelyAsync(settings.OutboundQueueName, counts.Outbound, cancellationToken);
            }

            if (settings.EnableValidationListener)
            {
                await ApplySafelyAsync(settings.ValidationQueueName, counts.Validation, cancellationToken);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task ApplySafelyAsync(string queueName, int desiredCount, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri uri = new($"asb://queue/{Uri.EscapeDataString(queueName)}");
            IListeningAgent agent = runtime.Endpoints.FindListeningAgent(uri)
                ?? throw new InvalidOperationException($"Wolverine listener for {uri} was not found.");

            if (desiredCount == 0)
            {
                // Replace any earlier Wolverine pause timer so it cannot resume a disabled listener.
                await agent.PauseWithDrainAsync(DisabledPause);
                if (agent.Status != ListeningStatus.Paused)
                {
                    throw new InvalidOperationException($"Wolverine listener for {uri} did not pause.");
                }

                _disabled.Add(uri);
                _pendingRestarts.Remove(uri);
                _appliedCounts[uri] = 0;
                return;
            }

            bool wasDisabled = _disabled.Contains(uri);
            _appliedCounts.TryAdd(uri, agent.Endpoint.ListenerCount);
            int previousCount = _appliedCounts[uri];
            agent.Endpoint.ListenerCount = desiredCount;
            if (wasDisabled)
            {
                await agent.StartAsync();
                if (agent.Status != ListeningStatus.Accepting)
                {
                    throw new InvalidOperationException($"Wolverine listener for {uri} did not restart.");
                }

                _disabled.Remove(uri);
            }
            else if (previousCount != desiredCount || _pendingRestarts.Contains(uri))
            {
                // A Wolverine-managed pause resumes with the changed count; do not override it.
                if (agent.Status == ListeningStatus.Accepting || agent.Status == ListeningStatus.Stopped)
                {
                    _pendingRestarts.Add(uri);
                    await agent.RestartAsync();
                    if (agent.Status != ListeningStatus.Accepting)
                    {
                        throw new InvalidOperationException($"Wolverine listener for {uri} did not restart.");
                    }
                }
            }

            _pendingRestarts.Remove(uri);
            _appliedCounts[uri] = desiredCount;
            if (previousCount != desiredCount || wasDisabled)
            {
                logger.LogInformation("Set Wolverine listener count for {Queue} to {ListenerCount} on this pod.", queueName, desiredCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to apply Wolverine listener count {ListenerCount} for {Queue}; will retry.", desiredCount, queueName);
        }
    }
}
