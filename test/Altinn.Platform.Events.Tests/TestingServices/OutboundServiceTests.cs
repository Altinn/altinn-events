using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Platform.Events.Configuration;
using Altinn.Platform.Events.Extensions;
using Altinn.Platform.Events.Models;
using Altinn.Platform.Events.Repository;
using Altinn.Platform.Events.Services;
using Altinn.Platform.Events.Services.Interfaces;
using Altinn.Platform.Events.Telemetry;
using Altinn.Platform.Events.Tests.Mocks;
using Altinn.Platform.Events.UnitTest.Mocks;
using Altinn.Platform.Events.Wolverine.Commands;

using CloudNative.CloudEvents;
using CloudNative.CloudEvents.SystemTextJson;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using Wolverine;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingServices
{
    /// <summary>
    /// Represents a collection of integration tests of the <see cref="OutboundService"/>.
    /// </summary>
    public class OutboundServiceTests
    {
        [Fact]
        public async Task PostOutbound_AppEvent_SourceFilterIsSimplified()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/01f66e22-33bb-4b14-8059-f2d7a8d16dc8"),
                "/party/1337", 
                "app.instance.process.completed", 
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(
                    It.Is<string>(s => s.Equals("urn:altinn:resource:app_ttd_endring-av-navn-v2")),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription>() { GetSubscription() });

            Mock<IMessageBus> messageBusMock = new();

            var service = GetOutboundService(messageBusMock: messageBusMock, repositoryMock: repositoryMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            repositoryMock.VerifyAll();

            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Once);
        }

        /// <summary>
        /// Scenario: Event without any matching subscriptions is registered
        /// Expected result: Method returns successfully
        /// Success criteria: No requests are sent through authorization as the event shouldn't be pushed
        /// </summary>
        [Fact]
        public async Task PostOutbound_NoMatchingSubscription_ExecutionStops()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(new Uri("https://domstol.no"), "/person/16069412345/", "test.automated");

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription>());

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            Mock<IMessageBus> messageBusMock = new();

            var service = GetOutboundService(messageBusMock: messageBusMock, repositoryMock: repositoryMock.Object, authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            repositoryMock.VerifyAll();
            authorizationMock.Verify(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Never);
        }

        /// <summary>
        /// Scenario: Event without subject is to be pushed
        /// Expected result: Method returns successfully
        /// Success criteria: Subscription repository is called to retrieve subscriptions.
        /// </summary>
        /// <remarks>
        /// A workaround for generic events untill full support is in place. 
        /// This test should start failing once altinn/altinn-events#109 is implemented. 
        /// The test may then be removed.
        /// </remarks>
        [Fact]
        public async Task PostOutboundEventWithoutSubject_TwoMatchingSubscriptions_Published()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(new Uri("urn:testing-events:test-source"), null, "app.instance.process.completed", "urn:altinn:resource:test-source");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(), 
                    It.IsAny<List<string>>(), 
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    // Return true for all consumers
                    var results = new Dictionary<string, bool>();
                    foreach (var consumer in consumers)
                    {
                        results[consumer] = true;
                    }

                    return results;
                });

            var service = GetOutboundService(messageBusMock: messageBusMock, authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Exactly(1));
        }

        /// <summary>
        /// Scenario: Event without subject is to be pushed
        /// Expected result: Method returns successfully
        /// Success criteria: Subscription repository is called to retrieve subscriptions.
        /// </summary>
        /// <remarks>
        /// A workaround for generic events untill full support is in place. 
        /// This test should start failing once altinn/altinn-events#109 is implemented. 
        /// The test may then be removed.
        /// </remarks>
        [Fact]
        public async Task PostOutboundEventWithoutSubject_ConsumerNotAuthorized_NotPublished()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(new Uri("urn:testing-events:test-source"), null, "app.instance.process.completed", "urn:altinn:resource:test-source");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    // Return false for all consumers
                    var results = new Dictionary<string, bool>();
                    foreach (var consumer in consumers)
                    {
                        results[consumer] = false;
                    }

                    return results;
                });

            var telemetryClient = new TelemetryClient();
            var counterMeasurements = new List<(string Name, long Value)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == TelemetryClient.AppName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };

            listener.SetMeasurementEventCallback<long>(
                (inst, value, _, _) => counterMeasurements.Add((inst.Name, value)));

            listener.Start();

            var service = GetOutboundService(messageBusMock: messageBusMock, authorizationMock: authorizationMock.Object, telemetryClient: telemetryClient);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);
            listener.RecordObservableInstruments();

            // Assert
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Never);

            Assert.Contains(counterMeasurements, m => m.Name == "events.subscription.authorization.failed" && m.Value == 1);

            telemetryClient.Dispose();
        }

        /// <summary>
        /// Scenario: Subscription Repository finds a single match for an outbound event
        /// Expected result: Consumer is not authorized against the event source 
        /// Success criteria: No outbound command is published
        /// </summary>
        [Fact]
        public async Task PostOutbound_ConsumerNotAuthorized_NothingPublished()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                "/party/1337/",
                "app.instance.process.completed",
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription>() { new Subscription { Consumer = "/org/nav" } });

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            
            // Mock the new multi-consumer authorization method
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, bool> { { "/org/nav", false } });

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            repositoryMock.VerifyAll();
            authorizationMock.Verify(
                a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.Is<List<string>>(list => list.Contains("/org/nav")),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Never);
        }

        /// <summary>
        /// Scenario:
        ///   Push an event. Three subscriptions are matching and authorized
        /// Expected result:
        ///   The event are pushed to three different subscribers
        /// Success criteria:
        ///   The outbound command is published exactly three times
        /// </summary>
        [Fact]
        public async Task Push_ThreeMatchingAndValidSubscriptions_Published()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"), 
                "/party/1337/", 
                "app.instance.process.completed", 
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            
            // Set up to capture what consumers are actually being passed
            List<string> capturedConsumers = null;
            
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(), 
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .Callback<CloudEvent, List<string>, CancellationToken>((ce, consumers, ct) => 
                {
                    capturedConsumers = consumers;
                })
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    // Return true for all consumers that were passed in
                    var results = new Dictionary<string, bool>();
                    foreach (var consumer in consumers)
                    {
                        results[consumer] = true;
                    }

                    return results;
                });

            var service = GetOutboundService(messageBusMock: messageBusMock, authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authorizationMock.Verify(
                a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(), 
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once,
                "Authorization should be called once with distinct consumers");
            
            Assert.NotNull(capturedConsumers);
            Assert.Equal(3, capturedConsumers.Count); // 3 distinct consumers
            Assert.Contains("/org/ttd", capturedConsumers);
            Assert.Contains("/org/nav", capturedConsumers);
            Assert.Contains("/user/1337", capturedConsumers);
            
            messageBusMock.Verify(
                m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), 
                Times.Exactly(3),
                "Should publish 3 times, the fourth subscription is filtered out due to source mismatch");
        }

        /// <summary>
        /// Scenario:
        ///   Post a valid event for outbound push. Publishing to the outbound Service Bus queue fails.
        /// Expected result:
        ///   The exception propagates to the caller.
        /// Success criteria:
        ///   PostOutbound throws and no OutboundQueue trace entry is written, so the registered events
        ///   poller rolls back and retries the event instead of marking it processed.
        /// </summary>
        [Fact]
        public async Task Push_MessageBusThrows_ExceptionPropagates()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"), "/party/1337/", "app.instance.process.movedTo.task_1", "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<IMessageBus> messageBusMock = new();
            messageBusMock
                .Setup(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()))
                .ThrowsAsync(new InvalidOperationException("Service Bus unavailable"));

            Mock<ITraceLogService> traceLogServiceMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, bool>
                {
                    { "/user/1337", true }
                });

            var service = GetOutboundService(messageBusMock: messageBusMock, traceLogServiceMock: traceLogServiceMock, authorizationMock: authorizationMock.Object);

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PostOutbound(cloudEvent, CancellationToken.None));

            traceLogServiceMock.Verify(
                t => t.CreateLogEntryWithSubscriptionDetails(It.IsAny<CloudEvent>(), It.IsAny<Subscription>(), TraceLogActivity.OutboundQueue),
                Times.Never);
        }

        /// <summary>
        /// Scenario:
        ///   Post a valid event for outbound push. The event is published as an OutboundEventCommand
        /// Expected result:
        ///   The command payload is a serialized CloudEventEnvelope with the event and subscription details
        /// Success criteria:
        ///   The payload deserializes back to an envelope matching the event
        /// </summary>
        [Fact]
        public async Task PostOutbound_PublishesOutboundEventCommand_WithEnvelopePayload()
        {
            // Arrange
            var expectedSubject = "uniqueSubject";
            var expectedType = "app.instance.process.completed";
            var expectedResource = "urn:altinn:resource:app_ttd_endring-av-navn-v2";

            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                expectedSubject,
                expectedType,
                expectedResource);

            List<OutboundEventCommand> capturedCommands = [];

            Mock<IMessageBus> messageBusMock = new();
            messageBusMock
                .Setup(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()))
                .Callback<OutboundEventCommand, DeliveryOptions>((command, _) => capturedCommands.Add(command));

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription>() { GetSubscription() });

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                    consumers.ToDictionary(c => c, _ => true));

            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authorizationMock.Object);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            OutboundEventCommand command = Assert.Single(capturedCommands);
            Assert.NotNull(command.Payload);

            var envelope = DeserializeToCloudEventEnvelope(command.Payload);

            Assert.NotNull(envelope);
            Assert.Equal(cloudEvent.Id, envelope.CloudEvent.Id);
            Assert.Equal(cloudEvent.Type, envelope.CloudEvent.Type);
            Assert.Equal(cloudEvent.Source.ToString(), envelope.CloudEvent.Source.ToString());
            Assert.Equal(cloudEvent.Subject, envelope.CloudEvent.Subject);
            Assert.Equal("/org/ttd", envelope.Consumer);
            Assert.Equal(16, envelope.SubscriptionId);
        }

        /// <summary>
        /// Scenario: Subject is a person URN - not an organization
        /// Expected result: GetMainUnit is never called
        /// </summary>
        [Fact]
        public async Task PostOutbound_SubjectIsPersonUrn_GetMainUnitNotCalled()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                "urn:altinn:person:identifier-no:16069412345",
                "test.automated",
                "urn:altinn:resource:testresource");

            var registerMock = new Mock<IRegisterService>();

            var service = GetOutboundService(registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            registerMock.Verify(r => r.GetMainUnit(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Scenario: Subject is an organization URN
        /// Expected result: GetMainUnit is called with the URN directly
        /// </summary>
        [Fact]
        public async Task PostOutbound_SubjectIsOrganizationUrn_GetMainUnitCalledWithUrn()
        {
            // Arrange
            string orgUrn = "urn:altinn:organization:identifier-no:991825827";
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                orgUrn,
                "test.automated",
                "urn:altinn:resource:testresource");

            var registerMock = new Mock<IRegisterService>();
            registerMock
                .Setup(r => r.GetMainUnit(orgUrn, It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRecord)null);

            var service = GetOutboundService(registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            registerMock.Verify(r => r.GetMainUnit(orgUrn, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Scenario: Subject is a /party/ path
        /// Expected result: GetMainUnit is called with the converted URN urn:altinn:party:id:{partyId}
        /// </summary>
        [Fact]
        public async Task PostOutbound_SubjectIsPartyPath_GetMainUnitCalledWithConvertedUrn()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                "/party/50001337",
                "test.automated",
                "urn:altinn:resource:testresource",
                alternativeSubject: "/org/testorg");

            var registerMock = new Mock<IRegisterService>();
            registerMock
                .Setup(r => r.GetMainUnit("urn:altinn:party:id:50001337", It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRecord)null);

            var service = GetOutboundService(registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            registerMock.Verify(r => r.GetMainUnit("urn:altinn:party:id:50001337", It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Scenario: Subject is a /party/ path but AlternativeSubject indicates a person
        /// Expected result: GetMainUnit is never called — persons cannot have sub-units
        /// </summary>
        [Fact]
        public async Task PostOutbound_PartySubjectWithPersonAlternativeSubject_GetMainUnitNotCalled()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                "/party/50001337",
                "test.automated",
                "urn:altinn:resource:testresource",
                alternativeSubject: "/person/16069412345");

            var registerMock = new Mock<IRegisterService>();

            var service = GetOutboundService(registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            registerMock.Verify(r => r.GetMainUnit(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Scenario: Subject is a /party/ path with no AlternativeSubject
        /// Expected result: GetMainUnit is never called — party type cannot be determined
        /// </summary>
        [Fact]
        public async Task PostOutbound_PartySubjectWithNoAlternativeSubject_GetMainUnitNotCalled()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                "/party/50001337",
                "test.automated");

            var registerMock = new Mock<IRegisterService>();

            var service = GetOutboundService(registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            registerMock.Verify(r => r.GetMainUnit(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Scenario: Subject is a /party/ path, GetMainUnit returns a main unit organization,
        /// but the main unit subscriptions do not have IncludeSubunits enabled.
        /// Expected result: Only the original subject's subscription is pushed.
        /// </summary>
        [Fact]
        public async Task PostOutbound_PartySubjectWithMainUnitOrganization_MainUnitSubscriptionsWithoutIncludeSubunitsNotPushed()
        {
            // Arrange
            string originalSubject = "/party/50001337";
            string mainUnitSubject = "/party/50009999";

            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                originalSubject,
                "test.automated",
                "urn:altinn:resource:testresource",
                alternativeSubject: "/org/testorg");

            var mainUnit = new OrganizationRecord
            {
                OrganizationIdentifier = "991825827",
                PartyId = 50009999,
                ExternalUrn = "urn:altinn:organization:identifier-no:991825827"
            };

            var registerMock = new Mock<IRegisterService>();
            registerMock
                .Setup(r => r.GetMainUnit("urn:altinn:party:id:50001337", It.IsAny<CancellationToken>()))
                .ReturnsAsync(mainUnit);

            var repositoryMock = new Mock<ISubscriptionRepository>();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), originalSubject, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Subscription { Id = 1, Consumer = "/org/nav" }]);
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), mainUnitSubject, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Subscription { Id = 2, Consumer = "/org/ttd", IncludeSubunits = false },
                    new Subscription { Id = 3, Consumer = "/org/skd", IncludeSubunits = false }
                ]);

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                    consumers.ToDictionary(c => c, _ => true));

            Mock<IMessageBus> messageBusMock = new();

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authorizationMock.Object,
                registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert — only the subscription for the original subject is pushed
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Exactly(1));
        }

        /// <summary>
        /// Scenario: Subject is a /party/ path, GetMainUnit returns a main unit organization,
        /// and the main unit subscriptions have IncludeSubunits enabled.
        /// Expected result: Subscriptions for both the original subject and the main unit are combined and pushed.
        /// </summary>
        [Fact]
        public async Task PostOutbound_PartySubjectWithMainUnitOrganization_IncludeSubunitsSubscriptionsCombined()
        {
            // Arrange
            string originalSubject = "/party/50001337";
            string mainUnitSubject = "/party/50009999";

            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                originalSubject,
                "test.automated",
                "urn:altinn:resource:testresource",
                alternativeSubject: "/org/testorg");

            var mainUnit = new OrganizationRecord
            {
                OrganizationIdentifier = "991825827",
                PartyId = 50009999,
                ExternalUrn = "urn:altinn:organization:identifier-no:991825827"
            };

            var registerMock = new Mock<IRegisterService>();
            registerMock
                .Setup(r => r.GetMainUnit("urn:altinn:party:id:50001337", It.IsAny<CancellationToken>()))
                .ReturnsAsync(mainUnit);

            var repositoryMock = new Mock<ISubscriptionRepository>();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), originalSubject, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Subscription { Id = 1, Consumer = "/org/nav" }]);
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), mainUnitSubject, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Subscription { Id = 2, Consumer = "/org/ttd", IncludeSubunits = true },
                    new Subscription { Id = 3, Consumer = "/org/skd", IncludeSubunits = false }
                ]);

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(It.IsAny<CloudEvent>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                    consumers.ToDictionary(c => c, _ => true));

            Mock<IMessageBus> messageBusMock = new();

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authorizationMock.Object,
                registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert — original subject subscription + the one main unit subscription with IncludeSubunits = true
            repositoryMock.Verify(r => r.GetSubscriptions(It.IsAny<string>(), mainUnitSubject, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Exactly(2));
        }

        /// <summary>
        /// Scenario: Subject is an organization URN, GetMainUnit returns a main unit organization,
        /// and there are subscriptions registered on the main unit's external URN.
        /// Expected result: The extra subscription lookup uses the main unit's ExternalUrn (URN format preserved).
        /// </summary>
        [Fact]
        public async Task PostOutbound_OrgUrnSubjectWithMainUnitOrganization_ExtraLookupUsesUrn()
        {
            // Arrange
            string originalSubject = "urn:altinn:organization:identifier-no:910075918";
            string mainUnitUrn = "urn:altinn:organization:identifier-no:991825827";

            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://domstol.no"),
                originalSubject,
                "test.automated",
                "urn:altinn:resource:testresource");

            var mainUnit = new OrganizationRecord
            {
                OrganizationIdentifier = "991825827",
                PartyId = 50009999,
                ExternalUrn = mainUnitUrn
            };

            var registerMock = new Mock<IRegisterService>();
            registerMock
                .Setup(r => r.GetMainUnit(originalSubject, It.IsAny<CancellationToken>()))
                .ReturnsAsync(mainUnit);

            var repositoryMock = new Mock<ISubscriptionRepository>();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var service = GetOutboundService(
                repositoryMock: repositoryMock.Object,
                registerServiceMock: registerMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            repositoryMock.Verify(r => r.GetSubscriptions(It.IsAny<string>(), mainUnitUrn, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        private static IOutboundService GetOutboundService(
            Mock<IMessageBus> messageBusMock = null,
            Mock<ITraceLogService> traceLogServiceMock = null,
            ISubscriptionRepository repositoryMock = null,
            IAuthorization authorizationMock = null,
            IRegisterService registerServiceMock = null,
            MemoryCache memoryCache = null,
            ILogger<OutboundService> logger = null,
            TelemetryClient telemetryClient = null)
        {
            if (logger == null)
            {
                logger = new Mock<ILogger<OutboundService>>().Object;
            }

            if (messageBusMock == null)
            {
                messageBusMock = new Mock<IMessageBus>();
            }

            if (traceLogServiceMock == null)
            {
                traceLogServiceMock = new Mock<ITraceLogService>();
            }

            if (repositoryMock == null)
            {
                repositoryMock = new SubscriptionRepositoryMock();
            }

            if (authorizationMock == null)
            {
                Mock<IClaimsPrincipalProvider> claimsPrincipalMock = new();
                Mock<IRegisterService> registerMockForAuth = new();

                authorizationMock = new AuthorizationService(new PepWithPDPAuthorizationMockSI(), claimsPrincipalMock.Object, registerMockForAuth.Object, NullLogger<AuthorizationService>.Instance);
            }

            if (registerServiceMock == null)
            {
                var defaultRegisterMock = new Mock<IRegisterService>();
                defaultRegisterMock
                    .Setup(r => r.GetMainUnit(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((OrganizationRecord)null);
                registerServiceMock = defaultRegisterMock.Object;
            }

            if (memoryCache == null)
            {
                memoryCache = new MemoryCache(new MemoryCacheOptions());
            }

            var service = new OutboundService(
                messageBusMock.Object,
                traceLogServiceMock.Object,
                repositoryMock,
                authorizationMock,
                registerServiceMock,
                Options.Create(new PlatformSettings
                {
                    SubscriptionCachingLifetimeInSeconds = 60,
                    AppsDomain = "apps.altinn.no"
                }),
                memoryCache,
                logger,
                telemetryClient);

            return service;
        }

        private static Subscription GetSubscription()
        {
            return new Subscription()
            {
                Id = 16,
                SourceFilter = new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2"),
                Consumer = "/org/ttd",
                CreatedBy = "/org/ttd",
                TypeFilter = "app.instance.process.completed"
            };
        }

        private static CloudEvent GetCloudEvent(Uri source, string subject, string type, string resource = "urn:altinn:resource:testresource", string alternativeSubject = null)
        {
            CloudEvent cloudEvent = new(CloudEventsSpecVersion.V1_0)
            {
                Id = Guid.NewGuid().ToString(),
                Type = type,
                Source = source,
                Time = DateTime.Now,
                Subject = subject,
                Data = "something/extra",
            };

            cloudEvent.SetResourceIfNotDefined(resource);

            if (alternativeSubject != null)
            {
                cloudEvent["alternativesubject"] = alternativeSubject;
            }

            return cloudEvent;
        }

        /// <summary>
        /// Deserializes a CloudEventEnvelope from a JSON string that embeds a CloudEvent
        /// in either "CloudEvent" or "cloudEvent".
        /// </summary>
        /// <param name="serializedEnvelope">The serialized envelope JSON.</param>
        /// <returns>The reconstructed CloudEventEnvelope with CloudEvent populated.</returns>
        /// <exception cref="ArgumentException">
        /// Thrown when JSON parsing fails or the "cloudEvent"/"CloudEvent" property is missing.
        /// </exception>
        private static CloudEventEnvelope DeserializeToCloudEventEnvelope(string serializedEnvelope)
        {
            var n = JsonNode.Parse(serializedEnvelope, new JsonNodeOptions { PropertyNameCaseInsensitive = true });

            if (n == null)
            {
                throw new ArgumentException("Failed to parse serialized envelope as JSON", nameof(serializedEnvelope));
            }

            var cloudEventNode = n["cloudEvent"] ?? n["CloudEvent"];
            if (cloudEventNode is null)
            {
                throw new ArgumentException("Serialized envelope does not contain a cloudEvent property", nameof(serializedEnvelope));
            }

            string serializedCloudEvent = cloudEventNode.ToString();
            var cloudEvent = DeserializeToCloudEvent(serializedCloudEvent);

            if (n is JsonObject obj)
            {
                // Remove both variants to be explicit regardless of parsed casing
                obj.Remove("cloudEvent");
                obj.Remove("CloudEvent");
            }

            CloudEventEnvelope cloudEventEnvelope = n.Deserialize<CloudEventEnvelope>()
                ?? throw new InvalidOperationException("Failed to deserialize CloudEventEnvelope");

            cloudEventEnvelope.CloudEvent = cloudEvent;

            return cloudEventEnvelope;
        }

        /// <summary>
        ///  Deserializes a json string to a the cloud event using a JsonEventFormatter
        /// </summary>
        /// <returns>The cloud event</returns>
        private static CloudEvent DeserializeToCloudEvent(string item)
        {
            var formatter = new JsonEventFormatter();

            var cloudEvent = formatter.DecodeStructuredModeMessage(new MemoryStream(Encoding.UTF8.GetBytes(item)), null, null);
            return cloudEvent;
        }

        /// <summary>
        /// Scenario: First authorization request for app event - cache is empty
        /// Expected result: Authorization service is called and result is cached
        /// Success criteria: Authorization called once, cache contains the result with correct key
        /// </summary>
        [Fact]
        public async Task Authorize_AppEvent_CacheEmpty_AuthorizationCalledAndResultCached()
        {
            // Arrange
            var consumer = "/org/ttd";
            var cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                "/party/1337/",
                "app.instance.process.completed",
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            var sourceFilter = "https://ttd.apps.altinn.no/ttd/endring-av-navn-v2";
            var expectedCacheKey = $"authorizationdecision:so:{sourceFilter}:co:{consumer}:ac:read";

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription> { new Subscription { Id = 1, Consumer = consumer } });

            Mock<IAuthorization> authMock = new();
            authMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.Is<List<string>>(list => list.Contains(consumer)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, bool> { { consumer, true } });

            Mock<IMessageBus> messageBusMock = new();

            var cache = new MemoryCache(new MemoryCacheOptions());
            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authMock.Object,
                memoryCache: cache);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authMock.Verify(
                a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);

            Assert.True(cache.TryGetValue(expectedCacheKey, out bool cachedValue));
            Assert.True(cachedValue);
        }

        /// <summary>
        /// Scenario: Second authorization request for same app event consumer - cache is populated
        /// Expected result: Authorization service is NOT called, result returned from cache
        /// Success criteria: Authorization never called
        /// </summary>
        [Fact]
        public async Task Authorize_AppEvent_CachePopulated_AuthorizationNotCalled()
        {
            // Arrange
            var consumer = "/org/ttd";
            var cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                "/party/1337/",
                "app.instance.process.completed",
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            var sourceFilter = "https://ttd.apps.altinn.no/ttd/endring-av-navn-v2";
            var cacheKey = $"authorizationdecision:so:{sourceFilter}:co:{consumer}:ac:read";

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription> { new Subscription { Id = 1, Consumer = consumer } });

            Mock<IAuthorization> authMock = new();

            Mock<IMessageBus> messageBusMock = new();

            var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set(cacheKey, true, TimeSpan.FromMinutes(10));

            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authMock.Object,
                memoryCache: cache);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authMock.Verify(
                a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Scenario: Authorization request for generic event - cache is empty
        /// Expected result: Authorization service is called and result is cached
        /// Success criteria: Authorization called once, cache contains the result with correct key
        /// </summary>
        [Fact]
        public async Task Authorize_GenericEvent_CacheEmpty_AuthorizationCalledAndResultCached()
        {
            // Arrange
            var consumer = "/org/skd";
            var resource = "urn:altinn:resource:test-resource";
            var cloudEvent = GetCloudEvent(new Uri("urn:test:source"), "/party/1337", "generic.event.type", resource);
            var expectedCacheKey = $"authorizationdecision:re:{resource}:co:{consumer}:ac:subscribe";

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription> { new Subscription { Id = 2, Consumer = consumer, ResourceFilter = resource } });

            Mock<IAuthorization> authMock = new();
            authMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.Is<List<string>>(list => list.Contains(consumer)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, bool> { { consumer, true } });

            Mock<IMessageBus> messageBusMock = new();

            var cache = new MemoryCache(new MemoryCacheOptions());
            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authMock.Object,
                memoryCache: cache);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authMock.Verify(
                a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);

            Assert.True(cache.TryGetValue(expectedCacheKey, out bool cachedValue));
            Assert.True(cachedValue);
        }

        /// <summary>
        /// Scenario: Second authorization request for same generic event consumer - cache is populated
        /// Expected result: Authorization service is NOT called, result returned from cache
        /// Success criteria: Authorization never called
        /// </summary>
        [Fact]
        public async Task Authorize_GenericEvent_CachePopulated_AuthorizationNotCalled()
        {
            // Arrange
            var consumer = "/org/skd";
            var resource = "urn:altinn:resource:test-resource";
            var cloudEvent = GetCloudEvent(new Uri("urn:test:source"), "/party/1337", "generic.event.type", resource);
            var cacheKey = $"authorizationdecision:re:{resource}:co:{consumer}:ac:subscribe";

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription> { new Subscription { Id = 2, Consumer = consumer, ResourceFilter = resource } });

            Mock<IAuthorization> authMock = new();

            Mock<IMessageBus> messageBusMock = new();

            var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set(cacheKey, true, TimeSpan.FromMinutes(10));

            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authMock.Object,
                memoryCache: cache);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authMock.Verify(
                a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Scenario: Multiple consumers, some cached and some not
        /// Expected result: Only uncached consumers are sent to authorization service
        /// Success criteria: Authorization called only for uncached consumers
        /// </summary>
        [Fact]
        public async Task Authorize_MultipleConsumers_PartialCache_OnlyUncachedAuthorized()
        {
            // Arrange
            var cachedConsumer = "/org/ttd";
            var uncachedConsumer = "/org/nav";
            var resource = "urn:altinn:resource:test-resource";
            var cloudEvent = GetCloudEvent(new Uri("urn:test:source"), "/party/1337", "generic.event.type", resource);

            var cachedKey = $"authorizationdecision:re:{resource}:co:{cachedConsumer}:ac:subscribe";

            Mock<ISubscriptionRepository> repositoryMock = new();
            repositoryMock
                .Setup(r => r.GetSubscriptions(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Subscription>
                {
                    new Subscription { Id = 1, Consumer = cachedConsumer, ResourceFilter = resource },
                    new Subscription { Id = 2, Consumer = uncachedConsumer, ResourceFilter = resource }
                });

            Mock<IAuthorization> authMock = new();
            authMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.Is<List<string>>(list => list.Count == 1 && list.Contains(uncachedConsumer)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, bool> { { uncachedConsumer, true } });

            Mock<IMessageBus> messageBusMock = new();

            var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set(cachedKey, true, TimeSpan.FromMinutes(10));

            var sut = GetOutboundService(
                messageBusMock: messageBusMock,
                repositoryMock: repositoryMock.Object,
                authorizationMock: authMock.Object,
                memoryCache: cache);

            // Act
            await sut.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            authMock.Verify(
                a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.Is<List<string>>(list => list.Count == 1 && list.Contains(uncachedConsumer)),
                    It.IsAny<CancellationToken>()),
                Times.Once);

            messageBusMock.Verify(m => m.SendAsync(It.IsAny<OutboundEventCommand>(), It.IsAny<DeliveryOptions>()), Times.Exactly(2));
        }

        /// <summary>
        /// Scenario: PostOutbound where the consumer is not authorized
        /// Expected result: IMessageBus.SendAsync is never called
        /// Success criteria: MessageBus is never called
        /// </summary>
        [Fact]
        public async Task PostOutbound_UnauthorizedConsumer_DoesNotPublish()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                "/party/1337/",
                "app.instance.process.completed",
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    var results = new Dictionary<string, bool>();
                    foreach (var consumer in consumers)
                    {
                        results[consumer] = false;
                    }

                    return results;
                });

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            messageBusMock.Verify(
                m => m.SendAsync(
                    It.IsAny<OutboundEventCommand>(),
                    It.IsAny<DeliveryOptions>()),
                Times.Never,
                "MessageBus should not be called for unauthorized consumers");
        }

        /// <summary>
        /// Scenario: PostOutbound with multiple subscriptions with mixed authorization
        /// Expected result: IMessageBus.SendAsync is called only for authorized consumers
        /// Success criteria: MessageBus called correct number of times based on authorization results
        /// </summary>
        [Fact]
        public async Task PostOutbound_MixedAuthorization_PublishesOnlyAuthorized()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("https://ttd.apps.altinn.no/ttd/endring-av-navn-v2/instances/1337/123124"),
                "/party/1337/",
                "app.instance.process.completed",
                "urn:altinn:resource:app_ttd_endring-av-navn-v2");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForAltinnAppEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    // Authorize only /org/ttd and /user/1337, not /org/nav
                    var results = new Dictionary<string, bool>
                    {
                        { "/org/ttd", true },
                        { "/org/nav", false },
                        { "/user/1337", true }
                    };
                    return results;
                });

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            messageBusMock.Verify(
                m => m.SendAsync(
                    It.IsAny<OutboundEventCommand>(),
                    It.IsAny<DeliveryOptions>()),
                Times.Exactly(2),
                "MessageBus should be called 2 times - for authorized subscriptions (1 for /org/ttd, 1 for /user/1337), 0 for /org/nav");
        }

        /// <summary>
        /// Scenario: PostOutbound with generic event (no subject)
        /// Expected result: IMessageBus.SendAsync is called for authorized consumers
        /// Success criteria: MessageBus called for generic event authorization
        /// </summary>
        [Fact]
        public async Task PostOutbound_GenericEvent_PublishesToMessageBus()
        {
            // Arrange
            CloudEvent cloudEvent = GetCloudEvent(
                new Uri("urn:testing-events:test-source"),
                null,
                "generic.event.type",
                "urn:altinn:resource:test-source");

            Mock<IMessageBus> messageBusMock = new();

            Mock<IAuthorization> authorizationMock = new();
            authorizationMock
                .Setup(a => a.AuthorizeMultipleConsumersForGenericEvent(
                    It.IsAny<CloudEvent>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((CloudEvent ce, List<string> consumers, CancellationToken ct) =>
                {
                    var results = new Dictionary<string, bool>();
                    foreach (var consumer in consumers)
                    {
                        results[consumer] = true;
                    }
                    
                    return results;
                });

            var service = GetOutboundService(
                messageBusMock: messageBusMock,
                authorizationMock: authorizationMock.Object);

            // Act
            await service.PostOutbound(cloudEvent, CancellationToken.None);

            // Assert
            messageBusMock.Verify(
                m => m.SendAsync(
                    It.IsAny<OutboundEventCommand>(),
                    It.IsAny<DeliveryOptions>()),
                Times.Once,
                "MessageBus should be called for authorized generic event");
        }
    }
}
