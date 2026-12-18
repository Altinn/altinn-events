using System.Net;

using Altinn.Platform.Events.Functions.Configuration;
using Altinn.Platform.Events.Functions.Wolverine.Commands;
using Altinn.Platform.Events.Functions.Wolverine.Handlers;
using Altinn.Platform.Events.Models;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Moq;

using Xunit;

namespace Altinn.Platform.Events.Functions.Tests.Wolverine.Handlers;

/// <summary>
/// A collection of tests related to <see cref="ProbeSubscriptionHandler"/>.
/// </summary>
public class ProbeSubscriptionHandlerTests
{
    private readonly Subscription _subscription = new()
    {
        Id = 1337,
        Consumer = "/org/ttd",
        EndPoint = new Uri("https://ttd.apps.at22.altinn.cloud/ttd/apps-test")
    };

    [Fact]
    public async Task Handle_PostsValidationEventToEndpoint_LogsSuccess()
    {
        // Arrange
        StubHandler stub = new(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Mock<ILogger<ProbeSubscriptionHandler>> logger = new();
        ProbeSubscriptionHandler handler = CreateHandler(stub, logger.Object);

        // Act
        await handler.Handle(new ProbeSubscriptionCommand(_subscription), CancellationToken.None);

        // Assert
        HttpRequestMessage request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(_subscription.EndPoint, request.RequestUri);
        VerifyLogged(logger, LogLevel.Information);
    }

    [Fact]
    public async Task Handle_NonSuccessStatusCode_LogsWarningAndDoesNotThrow()
    {
        // Arrange
        StubHandler stub = new(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Mock<ILogger<ProbeSubscriptionHandler>> logger = new();
        ProbeSubscriptionHandler handler = CreateHandler(stub, logger.Object);

        // Act
        await handler.Handle(new ProbeSubscriptionCommand(_subscription), CancellationToken.None);

        // Assert
        VerifyLogged(logger, LogLevel.Warning);
    }

    [Fact]
    public async Task Handle_RequestThrows_LogsWarningAndDoesNotThrow()
    {
        // Arrange
        StubHandler stub = new(_ => throw new HttpRequestException("connection refused"));
        Mock<ILogger<ProbeSubscriptionHandler>> logger = new();
        ProbeSubscriptionHandler handler = CreateHandler(stub, logger.Object);

        // Act
        await handler.Handle(new ProbeSubscriptionCommand(_subscription), CancellationToken.None);

        // Assert
        VerifyLogged(logger, LogLevel.Warning);
    }

    private static ProbeSubscriptionHandler CreateHandler(StubHandler stub, ILogger<ProbeSubscriptionHandler> logger)
    {
        Mock<IHttpClientFactory> factory = new();
        factory
            .Setup(f => f.CreateClient(ProbeSubscriptionHandler.HttpClientName))
            .Returns(() => new HttpClient(stub, disposeHandler: false));

        return new ProbeSubscriptionHandler(
            factory.Object,
            Options.Create(new PlatformSettings { ApiEventsEndpoint = "https://at22.altinn.cloud/events/api/v1/" }),
            Options.Create(new SubscriptionProbeSettings()),
            logger);
    }

    private static void VerifyLogged(Mock<ILogger<ProbeSubscriptionHandler>> logger, LogLevel level)
    {
        logger.Verify(
            l => l.Log(
                level,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            Times.Once);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}
