using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Altinn.Platform.Events.Repository;

/// <summary>
/// Persists pod heartbeats and reads processing configuration overrides.
/// </summary>
public interface IDynamicConfigRepository
{
    /// <summary>
    /// Refreshes the current pod, removes expired registrations, and returns the active pod count.
    /// </summary>
    Task<int> GetPodCountAsync(Guid podId, TimeSpan heartbeatTimeout, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the stored configuration overrides as flat configuration keys and values.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetConfigAsync(CancellationToken cancellationToken);
}
