using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Services.Interfaces;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Altinn.Platform.Events.BackgroundServices;

/// <summary>
/// Polls for registered events and forwards them to outbound delivery. Distributes the configured
/// <see cref="EventsProcessingSettings.TaskCount"/> across active pods, with each polling loop resolving
/// a scoped <see cref="IRegisteredEventsProcessingService"/> per iteration.
/// </summary>
/// <remarks>
/// Only the first (primary) task polls unconditionally. Additional tasks stay idle until the
/// primary task observes a sustained backlog (<see cref="EventsProcessingSettings.RampUpLimit"/>
/// consecutive successful claims), at which point they start polling too. This avoids running
/// <see cref="EventsProcessingSettings.TaskCount"/> concurrent pollers at all times when the
/// actual event volume is low.
/// </remarks>
public class RegisteredEventsBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<EventsProcessingSettings> settings,
    ILogger<RegisteredEventsBackgroundService> logger,
    IDynamicConfigService dynamicConfigService = null) : BackgroundService
{
    private static readonly TimeSpan _refreshInterval = TimeSpan.FromMinutes(1);
    private readonly EventsProcessingSettings _settings = settings.Value;
    private readonly ManyEventsLately _manyEventsLately = new();
    private readonly List<Worker> _workers = new();

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(_refreshInterval);
            do
            {
                try
                {
                    await RefreshWorkersAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    logger.LogError(e, "// RegisteredEventsBackgroundService // Failed to refresh worker configuration; retaining the current workers.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Do nothing; the service is shutting down. The workers will be cancelled in the finally block below.
        }
        finally
        {
            await ReconcileWorkersAsync(0, CancellationToken.None);
        }
    }

    /// <summary>Refreshes the cluster configuration and reconciles this pod's workers.</summary>
    /// <param name="stoppingToken">Token used to cancel the refresh and workers.</param>
    internal async Task RefreshWorkersAsync(CancellationToken stoppingToken)
    {
        int desiredCount = Math.Max(0, _settings.TaskCount);
        if (dynamicConfigService != null)
        {
            var (taskCount, podCount) = await dynamicConfigService.GetDynamicConfigAsync(_settings.TaskCount, _refreshInterval, stoppingToken);
            desiredCount = taskCount / podCount;
        }

        await ReconcileWorkersAsync(desiredCount, stoppingToken);
    }

    private async Task ReconcileWorkersAsync(int desiredCount, CancellationToken stoppingToken)
    {
        logger.LogError("Reconcile debug: desiredCount={desiredCount}, currentCount={currentCount}", desiredCount, _workers.Count);
        if (desiredCount > 0 && !stoppingToken.IsCancellationRequested && _workers.Any(worker => worker.Task.IsCompleted))
        {
            logger.LogError("// RegisteredEventsBackgroundService // A processing worker stopped unexpectedly; restarting the worker group.");
            await StopWorkersAsync(0);
        }

        if (desiredCount < _workers.Count)
        {
            await StopWorkersAsync(desiredCount);
        }

        while (_workers.Count < desiredCount && !stoppingToken.IsCancellationRequested)
        {
            bool isPrimary = _workers.Count == 0;
            CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task task = Task.Run(() => RunProcessingLoop(isPrimary, cancellation.Token), CancellationToken.None);
            _workers.Add(new Worker(cancellation, task));
        }
    }

    private async Task StopWorkersAsync(int firstWorkerToStop)
    {
        if (firstWorkerToStop < _workers.Count)
        {
            var removedWorkers = _workers.GetRange(firstWorkerToStop, _workers.Count - firstWorkerToStop);
            foreach (var worker in removedWorkers)
            {
                await worker.Cancellation.CancelAsync();
            }

            try
            {
                await Task.WhenAll(removedWorkers.Select(worker => worker.Task));
            }
            catch (OperationCanceledException) when (removedWorkers.All(worker => !worker.Task.IsFaulted))
            {
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "// RegisteredEventsBackgroundService // A processing worker failed.");
            }
            finally
            {
                foreach (var worker in removedWorkers)
                {
                    worker.Cancellation.Dispose();
                }

                _workers.RemoveRange(firstWorkerToStop, removedWorkers.Count);
                if (firstWorkerToStop == 0)
                {
                    _manyEventsLately.Set(false);
                }
            }
        }
    }

    private sealed record Worker(CancellationTokenSource Cancellation, Task Task);

    private async Task RunProcessingLoop(bool isFirstInstance, CancellationToken stoppingToken)
    {
        TimeSpan idleDelay = TimeSpan.FromSeconds(isFirstInstance
            ? _settings.PrimaryTaskIdleDelaySeconds
            : _settings.AdditionalTasksIdleDelaySeconds);

        int consecutiveClaims = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                IterationResult result = await RunSingleIterationAsync(isFirstInstance, consecutiveClaims, stoppingToken);
                consecutiveClaims = result.ConsecutiveClaims;

                if (result.ShouldIdle && !stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(idleDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "// RegisteredEventsBackgroundService // RunProcessingLoop // Unhandled error.");

                if (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(idleDelay, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Runs a single polling iteration: either idles (if this is a non-primary task waiting
    /// for ramp-up) or attempts to claim and process one event, updating the ramp-up state
    /// as needed.
    /// </summary>
    private async Task<IterationResult> RunSingleIterationAsync(bool isFirstInstance, int consecutiveClaims, CancellationToken stoppingToken)
    {
        // Additional (non-primary) tasks stay idle until the primary task has observed
        // a sustained backlog. This keeps polling load proportional to actual event volume
        // instead of always running TaskCount concurrent pollers.
        if (!isFirstInstance && !_manyEventsLately.Get())
        {
            return new IterationResult(ShouldIdle: true, ConsecutiveClaims: consecutiveClaims);
        }

        using IServiceScope scope = serviceScopeFactory.CreateScope();
        IRegisteredEventsProcessingService processingService =
            scope.ServiceProvider.GetRequiredService<IRegisteredEventsProcessingService>();

        bool processed = await processingService.TryProcessEvent(stoppingToken);

        if (!processed)
        {
            if (isFirstInstance)
            {
                _manyEventsLately.Set(false);
            }

            return new IterationResult(ShouldIdle: true, ConsecutiveClaims: 0);
        }

        int updatedConsecutiveClaims = consecutiveClaims + 1;
        TrackRampUp(isFirstInstance, updatedConsecutiveClaims);
        return new IterationResult(ShouldIdle: false, ConsecutiveClaims: updatedConsecutiveClaims);
    }

    /// <summary>
    /// Flips the shared ramp-up flag once the primary task reaches <see cref="EventsProcessingSettings.RampUpLimit"/>
    /// consecutive successful claims, allowing additional tasks to start polling too.
    /// </summary>
    private void TrackRampUp(bool isFirstInstance, int consecutiveClaims)
    {
        if (isFirstInstance && consecutiveClaims >= _settings.RampUpLimit)
        {
            _manyEventsLately.Set(true);
        }
    }

    /// <summary>
    /// The outcome of a single <see cref="RunSingleIterationAsync"/> call.
    /// </summary>
    /// <param name="ShouldIdle">Whether the caller should idle-delay before the next iteration.</param>
    /// <param name="ConsecutiveClaims">The updated consecutive-successful-claims count.</param>
    private sealed record IterationResult(bool ShouldIdle, int ConsecutiveClaims);

    /// <summary>
    /// A thread-safe flag indicating whether there have been many events processed lately,
    /// used to ramp up additional polling tasks once the primary task detects sustained backlog.
    /// </summary>
    private sealed class ManyEventsLately
    {
        private bool _manyEventsLately;
        private readonly object _lock = new();

        /// <summary>
        /// Gets the value of the flag in a thread-safe manner.
        /// </summary>
        public bool Get()
        {
            lock (_lock)
            {
                return _manyEventsLately;
            }
        }

        /// <summary>
        /// Sets the value of the flag in a thread-safe manner.
        /// </summary>
        /// <param name="value">The value to set the flag to.</param>
        public void Set(bool value)
        {
            lock (_lock)
            {
                _manyEventsLately = value;
            }
        }
    }
}
