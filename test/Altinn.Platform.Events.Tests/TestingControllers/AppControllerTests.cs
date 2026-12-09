using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Altinn.Common.AccessToken.Services;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Events.Controllers;
using Altinn.Platform.Events.Models;
using Altinn.Platform.Events.Services.Interfaces;
using Altinn.Platform.Events.Tests.Mocks;
using Altinn.Platform.Events.Tests.Mocks.Authentication;
using Altinn.Platform.Events.Tests.Utils;
using Altinn.Platform.Events.UnitTest.Mocks;

using AltinnCore.Authentication.JwtCookie;

using CloudNative.CloudEvents;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Moq;

using Wolverine;

using Xunit;

using PartyUrn = Altinn.Register.Contracts.PartyUrn;

namespace Altinn.Platform.Events.Tests.TestingControllers
{
    /// <summary>
    /// Represents a collection of integration tests.
    /// </summary>
    public partial class IntegrationTests
    {
        /// <summary>
        /// Represents a collection of integration tests of the <see cref="AppController"/>.
        /// </summary>
        public class AppControllerTests : IClassFixture<WebApplicationFactory<AppController>>
        {
            private const string BasePath = "/events/api/v1";

            private readonly WebApplicationFactory<AppController> _factory;

            private readonly JsonSerializerOptions _options;

            private readonly Mock<ITraceLogService> _traceLogServiceMock = new();

            /// <summary>
            /// Initializes a new instance of the <see cref="AppControllerTests"/> class with the given <see cref="WebApplicationFactory{TAppEventsController}"/>.
            /// </summary>
            /// <param name="factory">The <see cref="WebApplicationFactory{TAppEventsController}"/> to use when setting up the test server.</param>
            public AppControllerTests(WebApplicationFactory<AppController> factory)
            {
                _factory = factory;
                _options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest instance.
            /// Expected result:
            ///   Returns HttpStatus Created and the Id for the instance.
            /// Success criteria:
            ///   The response has correct status and correct responseId.
            /// </summary>
            [Fact]
            public async Task Post_NormalUser_GivenValidCloudEvent_ReturnsStatusCreated()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new();
                eventsService.Setup(s => s.RegisterNew(It.Is<CloudEvent>(c => !string.IsNullOrEmpty(c.Id) && c.Time != DateTimeOffset.MinValue), It.IsAny<Guid?>())).ReturnsAsync((CloudEvent c, Guid? idempotencyKey) => c.Id);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest instance as a system user.
            /// Expected result:
            ///   Returns HttpStatus Created and the Id for the instance.
            /// Success criteria:
            ///   The response has correct status and correct responseId.
            /// </summary>
            [Fact]
            public async Task Post_SystemUser_GivenValidCloudEvent_ReturnsStatusCreated()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new();
                eventsService.Setup(s => s.RegisterNew(It.Is<CloudEvent>(c => !string.IsNullOrEmpty(c.Id) && c.Time != DateTimeOffset.MinValue), It.IsAny<Guid?>())).ReturnsAsync((CloudEvent c, Guid? idempotencyKey) => c.Id);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetTokenForSystemUser("random_system_identifier", Convert.ToString(Guid.NewGuid()), "random_org_cliam_identifier"));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest instance but with a non matching access token.
            /// Expected result:
            ///   Returns HttpStatus not authorized
            /// Success criteria:
            ///   The request is not authorized
            /// </summary>
            [Fact]
            public async Task Post_GivenValidCloudEvent_NotAuthorized()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                string responseId = Guid.NewGuid().ToString();
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new Mock<IEventsService>();
                eventsService.Setup(s => s.RegisterNew(It.IsAny<CloudEvent>(), It.IsAny<Guid?>())).ReturnsAsync(responseId);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v3"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post an invalid CloudEvent instance.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_CloudEventMissingSubject_ReturnsStatusBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();
                cloudEvent.Subject = null;

                Mock<IEventsService> eventsService = new Mock<IEventsService>();

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "unittest"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a invalid CloudEvent instance.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_CloudEventMissingSource_ReturnsStatusBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();
                cloudEvent.Source = null;

