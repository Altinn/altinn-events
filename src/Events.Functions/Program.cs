using Altinn.Common.AccessTokenClient.Services;
using Altinn.Platform.Events.Functions;
using Altinn.Platform.Events.Functions.Clients;
using Altinn.Platform.Events.Functions.Clients.Interfaces;
using Altinn.Platform.Events.Functions.Configuration;
using Altinn.Platform.Events.Functions.Extensions;
using Altinn.Platform.Events.Functions.Services;
using Altinn.Platform.Events.Functions.Services.Interfaces;

using Azure.Identity;

using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

var keyVaultUri = builder.Configuration["KeyVault:KeyVaultURI"];
if (!string.IsNullOrEmpty(keyVaultUri))
{
    builder.Configuration.AddAzureKeyVault(new Uri(keyVaultUri), new DefaultAzureCredential());
}

// The worker has its own sampling, separate from host.json. Disable the default and re-add it without
// Trace and Exception so warnings (e.g. failed probes) are never sampled away.
builder.Services.AddApplicationInsightsTelemetryWorkerService(options => options.EnableAdaptiveSampling = false);
builder.Services.ConfigureFunctionsApplicationInsights();
builder.Services.Configure<TelemetryConfiguration>(config =>
{
    var chainBuilder = config.DefaultTelemetrySink.TelemetryProcessorChainBuilder;
    chainBuilder.UseAdaptiveSampling(excludedTypes: "Request;Exception;Trace");
    chainBuilder.Build();
});

// host.json log levels do not apply to the isolated worker, so mirror them here.
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Function", LogLevel.Information);
builder.Logging.AddFilter("Altinn.Platform.Events.Functions", LogLevel.Information);

builder.Services.Configure<PlatformSettings>(builder.Configuration.GetSection("Platform"));
builder.Services.Configure<KeyVaultSettings>(builder.Configuration.GetSection("KeyVault"));
builder.Services.Configure<CertificateResolverSettings>(builder.Configuration.GetSection("CertificateResolver"));
builder.Services.Configure<EventsOutboundSettings>(builder.Configuration.GetSection("EventsOutboundSettings"));
builder.Services.Configure<SubscriptionProbeSettings>(builder.Configuration.GetSection("SubscriptionProbe"));

builder.Services.AddSingleton<IAccessTokenGenerator, AccessTokenGenerator>();

builder.Services.AddSingleton<ICertificateResolverService, CertificateResolverService>();
builder.Services.AddSingleton<IKeyVaultService, KeyVaultService>();
builder.Services.AddSingleton<ITelemetryInitializer, TelemetryInitializer>();
builder.Services.AddHttpClient(EventsClient.HttpClientName);
builder.Services.AddScoped<IEventsClient, EventsClient>();
builder.Services.AddHttpClient<IWebhookService, WebhookService>();

builder.Services.AddQueueSenders(builder.Configuration);
builder.Services.AddTransient<IRetryBackoffService, RetryBackoffService>();

builder.Services.AddWolverineServices(builder.Configuration, builder.Environment);

await builder.Build().RunAsync();
