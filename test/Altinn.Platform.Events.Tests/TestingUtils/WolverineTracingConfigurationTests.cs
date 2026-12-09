using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using OpenTelemetry;
using OpenTelemetry.Trace;

using Wolverine;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingUtils;

public class WolverineTracingConfigurationTests
{
    [Fact]
    public void EventsHost_CollectsAndNamesWolverineActivities()
    {
        ConcurrentQueue<string> names = new();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.unittest.json")));
            builder.UseSetting("WolverineSettings:EnableRegistrationPublisher", "false");
            builder.UseSetting("WolverineSettings:EnableValidationPublisher", "false");
            builder.UseSetting("WolverineSettings:EnableRegistrationListener", "false");
            builder.UseSetting("WolverineSettings:EnableOutboundListener", "false");
            builder.UseSetting("WolverineSettings:EnableValidationListener", "false");
            builder.ConfigureTestServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(new CaptureProcessor(names)));
            });
        });
        using var client = factory.CreateClient();
        using ActivitySource source = new("Wolverine");

        using (Activity activity = source.StartActivity("ASB receive", ActivityKind.Consumer))
        {
            Assert.NotNull(activity);
            activity.SetTag("messaging.destination", "example-queue");
        }

        Assert.Contains("ASB receive example-queue", names);
    }

    private sealed class CaptureProcessor(ConcurrentQueue<string> names) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            names.Enqueue(data.DisplayName);
        }
    }
}
