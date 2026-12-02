#nullable enable

using System;
using System.Collections.Generic;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.Options;

namespace Altinn.Platform.Events.Configuration;

/// <summary>
/// Validates <see cref="WolverineSettings"/> at startup, so that a missing or malformed Azure Service Bus
/// configuration fails fast with a clear error instead of surfacing later as undelivered events.
/// </summary>
/// <remarks>
/// <para>
/// Registered events are always forwarded from the database to the outbound Azure Service Bus queue, so the
/// Service Bus connection string and the outbound queue name are required in every deployment. Queue names
/// and listener counts for the registration and subscription-validation queues are only required when a
/// publisher or listener for that queue is enabled.
/// </para>
/// <para>
/// <see cref="WolverineSettings.EnableOutboundListener"/> is deliberately not required. While
/// Events.Functions owns outbound delivery (until the cutover in
/// <see href="https://github.com/Altinn/altinn-events/issues/1076">#1076</see>), the API runs with the
/// listener disabled. This validator only sees the API's own settings, so it cannot verify that another
/// app is consuming the outbound queue.
/// </para>
/// </remarks>
public class WolverineSettingsValidator : IValidateOptions<WolverineSettings>
{
    private const string SectionName = "WolverineSettings";

    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, WolverineSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> failures = [];

        ValidateConnectionString(options.ServiceBusConnectionString, failures);

        RequireQueueName(
            options.OutboundQueueName,
            nameof(WolverineSettings.OutboundQueueName),
            "registered events are always forwarded to the outbound Azure Service Bus queue",
            failures);

        if (options.EnableRegistrationPublisher || options.EnableRegistrationListener)
        {
            RequireQueueName(
                options.RegistrationQueueName,
                nameof(WolverineSettings.RegistrationQueueName),
                "the registration publisher or listener is enabled",
                failures);
        }

        if (options.EnableValidationPublisher || options.EnableValidationListener)
        {
            RequireQueueName(
                options.ValidationQueueName,
                nameof(WolverineSettings.ValidationQueueName),
                "the subscription validation publisher or listener is enabled",
                failures);
        }

        RequirePositiveListenerCount(
            options.EnableRegistrationListener, options.RegistrationListenerCount, nameof(WolverineSettings.RegistrationListenerCount), failures);
        RequirePositiveListenerCount(
            options.EnableOutboundListener, options.OutboundListenerCount, nameof(WolverineSettings.OutboundListenerCount), failures);
        RequirePositiveListenerCount(
            options.EnableValidationListener, options.ValidationListenerCount, nameof(WolverineSettings.ValidationListenerCount), failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateConnectionString(string? connectionString, List<string> failures)
    {
        string key = $"{SectionName}:{nameof(WolverineSettings.ServiceBusConnectionString)}";

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            failures.Add($"'{key}' is required: registered events are always forwarded to the outbound Azure Service Bus queue.");
            return;
        }

        try
        {
            ServiceBusConnectionStringProperties properties = ServiceBusConnectionStringProperties.Parse(connectionString);
            if (properties.Endpoint is null)
            {
                failures.Add($"'{key}' is not a valid Azure Service Bus connection string: it has no Endpoint.");
            }
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            // Don't echo the value itself: it contains the shared access key.
            failures.Add($"'{key}' is not a valid Azure Service Bus connection string.");
        }
    }

    private static void RequireQueueName(string? queueName, string propertyName, string reason, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(queueName))
        {
            failures.Add($"'{SectionName}:{propertyName}' is required: {reason}.");
        }
    }

    private static void RequirePositiveListenerCount(bool listenerEnabled, int listenerCount, string propertyName, List<string> failures)
    {
        if (listenerEnabled && listenerCount < 1)
        {
            failures.Add($"'{SectionName}:{propertyName}' must be at least 1 when the listener is enabled, but was {listenerCount}.");
        }
    }
}
