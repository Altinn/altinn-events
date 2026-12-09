#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.Options;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingConfiguration;

/// <summary>
/// A collection of tests verifying the startup validation in <see cref="WolverineSettingsValidator"/>.
/// </summary>
public class WolverineSettingsValidatorTests
{
    private const string EmulatorConnectionString =
        "Endpoint=sb://127.0.0.1;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    private const string SharedAccessSignature =
        "SharedAccessSignature sr=https%3a%2f%2fexample.servicebus.windows.net%2f&sig=c2lnbmF0dXJl&se=4102444800&skn=Root";

    private readonly WolverineSettingsValidator _validator = new();

    /// <summary>
    /// The supported deployment while Events.Functions owns outbound delivery (before #1076): the API
    /// publishes to the outbound queue but does not listen on it.
    /// </summary>
    [Fact]
    public void Validate_FunctionsOwnsOutbound_ApiListenerDisabled_Succeeds()
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = false;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    /// <summary>
    /// The deployment after the cutover in #1076: the API both publishes to and listens on the outbound queue.
    /// </summary>
    [Fact]
    public void Validate_ApiOwnsOutbound_ApiListenerEnabled_Succeeds()
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = true;
        settings.EnableValidationListener = true;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validate_AllFlagsDisabled_OnlyConnectionStringAndOutboundQueueRequired()
    {
        // Arrange
        WolverineSettings settings = new()
        {
            ServiceBusConnectionString = EmulatorConnectionString,
            OutboundQueueName = "altinn.events.outbound"
        };

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_MissingConnectionString_FailsWithConfigKey(string? connectionString)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.ServiceBusConnectionString = connectionString;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:ServiceBusConnectionString' is required", failure);
    }

    /// <summary>
    /// Even with every publisher and listener flag off, registered events are still forwarded to the outbound
    /// queue, so the connection string must not become optional.
    /// </summary>
    [Fact]
    public void Validate_AllFlagsDisabledWithoutConnectionString_Fails()
    {
        // Arrange
        WolverineSettings settings = new()
        {
            OutboundQueueName = "altinn.events.outbound"
        };

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains("WolverineSettings:ServiceBusConnectionString"));
    }

    [Theory]
    [InlineData("not-a-connection-string")]
    [InlineData("SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=secret-value")]
    public void Validate_InvalidConnectionString_FailsWithoutEchoingValue(string connectionString)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.ServiceBusConnectionString = connectionString;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:ServiceBusConnectionString' is not a valid Azure Service Bus connection string", failure);
        Assert.DoesNotContain("secret-value", failure);
    }

    /// <summary>
    /// <see cref="ServiceBusConnectionStringProperties.Parse"/> accepts these, but <see cref="ServiceBusClient"/>
    /// rejects them. The validator must catch them first, with an error that names the configuration key.
    /// </summary>
    [Theory]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;")]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey")]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;SharedAccessKey=secret-value")]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=secret-value;SharedAccessSignature=" + SharedAccessSignature)]
    public void Validate_IncompleteOrConflictingCredentials_FailsLikeServiceBusClient(string connectionString)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.ServiceBusConnectionString = connectionString;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("needs either SharedAccessKeyName and SharedAccessKey, or SharedAccessSignature", failure);
        Assert.DoesNotContain("secret-value", failure);
        Assert.ThrowsAny<ArgumentException>(() => new ServiceBusClient(connectionString));
    }

    [Theory]
    [InlineData(EmulatorConnectionString)]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2VjcmV0")]
    [InlineData("Endpoint=sb://example.servicebus.windows.net/;SharedAccessSignature=" + SharedAccessSignature)]
    public async Task Validate_CompleteCredentials_SucceedsLikeServiceBusClient(string connectionString)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.ServiceBusConnectionString = connectionString;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
        await using ServiceBusClient client = new(connectionString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyOutboundQueueName_FailsWithConfigKey(string? queueName)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.OutboundQueueName = queueName;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:OutboundQueueName' is required", failure);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Validate_RegistrationQueueUsedWithoutName_Fails(bool publisherEnabled, bool listenerEnabled)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableRegistrationPublisher = publisherEnabled;
        settings.EnableRegistrationListener = listenerEnabled;
        settings.RegistrationQueueName = string.Empty;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:RegistrationQueueName' is required", failure);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Validate_ValidationQueueUsedWithoutName_Fails(bool publisherEnabled, bool listenerEnabled)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableValidationPublisher = publisherEnabled;
        settings.EnableValidationListener = listenerEnabled;
        settings.ValidationQueueName = null;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:ValidationQueueName' is required", failure);
    }

    [Fact]
    public void Validate_UnusedQueueNamesMissing_Succeeds()
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableRegistrationPublisher = false;
        settings.EnableRegistrationListener = false;
        settings.EnableValidationPublisher = false;
        settings.EnableValidationListener = false;
        settings.RegistrationQueueName = null;
        settings.ValidationQueueName = null;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_EnabledListenerWithNonPositiveCount_Fails(int listenerCount)
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = true;
        settings.OutboundListenerCount = listenerCount;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:OutboundListenerCount' must be at least 1", failure);
    }

    /// <summary>
    /// With dynamic listener counts (database enabled), 0 is a valid target that pauses the listener.
    /// </summary>
    [Fact]
    public void Validate_DynamicCounts_EnabledListenerWithZeroCount_Succeeds()
    {
        // Arrange
        WolverineSettingsValidator validator = new(dynamicListenerCounts: true);
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = true;
        settings.OutboundListenerCount = 0;

        // Act
        ValidateOptionsResult result = validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validate_DynamicCounts_EnabledListenerWithNegativeCount_Fails()
    {
        // Arrange
        WolverineSettingsValidator validator = new(dynamicListenerCounts: true);
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = true;
        settings.OutboundListenerCount = -1;

        // Act
        ValidateOptionsResult result = validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        string failure = Assert.Single(result.Failures);
        Assert.Contains("'WolverineSettings:OutboundListenerCount' must be at least 0", failure);
    }

    [Fact]
    public void Validate_DisabledListenerWithZeroCount_Succeeds()
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.EnableOutboundListener = false;
        settings.OutboundListenerCount = 0;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validate_SeveralProblems_ReportsAllOfThem()
    {
        // Arrange
        WolverineSettings settings = CreateValidSettings();
        settings.ServiceBusConnectionString = null;
        settings.OutboundQueueName = null;
        settings.RegistrationQueueName = null;

        // Act
        ValidateOptionsResult result = _validator.Validate(Options.DefaultName, settings);

        // Assert
        Assert.True(result.Failed);
        Assert.Equal(3, result.Failures.Count());
    }

    [Fact]
    public void Validate_NullSettings_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _validator.Validate(Options.DefaultName, null!));
    }

    /// <summary>
    /// Mirrors the publisher/listener flags in src/Events/appsettings.json.
    /// </summary>
    private static WolverineSettings CreateValidSettings() => new()
    {
        EnableRegistrationPublisher = true,
        EnableValidationPublisher = true,
        EnableRegistrationListener = true,
        EnableOutboundListener = false,
        EnableValidationListener = false,
        ServiceBusConnectionString = EmulatorConnectionString,
        RegistrationQueueName = "altinn.events.register",
        ValidationQueueName = "altinn.events.subscription.validation",
        OutboundQueueName = "altinn.events.outbound"
    };
}
