using System;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;

namespace Altinn.Platform.Events.Services.Interfaces;

/// <summary>
/// Retrieves the effective dynamic processing configuration for this Events instance.
/// </summary>
public interface IDynamicConfigService
{
    /// <summary>
    /// Gets the global task count and the current pod count.
    /// </summary>
    /// <param name="staticTaskCount">The configured task count to use when no dynamic override exists.</param>
    /// <param name="refreshInterval">The interval between pod heartbeats.</param>
    /// <param name="cancellationToken">A token that can cancel the operation.</param>
    /// <returns>The global task count and current pod count.</returns>
    Task<(int TaskCount, int PodCount)> GetDynamicConfigAsync(
        int staticTaskCount,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken);

    /// <summary>Gets the per-pod listener counts after refreshing the shared pod and configuration state.</summary>
    Task<(int Registration, int Outbound, int Validation)> GetListenerCountsAsync(
        WolverineSettings settings,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken);
}
