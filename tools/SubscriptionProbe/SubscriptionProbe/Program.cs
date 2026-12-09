using System.Reflection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

using SubscriptionProbe.Configuration;
using SubscriptionProbe.Wolverine;

using Wolverine;
using Wolverine.AzureServiceBus;

// Sends one probe command per validated subscription to the probe queue. The function app's probe
// handler posts the validation event, so requests originate from the function app's outbound IP.
// Results are logged by the function app: search Application Insights for "SubscriptionProbe result".
bool dryRun = args.Contains("--dry-run");

dryRun = true;
int? limit = null;
int limitIndex = Array.IndexOf(args, "--limit");

if (limitIndex >= 0)
{
    if (limitIndex + 1 >= args.Length || !int.TryParse(args[limitIndex + 1], out int parsedLimit) || parsedLimit < 1)
    {
        Console.Error.WriteLine("--limit requires a positive integer.");
        return 1;
    }

    limit = parsedLimit;
}

limit = 100;
IConfigurationRoot config = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", true, true)
    .AddUserSecrets(Assembly.GetExecutingAssembly())
    .Build();

EventsDbSettings eventsDbSettings = new();
config.GetRequiredSection("EventsDbSettings").Bind(eventsDbSettings);

ServiceBusSettings serviceBusSettings = new();
config.GetRequiredSection("ServiceBusSettings").Bind(serviceBusSettings);

List<ProbeSubscription> subscriptions = await ReadValidatedSubscriptions(eventsDbSettings, limit);
Console.WriteLine($"Found {subscriptions.Count} validated subscriptions.");

if (dryRun)
{
    foreach (ProbeSubscription subscription in subscriptions)
    {
        Console.WriteLine($"{subscription.Id}\t{subscription.EndPoint.Host}");
    }

    return 0;
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Error);

builder.Services.AddWolverine(opts =>
{
    opts.Policies.DisableConventionalLocalRouting();

    // Only SendAsync is used, so Wolverine's remote-invocation reply routing and node-coordination
    // queues aren't needed.
    opts.EnableRemoteInvocation = false;
    opts.UseAzureServiceBus(serviceBusSettings.ConnectionString).SystemQueuesAreEnabled(false);

    opts.PublishMessage<ProbeSubscriptionCommand>()
        .ToAzureServiceBusQueue(serviceBusSettings.ProbeQueueName)
        .SendInline();
});

using IHost host = builder.Build();
await host.StartAsync();

IMessageBus bus = host.Services.GetRequiredService<IMessageBus>();
foreach (ProbeSubscription subscription in subscriptions)
{
    await bus.SendAsync(new ProbeSubscriptionCommand(subscription));
}

await host.StopAsync();
Console.WriteLine($"Sent {subscriptions.Count} probe commands to queue '{serviceBusSettings.ProbeQueueName}'.");
return 0;

static async Task<List<ProbeSubscription>> ReadValidatedSubscriptions(EventsDbSettings settings, int? limit)
{
    List<ProbeSubscription> subscriptions = [];

    await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
    await using NpgsqlCommand command = dataSource.CreateCommand(
        "select id, endpointurl, consumer from events.subscription where validated = true order by id limit @limit");
    command.CommandTimeout = settings.CommandTimeoutSeconds;
    command.Parameters.AddWithValue("limit", (long)(limit ?? int.MaxValue));

    await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        int id = (int)reader.GetInt64(0);
        string endpoint = reader.GetString(1);
        string? consumer = reader.IsDBNull(2) ? null : reader.GetString(2);

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
        {
            Console.Error.WriteLine($"Skipping subscription {id}: endpoint is not a valid absolute URI.");
            continue;
        }

        subscriptions.Add(new ProbeSubscription(id, uri, consumer));
    }

    return subscriptions;
}
