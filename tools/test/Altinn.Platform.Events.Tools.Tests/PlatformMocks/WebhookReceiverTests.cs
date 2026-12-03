using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using Altinn.Platform.Events.Tools.PlatformMocks;
using Altinn.Platform.Events.Tools.PlatformMocks.Configuration;
using Altinn.Platform.Events.Tools.PlatformMocks.Mocks;
using Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Altinn.Platform.Events.Tools.Tests.PlatformMocks;

public sealed class WebhookReceiverTests : IAsyncLifetime
{
    private const string CertificatePassword = "test";

    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"webhook-receiver-test-{Guid.NewGuid()}.pfx");
    private readonly PlatformMocksService _service;
    private readonly HttpClientHandler _handler = new() { ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate?.Subject == "CN=localhost" };
    private readonly HttpClient _client;

    public WebhookReceiverTests()
    {
        var settings = new PlatformMocksSettings
        {
            Register = new RegisterMockSettings { Enabled = false },
            Authorization = new AuthorizationMockSettings { Enabled = false },
            Webhooks = new WebhooksMockSettings { Port = FreePort(), CertificatePath = _certificatePath, CertificatePassword = CertificatePassword, MaxDeliveriesPerPath = 3 },
        };

        _service = new PlatformMocksService(Options.Create(settings), NullLogger<PlatformMocksService>.Instance);
        _client = new HttpClient(_handler) { BaseAddress = new Uri($"https://localhost:{settings.Webhooks.Port}/webhooks/") };
    }

    public async ValueTask InitializeAsync()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        await File.WriteAllBytesAsync(_certificatePath, certificate.Export(X509ContentType.Pfx, CertificatePassword));

        await _service.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _handler.Dispose();
        await _service.StopAsync(CancellationToken.None);
        File.Delete(_certificatePath);
    }

    [Fact]
    public async Task FailFirst_FailsEachEventUntilItsLastFailedDelivery_AndRecordsTheDeliveries()
    {
        string path = "bruno/" + Guid.NewGuid();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostAsync(path + "?failFirst=2", "event-1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostAsync(path + "?failFirst=2", "event-1"));
        Assert.Equal(HttpStatusCode.OK, await PostAsync(path + "?failFirst=2", "event-1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostAsync(path + "?failFirst=2", "event-2"));

        var received = await GetAsync(path);
        Assert.Equal(4, received.GetProperty("total").GetInt32());

        // Only the latest three (MaxDeliveriesPerPath) are kept.
        var deliveries = received.GetProperty("deliveries").EnumerateArray().ToList();
        Assert.Equal(["event-1/2/failFirst/503", "event-1/3/ok/200", "event-2/1/failFirst/503"], deliveries.Select(Describe));
        Assert.Equal("failFirst=2", deliveries[0].GetProperty("query").GetString());
        Assert.Equal("automated.test.created", deliveries[0].GetProperty("body").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ValidationEvent_GetsValidationStatus_NotTheEventsBehavior()
    {
        string path = "fail/" + Guid.NewGuid();

        Assert.Equal(HttpStatusCode.OK, await PostAsync(path, "v", "platform.events.validatesubscription"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostAsync(path, "e"));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("unvalidated/x?status=500", "v", "platform.events.validatesubscription"));

        var deliveries = (await GetAsync(path)).GetProperty("deliveries").EnumerateArray().Select(Describe);
        Assert.Equal(["v/1/validation/200", "e/1/status/503"], deliveries);
    }

    [Fact]
    public async Task InvalidParameter_Answers400WithTheReason()
    {
        using var response = await _client.PostAsync("a?failRate=2", Event("e", "automated.test.created"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("failRate", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FaultRate_BreaksTheResponseForTheSender()
    {
        string path = "faults/" + Guid.NewGuid();

        await Assert.ThrowsAsync<HttpRequestException>(() => _client.PostAsync(path + "?faultRate=1", Event("e", "automated.test.created"), TestContext.Current.CancellationToken));

        var delivery = (await GetAsync(path)).GetProperty("deliveries")[0];
        Assert.Equal("e/1/fault/99", Describe(delivery));
    }

    [Fact]
    public async Task Delay_WaitsBeforeAnswering()
    {
        var started = DateTime.UtcNow;

        Assert.Equal(HttpStatusCode.OK, await PostAsync("slowish?delay=300", "e"));
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(280));
    }

    [Fact]
    public async Task Delete_ForgetsThePathAndThePathsUnderIt_AndTheDeliveryCounts()
    {
        string run = "run-" + Guid.NewGuid();
        await PostAsync(run + "/a?failFirst=1", "e");
        await PostAsync(run + "/b", "e");
        await PostAsync(run + "-other", "e");

        var paths = await _client.GetFromJsonAsync<JsonElement>(string.Empty, TestContext.Current.CancellationToken);
        Assert.Contains(paths.EnumerateArray(), p => p.GetProperty("path").GetString() == run + "/a");

        using var deleted = await _client.DeleteAsync(run, TestContext.Current.CancellationToken);
        Assert.Equal(2, (await deleted.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("cleared").GetInt32());

        Assert.Equal(0, (await GetAsync(run + "/a")).GetProperty("total").GetInt32());
        Assert.Equal(1, (await GetAsync(run + "-other")).GetProperty("total").GetInt32());

        // The count starts over, so the event fails its first delivery again.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostAsync(run + "/a?failFirst=1", "e"));
    }

    [Fact]
    public async Task Deliveries_AreCountedAndTheirDelaysRecorded_ByGroupOutcomeStatusAndRetry()
    {
        // The group is the first segment of the path. A new one keeps out the deliveries of the other tests, which run at the same time.
        string group = "metrics-" + Guid.NewGuid();
        var measurements = new ConcurrentQueue<string>();

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == WebhookMetrics.MeterName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();

        await PostAsync(group + "/a?failFirst=1&delay=200", "e");
        await PostAsync(group + "/a?failFirst=1&delay=200", "e");
        await PostAsync(group + "/b", "v", WebhooksMock.ValidationEventType);
        await PostAsync(group + "/c?failRate=2", "e");

        Assert.Equal(
            [
                "webhook.deliveries 1 automated.test.created failFirst 503 False",
                "webhook.delay 0.2 automated.test.created failFirst 503 False",
                "webhook.deliveries 1 automated.test.created ok 200 True",
                "webhook.delay 0.2 automated.test.created ok 200 True",
                "webhook.deliveries 1 platform.events.validatesubscription validation 200 False",
                "webhook.delay 0 platform.events.validatesubscription validation 200 False",
                "webhook.deliveries 1 automated.test.created invalid 400 False",
                "webhook.delay 0 automated.test.created invalid 400 False",
            ],
            measurements);

        void Add<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var tag = new Dictionary<string, object?>(tags.ToArray());
            if ((string?)tag[WebhookMetrics.GroupTag] == group)
            {
                measurements.Enqueue(string.Join(
                    ' ',
                    instrument.Name,
                    Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                    tag[WebhookMetrics.EventTypeTag],
                    tag[WebhookMetrics.OutcomeTag],
                    tag[WebhookMetrics.StatusCodeTag],
                    tag[WebhookMetrics.RetryTag]));
            }
        }
    }

    [Theory]
    [InlineData("k6-run-42/subscriber-7", "k6-run-42")]
    [InlineData("ok", "ok")]
    [InlineData("", "(root)")]
    public void Group_IsTheFirstSegmentOfThePath(string path, string group)
    {
        Assert.Equal(group, WebhookMetrics.Group(path));
    }

    private static string Describe(JsonElement delivery)
    {
        return $"{delivery.GetProperty("eventId").GetString()}/{delivery.GetProperty("attempt").GetInt32()}/{delivery.GetProperty("outcome").GetString()}/{delivery.GetProperty("status").GetInt32()}";
    }

    private async Task<HttpStatusCode> PostAsync(string path, string id, string type = "automated.test.created")
    {
        using var response = await _client.PostAsync(path, Event(id, type), TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        return await _client.GetFromJsonAsync<JsonElement>(path, TestContext.Current.CancellationToken);
    }

    private static StringContent Event(string id, string type)
    {
        return new StringContent($$"""{"specversion":"1.0","id":"{{id}}","type":"{{type}}","source":"https://example.com"}""", Encoding.UTF8, "application/cloudevents+json");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
