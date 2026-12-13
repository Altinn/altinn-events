namespace Altinn.Platform.Events.Configuration;

/// <summary>
/// Represents settings for configuring Wolverine integration.
/// </summary>
public class WolverineSettings
{
    /// <summary>
    /// Enables the Azure Service Bus publisher for the registration event, instead of the legacy Storage Queue.
    /// </summary>
    public bool EnableRegistrationPublisher { get; set; } = false;

    /// <summary>
    /// Enables the Azure Service Bus publisher for the subscription validation event, instead of the legacy Storage Queue.
    /// </summary>
    public bool EnableValidationPublisher { get; set; } = false;

    /// <summary>
    /// Enables the Wolverine listener on the registration queue.
    /// </summary>
    public bool EnableRegistrationListener { get; set; } = false;

    /// <summary>
    /// Enables the Wolverine listener on the outbound queue.
    /// </summary>
    /// <remarks>
    /// Registered events are always published to the outbound queue, regardless of this flag. Exactly one
    /// app must consume that queue: Events.Functions while it owns outbound delivery, then this API after
    /// the cutover in #1076. Keep this flag off until Events.Functions' outbound listener has been turned
    /// off. Startup validation only sees this app's settings, so it cannot verify that the queue has a
    /// consumer.
    /// </remarks>
    public bool EnableOutboundListener { get; set; } = false;

    /// <summary>
    /// Enables the Wolverine listener on the subscription validation queue.
    /// </summary>
    public bool EnableValidationListener { get; set; } = false;

    /// <summary>
    /// Connection string for Azure Service Bus. Always required, since registered events are always
    /// forwarded to the outbound queue.
    /// </summary>
    public string ServiceBusConnectionString { get; set; }

    /// <summary>
    /// Azure Service Bus queue name for event registration.
    /// </summary>
    public string RegistrationQueueName { get; set; }

    /// <summary>
    /// Target total number of listeners across API pods when the database is enabled; otherwise per pod.
    /// Kept low by default: this queue's listener competes with the registration HTTP endpoint for the same
    /// process's CPU/DB-connection/thread-pool capacity, and perf testing showed registration
    /// throughput drops sharply as this count rises (see perftesting/ for the load-test results).
    /// </summary>
    public int RegistrationListenerCount { get; set; } = 40;

    /// <summary>
    /// Retry policy configuration for the registration queue.
    /// </summary>
    public QueueRetryPolicy RegistrationQueuePolicy { get; set; } = new();

    /// <summary>
    /// Azure Service Bus queue name for event Validation.
    /// </summary>
    public string ValidationQueueName { get; set; }

    /// <summary>
    /// Target total number of validation listeners across API pods when the database is enabled;
    /// otherwise per pod. This does not configure Events.Functions.
    /// </summary>
    public int ValidationListenerCount { get; set; } = 40;

    /// <summary>
    /// Retry policy configuration for the validation queue.
    /// </summary>
    public QueueRetryPolicy ValidationQueuePolicy { get; set; } = new();

    /// <summary>
    /// Azure Service Bus queue name for event outbound. Always required, since registered events are
    /// always forwarded to this queue.
    /// </summary>
    public string OutboundQueueName { get; set; }

    /// <summary>
    /// Target total number of outbound listeners across API pods when the database is enabled;
    /// otherwise per pod. This does not configure Events.Functions.
    /// </summary>
    public int OutboundListenerCount { get; set; } = 40;

    /// <summary>
    /// Retry policy configuration for the outbound queue.
    /// </summary>
    public QueueRetryPolicy OutboundQueuePolicy { get; set; } = new();

    /// <summary>
    /// Gets or sets the maximum number of calls that can run concurrently.
    /// </summary>
    public int MaximumConcurrentCalls { get; set; } = 20;
}
