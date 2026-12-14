using System;
using System.Diagnostics.CodeAnalysis;

using Altinn.Platform.Events.BackgroundServices;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Wolverine.Commands;
using Altinn.Platform.Events.Wolverine.Policies;
using Altinn.Platform.Events.Wolverine.Publishers;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using Wolverine;
using Wolverine.AzureServiceBus;

namespace Altinn.Platform.Events.Extensions;

/// <summary>
/// Provides extension methods for registering Wolverine and its Azure Service Bus wiring.
/// </summary>
[ExcludeFromCodeCoverage]
public static class WolverineServiceCollectionExtensions
{
    /// <summary>
    /// Validates the Wolverine settings, adds Wolverine with its Azure Service Bus transport, and registers
    /// the outbound publisher plus the flag-driven publishers and listeners for the other queues.
    /// </summary>
    /// <remarks>
    /// The Azure Service Bus transport and the outbound publisher are always configured, since registered
    /// events are always forwarded to the outbound queue.
    /// </remarks>
    /// <exception cref="OptionsValidationException">The Wolverine settings are missing or invalid.</exception>
    public static void AddWolverineServices(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        WolverineSettings wolverineSettings = config.GetSection("WolverineSettings").Get<WolverineSettings>() ?? new WolverineSettings();
        bool dynamicListeners = config.GetValue<bool>("PostgreSQLSettings:EnableDBConnection");

        ValidateSettings(wolverineSettings, dynamicListeners);

        services.AddWolverine(opts =>
        {
            opts.ConfigureEventsDefaults(env, wolverineSettings.ServiceBusConnectionString);

            AddRegistrationPublisher(wolverineSettings, opts);
            AddOutboundPublisher(wolverineSettings, opts);
            AddValidationPublisher(wolverineSettings, opts);

            AddRegistrationListener(wolverineSettings, opts, dynamicListeners);
            AddOutboundListener(wolverineSettings, opts, dynamicListeners);
            AddValidationListener(wolverineSettings, opts, dynamicListeners);
        });

        if (dynamicListeners &&
            (wolverineSettings.EnableRegistrationListener || wolverineSettings.EnableOutboundListener || wolverineSettings.EnableValidationListener))
        {
            services.AddSingleton(wolverineSettings);
            services.AddHostedService<WolverineListenerConfigurationService>();
        }

        RegisterRegistrationEventPublisher(services, wolverineSettings);
        RegisterSubscriptionValidationPublisher(services, wolverineSettings);
    }

    /// <summary>
    /// Throws an <see cref="OptionsValidationException"/> listing every problem found by
    /// <see cref="WolverineSettingsValidator"/>. Runs before Wolverine is configured, so startup fails with
    /// a clear message instead of an error from deep inside the Azure Service Bus transport.
    /// </summary>
    internal static void ValidateSettings(WolverineSettings settings, bool dynamicListenerCounts)
    {
        ValidateOptionsResult result = new WolverineSettingsValidator(dynamicListenerCounts).Validate(Options.DefaultName, settings);

        if (result.Failed)
        {
            throw new OptionsValidationException(Options.DefaultName, typeof(WolverineSettings), result.Failures);
        }
    }

    private static void AddRegistrationPublisher(WolverineSettings settings, WolverineOptions opts)
    {
        if (!settings.EnableRegistrationPublisher)
        {
            return;
        }

        opts.PublishMessage<RegisterEventCommand>()
            .ToAzureServiceBusQueue(settings.RegistrationQueueName)
            .SendInline();
    }

    private static void AddOutboundPublisher(WolverineSettings settings, WolverineOptions opts)
    {
        opts.PublishMessage<OutboundEventCommand>()
            .ToAzureServiceBusQueue(settings.OutboundQueueName)
            .SendInline();
    }

    private static void AddValidationPublisher(WolverineSettings settings, WolverineOptions opts)
    {
        if (!settings.EnableValidationPublisher)
        {
            return;
        }

        opts.PublishMessage<ValidateSubscriptionCommand>()
            .ToAzureServiceBusQueue(settings.ValidationQueueName)
            .SendInline();
    }

    private static void AddRegistrationListener(WolverineSettings settings, WolverineOptions opts, bool dynamicListeners)
    {
        if (!settings.EnableRegistrationListener)
        {
            return;
        }

        opts.ListenToAzureServiceBusQueue(settings.RegistrationQueueName)
            .MaximumConcurrentCalls(settings.MaximumConcurrentCalls)
            .ListenerCount(dynamicListeners ? Math.Max(1, settings.RegistrationListenerCount) : settings.RegistrationListenerCount)
            .ProcessInline();
        opts.Policies.Add(new RegistrationEventHandlerPolicy(settings));
    }

    private static void AddOutboundListener(WolverineSettings settings, WolverineOptions opts, bool dynamicListeners)
    {
        if (!settings.EnableOutboundListener)
        {
            return;
        }

        opts.ListenToAzureServiceBusQueue(settings.OutboundQueueName)
            .MaximumConcurrentCalls(settings.MaximumConcurrentCalls)
            .ListenerCount(dynamicListeners ? Math.Max(1, settings.OutboundListenerCount) : settings.OutboundListenerCount)
            .ProcessInline();
        opts.Policies.Add(new OutboundEventHandlerPolicy(settings));
    }

    private static void AddValidationListener(WolverineSettings settings, WolverineOptions opts, bool dynamicListeners)
    {
        if (!settings.EnableValidationListener)
        {
            return;
        }

        opts.ListenToAzureServiceBusQueue(settings.ValidationQueueName)
            .MaximumConcurrentCalls(settings.MaximumConcurrentCalls)
            .ListenerCount(dynamicListeners ? Math.Max(1, settings.ValidationListenerCount) : settings.ValidationListenerCount)
            .ProcessInline();
        opts.Policies.Add(new ValidationEventHandlerPolicy(settings));
    }

    /// <summary>
    /// Registers the ASB or legacy Storage Queue implementation of <see cref="IRegistrationEventPublisher"/>,
    /// depending on <see cref="WolverineSettings.EnableRegistrationPublisher"/>. Internal (rather than private)
    /// so it can be tested directly without going through <see cref="AddWolverineServices"/> and its Azure
    /// Service Bus transport setup.
    /// </summary>
    internal static void RegisterRegistrationEventPublisher(IServiceCollection services, WolverineSettings settings)
    {
        if (settings.EnableRegistrationPublisher)
        {
            services.AddScoped<IRegistrationEventPublisher, RegistrationEventPublisher>();
        }
        else
        {
            services.AddScoped<IRegistrationEventPublisher, StorageQueueRegistrationEventPublisher>();
        }
    }

    /// <summary>
    /// Registers the ASB or legacy Storage Queue implementation of <see cref="ISubscriptionValidationPublisher"/>,
    /// depending on <see cref="WolverineSettings.EnableValidationPublisher"/>. Internal (rather than private)
    /// so it can be tested directly without going through <see cref="AddWolverineServices"/> and its Azure
    /// Service Bus transport setup.
    /// </summary>
    internal static void RegisterSubscriptionValidationPublisher(IServiceCollection services, WolverineSettings settings)
    {
        if (settings.EnableValidationPublisher)
        {
            services.AddScoped<ISubscriptionValidationPublisher, SubscriptionValidationPublisher>();
        }
        else
        {
            services.AddScoped<ISubscriptionValidationPublisher, StorageQueueSubscriptionValidationPublisher>();
        }
    }
}
