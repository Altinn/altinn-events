using Wolverine.Attributes;

namespace SubscriptionProbe.Wolverine;

/// <summary>
/// Subscription fields needed by the probe handler in the Events function app.
/// </summary>
public record ProbeSubscription(int Id, Uri EndPoint, string? Consumer);

/// <summary>
/// Mirrors <c>Altinn.Platform.Events.Functions.Wolverine.Commands.ProbeSubscriptionCommand</c> in the
/// Events function app. The message identity is pinned to that type's full CLR name because Wolverine's
/// Azure Service Bus transport identifies message types on the wire by full CLR name by default, and
/// this command must route to the same handler regardless of which app's copy of the type is compiled.
/// </summary>
/// <param name="Subscription">The subscription to probe.</param>
[MessageIdentity("Altinn.Platform.Events.Functions.Wolverine.Commands.ProbeSubscriptionCommand")]
public record ProbeSubscriptionCommand(ProbeSubscription Subscription);
