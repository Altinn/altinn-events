#nullable enable

using System;
using System.Collections.Generic;

using Altinn.Platform.Events.Clients.Interfaces;
using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Extensions;
using Altinn.Platform.Events.Wolverine.Publishers;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using Moq;

using Wolverine;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingExtensions;

/// <summary>
/// A collection of tests verifying the startup validation and the flag-driven Azure Service Bus vs.
/// legacy Storage Queue publisher DI-swap in <see cref="WolverineServiceCollectionExtensions"/>.
/// </summary>
/// <remarks>
/// The publisher tests call the registration helpers directly rather than going through
/// <see cref="WolverineServiceCollectionExtensions.AddWolverineServices"/>, since that also configures
/// Wolverine's Azure Service Bus transport — resolving a service that depends on <see cref="IMessageBus"/>
/// from a container built that way can trigger a real broker connection attempt, which is not something
/// a unit test should depend on. The startup validation tests call
/// <see cref="WolverineServiceCollectionExtensions.AddWolverineServices"/> but never build the container.
/// </remarks>
public class WolverineServiceCollectionExtensionsTests
{
    private const string EmulatorConnectionString =
        "Endpoint=sb://127.0.0.1;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    [Fact]
    public void AddWolverineServices_MissingConnectionString_ThrowsWithConfigKey()
    {
        // Arrange
        IConfiguration config = BuildConfiguration(new Dictionary<string, string?>
        {
            ["WolverineSettings:ServiceBusConnectionString"] = null
        });

        // Act
        var exception = Assert.Throws<OptionsValidationException>(
            () => new ServiceCollection().AddWolverineServices(config, new Mock<IHostEnvironment>().Object));

        // Assert
        Assert.Contains("WolverineSettings:ServiceBusConnectionString", exception.Message);
    }

    [Fact]
    public void AddWolverineServices_EmptyOutboundQueueName_ThrowsWithConfigKey()
    {
        // Arrange
        IConfiguration config = BuildConfiguration(new Dictionary<string, string?>
        {
            ["WolverineSettings:OutboundQueueName"] = string.Empty
        });

        // Act
        var exception = Assert.Throws<OptionsValidationException>(
            () => new ServiceCollection().AddWolverineServices(config, new Mock<IHostEnvironment>().Object));

        // Assert
        Assert.Contains("WolverineSettings:OutboundQueueName", exception.Message);
    }

    [Fact]
    public void AddWolverineServices_MissingWolverineSection_Throws()
    {
        // Arrange
        IConfiguration config = new ConfigurationBuilder().Build();

        // Act
        var exception = Assert.Throws<OptionsValidationException>(
            () => new ServiceCollection().AddWolverineServices(config, new Mock<IHostEnvironment>().Object));

        // Assert
        Assert.Contains("WolverineSettings:ServiceBusConnectionString", exception.Message);
        Assert.Contains("WolverineSettings:OutboundQueueName", exception.Message);
    }

    /// <summary>
    /// While Events.Functions owns outbound delivery (before #1076), the API runs with its outbound listener
    /// disabled. Startup must accept that configuration.
    /// </summary>
    [Fact]
    public void AddWolverineServices_FunctionsOwnsOutbound_DoesNotThrow()
    {
        // Arrange
        IConfiguration config = BuildConfiguration(new Dictionary<string, string?>
        {
            ["WolverineSettings:EnableOutboundListener"] = "false"
        });

        var services = new ServiceCollection();

        // Act
        var exception = Record.Exception(() => services.AddWolverineServices(config, new Mock<IHostEnvironment>().Object));

        // Assert
        Assert.Null(exception);
    }

    [Fact]
    public void RegisterRegistrationEventPublisher_PublisherEnabled_RegistersAsbPublisher()
    {
        // Arrange
        var provider = BuildProvider(settings => settings.EnableRegistrationPublisher = true);

        // Act
        var publisher = provider.GetRequiredService<IRegistrationEventPublisher>();

        // Assert
        Assert.IsType<RegistrationEventPublisher>(publisher);
    }

    [Fact]
    public void RegisterRegistrationEventPublisher_PublisherDisabled_RegistersStorageQueuePublisher()
    {
        // Arrange
        var provider = BuildProvider(settings => settings.EnableRegistrationPublisher = false);

        // Act
        var publisher = provider.GetRequiredService<IRegistrationEventPublisher>();

        // Assert
        Assert.IsType<StorageQueueRegistrationEventPublisher>(publisher);
    }

    [Fact]
    public void RegisterSubscriptionValidationPublisher_PublisherEnabled_RegistersAsbPublisher()
    {
        // Arrange
        var provider = BuildProvider(settings => settings.EnableValidationPublisher = true);

        // Act
        var publisher = provider.GetRequiredService<ISubscriptionValidationPublisher>();

        // Assert
        Assert.IsType<SubscriptionValidationPublisher>(publisher);
    }

    [Fact]
    public void RegisterSubscriptionValidationPublisher_PublisherDisabled_RegistersStorageQueuePublisher()
    {
        // Arrange
        var provider = BuildProvider(settings => settings.EnableValidationPublisher = false);

        // Act
        var publisher = provider.GetRequiredService<ISubscriptionValidationPublisher>();

        // Assert
        Assert.IsType<StorageQueueSubscriptionValidationPublisher>(publisher);
    }

    /// <summary>
    /// Builds configuration mirroring the Wolverine section in src/Events/appsettings.json, with the given overrides.
    /// </summary>
    private static IConfiguration BuildConfiguration(Dictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["WolverineSettings:EnableRegistrationPublisher"] = "true",
            ["WolverineSettings:EnableValidationPublisher"] = "true",
            ["WolverineSettings:EnableRegistrationListener"] = "true",
            ["WolverineSettings:EnableOutboundListener"] = "false",
            ["WolverineSettings:EnableValidationListener"] = "false",
            ["WolverineSettings:ServiceBusConnectionString"] = EmulatorConnectionString,
            ["WolverineSettings:RegistrationQueueName"] = "altinn.events.register",
            ["WolverineSettings:ValidationQueueName"] = "altinn.events.subscription.validation",
            ["WolverineSettings:OutboundQueueName"] = "altinn.events.outbound"
        };

        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ServiceProvider BuildProvider(Action<WolverineSettings> configureSettings)
    {
        var settings = new WolverineSettings();
        configureSettings(settings);

        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IMessageBus>().Object);
        services.AddSingleton(new Mock<IEventsQueueClient>().Object);

        WolverineServiceCollectionExtensions.RegisterRegistrationEventPublisher(services, settings);
        WolverineServiceCollectionExtensions.RegisterSubscriptionValidationPublisher(services, settings);

        return services.BuildServiceProvider();
    }
}
