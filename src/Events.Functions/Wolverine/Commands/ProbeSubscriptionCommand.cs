using Altinn.Platform.Events.Models;

using Wolverine.Attributes;

namespace Altinn.Platform.Events.Functions.Wolverine.Commands;

/// <summary>
/// Represents a command to probe a subscription endpoint with a validation event without changing
/// the subscription. The message identity is pinned so the probe tool can publish the command
/// without referencing this assembly.
/// </summary>
/// <param name="Subscription">The subscription to probe.</param>
[MessageIdentity("Altinn.Platform.Events.Functions.Wolverine.Commands.ProbeSubscriptionCommand")]
public record ProbeSubscriptionCommand(
    Subscription Subscription);