                Mock<IEventsService> eventsService = new Mock<IEventsService>();

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "unittest"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a invalid CloudEvent instance.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_CloudEventOrgDoesNotMatch_ReturnsStatusBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest("skd");

                Mock<IEventsService> eventsService = new Mock<IEventsService>();

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };

                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "unittest"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            [Fact]
            public async Task Post_ModelStateIsValidDoesNotRejectRequestObjectWithNullValues_ReturnsStatusBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest("ttd");
                cloudEvent.DataSchema = null;
                cloudEvent.DataContentType = null;
                cloudEvent.Data = null;
                cloudEvent.Source = null;
                cloudEvent.SpecVersion = null;
                cloudEvent.Type = null;
                cloudEvent.Subject = null;
                cloudEvent.AlternativeSubject = null;

                Mock<IEventsService> eventsService = new Mock<IEventsService>();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };
                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));
                
                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                
                // Assert
                var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Verifies that the request object was rejected by ValidateRequiredProperties(), not by the controller's model-state filter.
                Assert.Equal("Missing parameter values: source, subject and type cannot be null", actual.Detail);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid cloud event, unexpected error when storing document
            /// Expected result:
            ///   Returns HttpStatus Internal Server Error.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_RepositoryThrowsException_ReturnsInternalServerError()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();
                Mock<IEventsService> eventsService = new Mock<IEventsService>();
                eventsService.Setup(er => er.RegisterNew(It.IsAny<CloudEvent>(), It.IsAny<Guid?>())).Throws(new Exception());
                HttpClient client = GetTestClient(eventsService.Object);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };
                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a cloud event, without bearer token.
            /// Expected result:
            ///   Returns HttpStatus Unauthorized.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_MissingBearerToken_ReturnsForbidden()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);

                StringContent content = new StringContent(string.Empty);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri) { Content = content };

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Post a cloud event, without access token.
            /// Expected result:
            ///   Returns HttpStatus Forbidden.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task Post_MissingAccessToken_ReturnsForbidden()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";

                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                StringContent content = new StringContent(string.Empty);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri) { Content = content };

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Get events without defined after or from in query.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForOrg_MissingRequiredFromOrAfterParam_ReturnsBadRequest()
            {
                // Arrange
                string expected = "The 'From' or 'After' parameter must be defined.";

                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?size=5";
                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(expected, actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with negative size.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForOrg_SizeIsLessThanZero_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z&size=-5";
                string expected = "The 'Size' parameter must be a number larger that 0.";

                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(expected, actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Retrieve a list of events, without bearer token.
            /// Expected result:
            ///   Returns HttpStatus Unauthorized.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForOrg_MissingBearerToken_ReturnsUnauthorized()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z&party=1337";
                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with  a valid set of query parameters
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ValidRequest_ReturnsListOfEventsAndNextUrl()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z&party=1337";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/ttd/endring-av-navn-v2?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&party=1337";
                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events with a valid set of query parameters. No subject specification
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ValidRequest_NoSubject_ReturnsListOfEventsAndNextUrl()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/ttd/endring-av-navn-v2?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z";
                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   TTD org Get events with  a valid set of query parameters
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ValidRequest_ForTTD_ReturnsNextHeaderWithReplacesAfterParameter()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&party=1337";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/ttd/endring-av-navn-v2?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&party=1337";
                int expectedCount = 1;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<List<object>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events events service throws exception.
            /// Expected result:
            ///   Next header contains new guid in after parameter
            /// Success criteria:
            ///   Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ServiceThrowsException_ReturnsInternalServerError()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?after=e31dbb11-2208-4dda-a549-92a0db8c7708&party=567890";
                Mock<IEventsService> eventsService = new Mock<IEventsService>();
                eventsService.Setup(es => es.GetAppEvents(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<PartyUrn>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Throws(new Exception());
                HttpClient client = GetTestClient(eventsService.Object);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Gets the events for org with from as a datetime without timezone.
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_FromMissingTimeZone_ReturnsBadRequest()
            {
                // Arrange
                Mock<IEventsService> serviceMock = new();

                string requestUri = $"{BasePath}/app/ttd/apps-test?from=2022-07-07T11:00:53.3917";
                HttpClient client = GetTestClient(serviceMock.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("The 'From' parameter must specify timezone.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Gets the events for org with To as a datetime without timezone.
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ToMissingTimeZone_ReturnsBadRequest()
            {
                // Arrange
                Mock<IEventsService> serviceMock = new();

                string requestUri = $"{BasePath}/app/ttd/apps-test?after=1&to=2022-07-07T11:00:53.3917";
                HttpClient client = GetTestClient(serviceMock.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("The 'To' parameter must specify timezone.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events without defined after or from in query.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForParty_MissingRequiredQueryParam_ReturnsBadRequest()
            {
                // Arrange   
                string expected = "The 'From' or 'After' parameter must be defined.";

                string requestUri = $"{BasePath}/app/party?size=5";
                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(expected, actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with negative size.
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForParty_SizeIsLessThanZero_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=-5";
                string expected = "The 'Size' parameter must be a number larger that 0.";

                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(expected, actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events without subject (pary, unit or person).
            /// Expected result:
            ///   Returns HttpStatus BadRequest.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForParty_MissingSubject_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";
                string expected = "Subject must be specified using query parameter party or unit, or header parameter person or externalUrn.";

                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                ProblemDetails actual = JsonSerializer.Deserialize<ProblemDetails>(content, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(expected, actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Post a cloud event, without bearer token.
            /// Expected result:
            ///   Returns HttpStatus Unauthorized.
            /// Success criteria:
            ///   The response has correct status.
            /// </summary>
            [Fact]
            public async Task GetForParty_MissingBearerToken_ReturnsForbidden()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01&party=1337&app=apps-test&size=5";
                HttpClient client = GetTestClient(new Mock<IEventsService>().Object);

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with  a valid set of query parameters, patyId as input
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ValidRequestParyId_ReturnsListOfEventsAndNextUrl()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&party=1337&size=5";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&party=1337&size=5";

                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events with person header having wrong format (not 11 digits)
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying the person format requirement.
            /// </summary>
            [Fact]
            public async Task GetForParty_WrongFormatHeaderPerson_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "1234567890");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Value of 'Person' needs to be a valid national identity number.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with person header having wrong format (contains letters)
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying the person format requirement.
            /// </summary>
            [Fact]
            public async Task GetForParty_WrongFormatHeaderPersonWithLetters_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "0103871234X");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Value of 'Person' needs to be a valid national identity number.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with  a valid set of query parameters, person as input
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ValidRequestPerson_ReturnsListOfEventsAndNextUrl()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&size=5";

                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "01014922047");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events with  a valid set of query parameters
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ValidRequestPartyIdAndAfter_ReturnsNextHeaderWithReplacesAfterParameter()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&party=1337&size=5";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&party=1337&size=5";

                int expectedCount = 1;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events with  a valid set of query parameters, patyId as input
            /// Expected result:
            ///   Returns a list of events and a next header
            /// Success criteria:
            ///   The response has correct count. Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ValidRequestParyId_ReturnsListOfEventsAndNextUrlTest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&party=1337&org=ttd&app=endring-av-navn-v2&size=5";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&party=1337&org=ttd&app=endring-av-navn-v2&size=5";

                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events events service throws exception.
            /// Expected result:
            ///   Next header contains new guid in after parameter
            /// Success criteria:
            ///   Next header is corrcect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ServiceThrowsException_ReturnsInternalServerError()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&party=1337";
                Mock<IEventsService> eventsService = new Mock<IEventsService>();
                eventsService.Setup(es => es.GetAppEvents(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<PartyUrn>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Throws(new Exception());
                HttpClient client = GetTestClient(eventsService.Object);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));
                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Gets the events for party specifying the source using wildcard '%' for app name.
            /// Expected result:
            ///   The result should contain all (2) events from ttd/endring-av-navn-v2
            /// Success criteria:
            ///   Result status is 200 OK and number of events is 2
            /// </summary>
            [Fact]
            public async Task GetForParty_WildcardApp_ReturnsOk()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&party=1337&source=https://ttd.apps.altinn.no/ttd/%";
                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            /// <summary>
            /// Scenario:
            ///   Gets the events for party with from as a datetime without timezone.
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForParty_FromMissingTimeZone_ReturnsBadRequest()
            {
                // Arrange
                Mock<IEventsService> serviceMock = new();

                string requestUri = $"{BasePath}/app/party?from=2022-07-07T11:00:53.3917";
                HttpClient client = GetTestClient(serviceMock.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

                Assert.StartsWith("The 'From' parameter must specify timezone.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Gets the events for party with To as a datetime without timezone.
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ToMissingTimeZone_ReturnsBadRequest()
            {
                // Arrange
                Mock<IEventsService> serviceMock = new();

                string requestUri = $"{BasePath}/app/party?after=1&to=2022-07-07T11:00:53.3917";
                HttpClient client = GetTestClient(serviceMock.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("The 'To' parameter must specify timezone.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with both partyId and unit defined as query parameters
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ConflicingQueryParamsUnitAndParty_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&party=1337&size=5&unit=12345";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Only one of 'Party', 'Unit', 'Person' or 'ExternalUrn' can be defined.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with unit query parameter having wrong format (not 9 digits)
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying the unit format requirement.
            /// </summary>
            [Fact]
            public async Task GetForParty_WrongFormatQueryParamUnit_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&size=5&unit=12345";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Value of 'Unit' needs to be a valid organization number.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with unit query parameter having wrong format (not 9 digits)
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying the unit format requirement.
            /// </summary>
            [Fact]
            public async Task GetForParty_WrongFormatQueryParamUnitWithLetters_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&size=5&unit=123456MVA";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Value of 'Unit' needs to be a valid organization number.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events with both partyId and person number defined as filter parameters
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ConflicingQueryParamsPersonAndParty_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c7708&from=2020-01-01Z&party=1337&size=5";

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "01014922047");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.StartsWith("Only one of 'Party', 'Unit', 'Person' or 'ExternalUrn' can be defined.", actual.Detail);
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with an email identified person given in the externalUrn header
            /// Expected result:
            ///   The events of the party are returned
            /// Success criteria:
            ///   Result status is 200 OK, and the next link keeps the query parameters.
            /// </summary>
            [Fact]
            public async Task GetForParty_ValidRequestExternalUrn_ReturnsListOfEventsAndNextUrl()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";
                string expectedNext = $"http://localhost:5080/events/api/v1/app/party?after=e31dbb11-2208-4dda-a549-92a0db8c8808&from=2020-01-01Z&size=5";

                int expectedCount = 2;

                HttpClient client = GetTestClient(new EventsServiceMock(1));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("externalUrn", "urn:altinn:person:idporten-email:user@example.com");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                List<CloudEvent> actual = JsonSerializer.Deserialize<List<CloudEvent>>(responseString);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedCount, actual.Count);
                Assert.Equal(expectedNext, response.Headers.GetValues("next").First());
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with an externalUrn header that is not a valid party URN
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the service is never called.
            /// </summary>
            [Theory]
            [InlineData("urn:altinn:foo:bar")]
            [InlineData("not-a-urn")]
            [InlineData("urn:altinn:person:identifier-no:01038712345")]
            public async Task GetForParty_InvalidExternalUrn_ReturnsBadRequest(string externalUrn)
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("externalUrn", externalUrn);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Value of 'ExternalUrn' needs to be a valid party URN.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with externalUrn combined with another subject parameter
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the service is never called.
            /// </summary>
            [Theory]
            [InlineData("party=1337", null)]
            [InlineData("unit=989271156", null)]
            [InlineData(null, "01014922047")]
            public async Task GetForParty_ExternalUrnCombinedWithOtherSubject_ReturnsBadRequest(string subjectQuery, string person)
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5{(subjectQuery is null ? string.Empty : "&" + subjectQuery)}";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("externalUrn", "urn:altinn:person:idporten-email:user@example.com");
                if (person is not null)
                {
                    httpRequestMessage.Headers.Add("Person", person);
                }

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Only one of 'Party', 'Unit', 'Person' or 'ExternalUrn' can be defined.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Get events for org and app with an externalUrn header
            /// Expected result:
            ///   The externalUrn value is passed on to the events service
            /// Success criteria:
            ///   Result status is 200 OK and the service is called with the URN.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ExternalUrn_IsPassedToService()
            {
                // Arrange
                string externalUrn = "urn:altinn:person:idporten-email:user@example.com";
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z&size=5";

                Mock<IEventsService> eventsService = new();
                eventsService
                    .Setup(es => es.GetAppEvents(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<PartyUrn>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([]);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("externalUrn", externalUrn);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                eventsService.Verify(
                    es => es.GetAppEvents(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.Is<PartyUrn>(subject => subject.ToString() == externalUrn), null, It.IsAny<string>(), It.IsAny<List<string>>(), 5, It.IsAny<CancellationToken>()),
                    Times.Once);
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with an 11 digit person number that has an invalid checksum
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the service is never called.
            /// </summary>
            [Fact]
            public async Task GetForParty_InvalidChecksumHeaderPerson_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&size=5";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "01038712345");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Value of 'Person' needs to be a valid national identity number.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with a 9 digit organization number that has an invalid checksum
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the service is never called.
            /// </summary>
            [Fact]
            public async Task GetForParty_InvalidChecksumQueryParamUnit_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&unit=123456789&size=5";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Value of 'Unit' needs to be a valid organization number.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Get events for party with both unit and person number defined as filter parameters
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForParty_ConflictingQueryParamsUnitAndPerson_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/party?from=2020-01-01Z&unit=989271156&size=5";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1337));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "01014922047");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Only one of 'Party', 'Unit', 'Person' or 'ExternalUrn' can be defined.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Get events for org with both unit and person number defined as filter parameters
            /// Expected result:
            ///   The result be a problem detail object
            /// Success criteria:
            ///   Result status is 400 bad request and the problem details specifying which parameter is incorrect.
            /// </summary>
            [Fact]
            public async Task GetForOrg_ConflictingQueryParamsUnitAndPerson_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app/ttd/endring-av-navn-v2?from=2020-01-01Z&unit=989271156&size=5";

                Mock<IEventsService> eventsService = new();
                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd"));

                HttpRequestMessage httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, requestUri);
                httpRequestMessage.Headers.Add("Person", "01014922047");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
                string responseString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var actual = JsonSerializer.Deserialize<ProblemDetails>(responseString, _options);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("Only one of 'Party', 'Unit', 'Person' or 'ExternalUrn' can be defined.", actual.Detail);
                eventsService.VerifyNoOtherCalls();
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest with a valid Idempotency-Key header.
            /// Expected result:
            ///   Returns HttpStatus Created and the idempotency key is forwarded to the service.
            /// Success criteria:
            ///   IEventsService.RegisterNew is called with the same idempotency key value as the header.
            /// </summary>
            [Fact]
            public async Task Post_ValidIdempotencyKeyHeader_ForwardsKeyToService()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                Guid idempotencyKey = Guid.NewGuid();
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new();
                eventsService
                    .Setup(s => s.RegisterNew(It.IsAny<CloudEvent>(), It.Is<Guid?>(id => id.HasValue && id.Value == idempotencyKey)))
                    .ReturnsAsync((CloudEvent c, Guid? id) => c.Id);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };
                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));
                httpRequestMessage.Headers.Add("Idempotency-Key", idempotencyKey.ToString());

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                eventsService.Verify(s => s.RegisterNew(It.IsAny<CloudEvent>(), It.Is<Guid?>(id => id.HasValue && id.Value == idempotencyKey)), Times.Once);
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest with no Idempotency-Key header present.
            /// Expected result:
            ///   Returns HttpStatus Created and a null idempotency key is forwarded to the service.
            /// Success criteria:
            ///   IEventsService.RegisterNew is called with a null idempotency key.
            /// </summary>
            [Fact]
            public async Task Post_NoIdempotencyKeyHeader_ForwardsNullToService()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new();
                eventsService
                    .Setup(s => s.RegisterNew(It.IsAny<CloudEvent>(), null))
                    .ReturnsAsync((CloudEvent c, string id) => c.Id);

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };
                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                eventsService.Verify(s => s.RegisterNew(It.IsAny<CloudEvent>(), null), Times.Once);
            }

            /// <summary>
            /// Scenario:
            ///   Post a valid CloudEventRequest with an Idempotency-Key header that is not a valid GUID.
            /// Expected result:
            ///   Returns HttpStatus BadRequest and the event is never registered.
            /// Success criteria:
            ///   Response status is 400 and IEventsService.RegisterNew is never called.
            /// </summary>
            [Fact]
            public async Task Post_InvalidIdempotencyKeyHeader_ReturnsBadRequest()
            {
                // Arrange
                string requestUri = $"{BasePath}/app";
                AppCloudEventRequestModel cloudEvent = GetCloudEventRequest();

                Mock<IEventsService> eventsService = new();

                HttpClient client = GetTestClient(eventsService.Object);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetToken(1));

                HttpRequestMessage httpRequestMessage = new(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(cloudEvent.Serialize(), Encoding.UTF8, "application/json")
                };
                httpRequestMessage.Headers.Add("PlatformAccessToken", PrincipalUtil.GetAccessToken("ttd", "endring-av-navn-v2"));
                httpRequestMessage.Headers.Add("Idempotency-Key", "not-a-guid");

                // Act
                HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                eventsService.Verify(s => s.RegisterNew(It.IsAny<CloudEvent>(), It.Is<Guid?>(id => !id.HasValue)), Times.Never);
            }

            private HttpClient GetTestClient(IEventsService eventsService, ITraceLogService traceLogService = null)
            {
                HttpClient client = _factory.WithWebHostBuilder(builder =>
                {
                    builder.ConfigureAppConfiguration((hostingContext, config) =>
                    {
                        config.AddConfiguration(new ConfigurationBuilder().AddJsonFile("appsettings.unittest.json").Build());
                    });

                    builder.UseSetting("WolverineSettings:EnableRegistrationPublisher", "false");
                    builder.UseSetting("WolverineSettings:EnableValidationPublisher", "false");
                    builder.UseSetting("WolverineSettings:EnableRegistrationListener", "false");
                    builder.UseSetting("WolverineSettings:EnableOutboundListener", "false");
                    builder.UseSetting("WolverineSettings:EnableValidationListener", "false");

                    builder.ConfigureTestServices(services =>
                    {
                        services.DisableAllExternalWolverineTransports();

                        services.AddSingleton(eventsService);

                        if (traceLogService != null)
                        {
                            services.AddSingleton(traceLogService);
                        }
                        else
                        {
                            services = services.AddSingleton(_traceLogServiceMock.Object);
                        }

                        // Set up mock authentication so that not well known endpoint is used
                        services.AddSingleton<IPDP, PepWithPDPAuthorizationMockSI>();
                        services.AddSingleton<IPublicSigningKeyProvider, PublicSigningKeyProviderMock>();
                        services.AddSingleton<IPostConfigureOptions<JwtCookieOptions>, JwtCookiePostConfigureOptionsStub>();
                    });
                }).CreateClient();

                return client;
            }

            private static AppCloudEventRequestModel GetCloudEventRequest(string org = "ttd")
            {
                AppCloudEventRequestModel cloudEvent = new AppCloudEventRequestModel
                {
                    SpecVersion = "1.0",
                    Type = "instance.created",
                    Source = new Uri($"https://{org}.apps.altinn.no/{org}/endring-av-navn-v2/232243423"),
                    Subject = "/party/456456",
                    Data = "something/extra",
                };

                return cloudEvent;
            }
        }
    }
}
