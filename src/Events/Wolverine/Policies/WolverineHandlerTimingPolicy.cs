using System.Collections.Generic;

using Altinn.Platform.Events.Wolverine.Middleware;

using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;

using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Altinn.Platform.Events.Wolverine.Policies;

/// <summary>
/// Applies handler timing middleware to Wolverine message handler chains.
/// </summary>
public sealed class WolverineHandlerTimingPolicy : IHandlerPolicy
{
    /// <inheritdoc/>
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            chain.Middleware.Insert(
                0,
                new global::Wolverine.Middleware.TryFinallyWrapperFrame(
                    new MethodCall(typeof(WolverineHandlerTimingMiddleware), nameof(WolverineHandlerTimingMiddleware.Before)),
                    [new MethodCall(typeof(WolverineHandlerTimingMiddleware), nameof(WolverineHandlerTimingMiddleware.After))]));
        }
    }
}
