#:package Aspire.Hosting.AppHost@17.0.0
#:package Aspire.Hosting.Dotnet@17.0.0
#:package Aspire.Hosting.PostgreSQL@17.0.0
#:package Aspire.Hosting.Azure.ServiceBus@17.0.0
#:package Aspire.Hosting.Azure.Functions@17.0.0
#:package Aspire.Hosting.Azure.Storage@17.0.0
#:property AspireUseCliBundle=true

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string Root = "../..";
const string OpenIdPath = "/authentication/api/v1/openid/";
const string VaultHost = "events.dev.localhost";

var builder = DistributedApplication.CreateBuilder(args);

builder.Configuration
    .AddJsonFile(Path.Combine(builder.AppHostDirectory, "appsettings.json"), optional: true)
    .AddJsonFile(Path.Combine(builder.AppHostDirectory, "appsettings.Local.json"), optional: true);

string localDirectory = Path.Combine(builder.AppHostDirectory, ".local");
Directory.CreateDirectory(localDirectory);

// No launch profile: launchSettings.json sets ASPNETCORE_URLS, which collides with Aspire's.
// A fixed, unproxied port, so the URLs in appsettings.json and the Bruno environments keep working.
var api = builder.AddDotnetProject("api", $"{Root}/src/Events/Altinn.Platform.Events.csproj", options => options.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: 5080, targetPort: 5080, isProxied: false)
    .WithUrl("http://localhost:5080/swagger", "Swagger")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    // The API caches subscription lookups for an hour. Locally a new subscription should match the next event.
    .WithEnvironment("PlatformSettings__SubscriptionCachingLifetimeInSeconds", builder.Configuration.GetValue("Api:SubscriptionCachingLifetimeInSeconds", 5).ToString());

// PostgreSQL with the roles and database from the README. Persistent, so the container and its data survive a restart of the app host.
// The API runs the migrations in src/Events/Migration itself when it starts.
var postgresPort = builder.Configuration.GetValue("Postgres:Port", 5440);
var postgres = builder.AddPostgres(
        "postgres",
        builder.AddParameter("postgres-user", "platform_events_admin"),
        builder.AddParameter("postgres-password", "Password", secret: true),
        port: postgresPort)
    .WithDataVolume(builder.Configuration["Postgres:Volume"] ?? "altinn-events-aspire-db")
    .WithInitFiles(Path.Combine(builder.AppHostDirectory, "postgres"))
    .WithLifetime(ContainerLifetime.Persistent);

// The API puts PostgreSQLSettings:EventsDbAdminPwd and EventsDbPwd ("Password") in place of {0}.
string connectionString = "Host=localhost;Port=" + postgresPort + ";Username={0};Password={{0}};Database=eventsdb";
api.WithEnvironment("PostgreSQLSettings__AdminConnectionString", string.Format(connectionString, "platform_events_admin"))
    .WithEnvironment("PostgreSQLSettings__ConnectionString", string.Format(connectionString, "platform_events") + ";Include Error Detail=True")
    .WaitFor(postgres);

// The Service Bus emulator with the queues in emulator/config.json. Its own containers and port, so it runs next to the emulator
// from emulator/docker-compose.yaml or another repository's.
var serviceBus = builder.AddAzureServiceBus("servicebus")
    .RunAsEmulator(emulator => emulator
        .WithConfigurationFile(Path.Combine(builder.AppHostDirectory, Root, "emulator/config.json"))
        .WithHostPort(builder.Configuration.GetValue("ServiceBus:Port", 5673))
        .WithLifetime(ContainerLifetime.Persistent));

// The registration listener runs in the API. The outbound and validation listeners run in Events.Functions in the cluster today,
// and move to the API once subscribers have whitelisted its IP (#1076). Listeners:Outbound and Listeners:Validation choose where they
// run here: "Functions" (default, as in the cluster) or "Api" (as after #1076). Nothing goes through Storage Queues either way: the
// publishers use Service Bus by default, and so does the outbound step of the registration pipeline.
bool outboundInFunctions = InFunctions("Outbound");
bool validationInFunctions = InFunctions("Validation");
api.WithEnvironment("WolverineSettings__ServiceBusConnectionString", serviceBus)
    .WithEnvironment("WolverineSettings__EnableRegistrationListener", "true")
    .WithEnvironment("WolverineSettings__EnableValidationListener", (!validationInFunctions).ToString())
    .WithEnvironment("WolverineSettings__EnableOutboundListener", (!outboundInFunctions).ToString())
    .WaitFor(serviceBus);

// The API signs its calls to Register with <parent of its working folder>/accesstoken/accesstokencredentials.pfx, which is mounted in
// the cluster. The Register mock does not check the token, so any certificate will do.
CreateAccessTokenSigningCertificate();

// The vault emulator and the webhook receiver serve https with the ASP.NET Core development certificate, which the API trusts once
// it is trusted on the machine.
var (devCertificatePath, devCertificatePassword) = ExportDevelopmentCertificate();

// Lowkey Vault in place of Azure Key Vault. The API needs a vault: Altinn.Common.AccessToken's PublicSigningKeyProvider is built for
// every authorized request and fails without kvSetting:SecretUri. The vault holds the public certificates the API checks platform
// access tokens against, so app events work too, and the private certificate Events.Functions signs its calls to the API with.
// DefaultAzureCredential gets its token from the emulator's managed identity endpoint.
// The Key Vault SDK only talks to a vault whose host ends with ".<resource in the vault's auth challenge>". The emulator answers with
// resource dev.localhost, and the development certificate covers *.dev.localhost, which .NET resolves to 127.0.0.1.
int keyVaultPort = builder.Configuration.GetValue("KeyVault:Port", 5085);
int keyVaultTokenPort = builder.Configuration.GetValue("KeyVault:TokenPort", 5086);
string keyVaultUrl = "https://" + VaultHost + ":" + keyVaultPort + "/";
var keyVault = builder.AddContainer("keyvault", "docker.io/nagyesta/lowkey-vault", "7.4.0")
    .WithBindMount(localDirectory, "/certs", isReadOnly: true)
    .WithEnvironment("LOWKEY_ARGS", string.Join(' ',
        "--server.port=" + keyVaultPort,
        "--LOWKEY_VAULT_NAMES=events",
        "--LOWKEY_VAULT_ALIASES=events.localhost=" + VaultHost + ":<port>",
        "--LOWKEY_AUTH_RESOURCE=dev.localhost",
        "--server.ssl.key-store=/certs/" + Path.GetFileName(devCertificatePath),
        "--server.ssl.key-store-type=PKCS12",
        "--server.ssl.key-store-password=" + devCertificatePassword))
    .WithEndpoint(port: keyVaultPort, targetPort: keyVaultPort, scheme: "https", name: "https", isProxied: false)
    .WithHttpEndpoint(port: keyVaultTokenPort, targetPort: 8080, name: "token", isProxied: false)
    .WithHttpHealthCheck("/metadata/identity/oauth2/token?resource=https://dev.localhost", endpointName: "token")
    .WithUrl(keyVaultUrl, "Vault");

builder.Eventing.Subscribe<ResourceReadyEvent>(keyVault.Resource, async (e, ct) =>
{
    var logger = e.Services.GetRequiredService<ResourceLoggerService>().GetLogger(keyVault.Resource);
    await SeedKeyVaultAsync(logger, ct);
});

string identityEndpoint = "http://localhost:" + keyVaultTokenPort + "/metadata/identity/oauth2/token";
api.WithEnvironment("kvSetting__SecretUri", keyVaultUrl)
    .WithEnvironment("IDENTITY_ENDPOINT", identityEndpoint)
    .WithEnvironment("IDENTITY_HEADER", "lowkey-vault")
    .WaitFor(keyVault);

// A local token issuer in place of the Altinn test token generator. The API trusts its tokens through OpenID discovery.
// Its Basic auth password is generated for the checkout and kept in the app host's Aspire secrets (aspire secret list).
int authPort = builder.Configuration.GetValue("Auth:Port", 5081);
string authUrl = "http://localhost:" + authPort;
var authPassword = builder.AddParameter("mock-auth-password", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true);
var auth = builder.AddDotnetProject("mock-auth", $"{Root}/tools/src/Altinn.Platform.Events.Tools.MockAuth/Altinn.Platform.Events.Tools.MockAuth.csproj", options => options.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: authPort, targetPort: authPort, isProxied: false)
    .WithUrlForEndpoint("http", u => u.DisplayLocation = UrlDisplayLocation.DetailsOnly)
    .WithUrl(authUrl + OpenIdPath + ".well-known/openid-configuration", "OpenID configuration")
    .WithEnvironment("MockAuthSettings__Port", authPort.ToString())
    .WithEnvironment("MockAuthSettings__SigningKey", CreateSigningKey())
    .WithEnvironment("MockAuthSettings__Username", "mock")
    .WithEnvironment("MockAuthSettings__Password", authPassword);
authPassword.WithParentRelationship(auth);

api.WithEnvironment("GeneralSettings__OpenIdWellKnownEndpoint", authUrl + OpenIdPath)
    .WaitFor(auth);

// Register, Authorization (PDP), and a webhook receiver to use as subscription endpoint. A system that is turned off keeps the
// endpoint from the API's own settings. The API only accepts https endpoints, so the receiver serves https with the ASP.NET Core
// development certificate, which the API trusts once it is trusted on the machine.
int registerPort = builder.Configuration.GetValue("Mocks:Register:Port", 5082);
int authorizationPort = builder.Configuration.GetValue("Mocks:Authorization:Port", 5083);
int webhooksPort = builder.Configuration.GetValue("Mocks:Webhooks:Port", 5084);
bool registerEnabled = builder.Configuration.GetValue("Mocks:Register:Enabled", true);
bool authorizationEnabled = builder.Configuration.GetValue("Mocks:Authorization:Enabled", true);
bool webhooksEnabled = builder.Configuration.GetValue("Mocks:Webhooks:Enabled", true);
string webhooksUrl = $"https://localhost:{webhooksPort}/webhooks/";

var mocks = builder.AddDotnetProject("wiremock-platform", $"{Root}/tools/src/Altinn.Platform.Events.Tools.PlatformMocks/Altinn.Platform.Events.Tools.PlatformMocks.csproj", options => options.ExcludeLaunchProfile = true)
    .WithEnvironment("PlatformMocksSettings__Register__Enabled", registerEnabled.ToString())
    .WithEnvironment("PlatformMocksSettings__Register__Port", registerPort.ToString())
    .WithEnvironment("PlatformMocksSettings__Authorization__Enabled", authorizationEnabled.ToString())
    .WithEnvironment("PlatformMocksSettings__Authorization__Port", authorizationPort.ToString())
    .WithEnvironment("PlatformMocksSettings__Webhooks__Enabled", webhooksEnabled.ToString())
    .WithEnvironment("PlatformMocksSettings__Webhooks__Port", webhooksPort.ToString());

if (webhooksEnabled)
{
    mocks.WithEnvironment("PlatformMocksSettings__Webhooks__CertificatePath", devCertificatePath)
        .WithEnvironment("PlatformMocksSettings__Webhooks__CertificatePassword", devCertificatePassword)
        // GET lists the paths the receiver has had deliveries to. GET /webhooks/{path} shows them.
        .WithUrl(webhooksUrl, "Webhook deliveries");
}

if (registerEnabled)
{
    api.WithEnvironment("PlatformSettings__RegisterApiBaseAddress", "http://localhost:" + registerPort + "/register/api/");
}

if (authorizationEnabled)
{
    api.WithEnvironment("PlatformSettings__ApiAuthorizationEndpoint", "http://localhost:" + authorizationPort + "/authorization/api/v1/");
}

api.WaitFor(mocks);

// Events.Functions, for the listeners that run there. It sends to the webhooks, and calls the API with platform access tokens signed
// with the certificate in the vault. Aspire runs it with the Azure Functions Core Tools (func), and gives it an Azurite emulator as
// host storage (AzureWebJobsStorage), which the Functions host needs.
//
// The Core Tools add the values in local.settings.json as environment variables, unless one with the same name is set. The settings
// below use the same names, so local.settings.json's at22 vault and Service Bus without port are not used.
IResourceBuilder<AzureFunctionsProjectResource>? functions = null;
if (outboundInFunctions || validationInFunctions)
{
    var functionsStorage = builder.AddAzureStorage("functions-storage").RunAsEmulator();

    functions = builder.AddAzureFunctionsProject("functions", $"{Root}/src/Events.Functions/Altinn.Platform.Events.Functions.csproj")
        .WithHostStorage(functionsStorage)
        .WithEnvironment("AZURE_FUNCTIONS_ENVIRONMENT", "Development")
        .WithEnvironment("Platform:ApiEventsEndpoint", "http://localhost:5080/events/api/v1/")
        .WithEnvironment("KeyVault:KeyVaultURI", keyVaultUrl)
        .WithEnvironment("IDENTITY_ENDPOINT", identityEndpoint)
        .WithEnvironment("IDENTITY_HEADER", "lowkey-vault")
        .WithEnvironment("WolverineSettings:ServiceBusConnectionString", serviceBus)
        .WithEnvironment("WolverineSettings:EnableOutboundListener", outboundInFunctions.ToString())
        .WithEnvironment("WolverineSettings:EnableValidationListener", validationInFunctions.ToString())
        .WithEnvironment("EventsOutboundSettings:EnableWebhookAuthentication", "false")
        // The legacy Storage Queue functions are not part of the flow. Functions still sends retries to a queue in Queue Storage, so
        // it gets the emulator's queues until that code is gone.
        .WithReference(functionsStorage.AddQueues("functions-queues"), "QueueStorage")
        .WithEnvironment("AzureWebJobs.EventsRegistration.Disabled", "true")
        .WithEnvironment("AzureWebJobs.EventsOutbound.Disabled", "true")
        .WithEnvironment("AzureWebJobs.SubscriptionValidation.Disabled", "true")
        // The host logs every request to the storage emulator.
        .WithEnvironment("AzureFunctionsJobHost__logging__logLevel__Azure.Core", "Warning")
        .WaitFor(serviceBus)
        .WaitFor(keyVault)
        .WaitFor(api);
}

AddTests("tests", api, $"{Root}/test/Altinn.Platform.Events.Tests/Altinn.Platform.Events.Tests.csproj");
AddTests("integration-tests", api, $"{Root}/test/Altinn.Platform.Events.IntegrationTests/Altinn.Platform.Events.IntegrationTests.csproj", "Run integration tests");
AddTests("tools-tests", mocks, $"{Root}/tools/Altinn.Platform.Events.Tools.slnx");
if (functions is not null)
{
    AddTests("functions-tests", functions, $"{Root}/test/Altinn.Platform.Events.Functions.Tests/Altinn.Platform.Events.Functions.Tests.csproj");
}

if (builder.ExecutionContext.IsRunMode)
{
    // Generated parameters only have a value once the app host runs.
    builder.Eventing.Subscribe<BeforeStartEvent>(async (_, cancellationToken) =>
        WriteBrunoEnvironment(await authPassword.Resource.GetValueAsync(cancellationToken) ?? string.Empty));
}

var app = builder.Build();

HashSet<string> pendingRestarts = [];
using var watcher = WatchSource(app.Services, $"{Root}/src/Events", api);
using var functionsWatcher = functions is null ? null : WatchSource(app.Services, $"{Root}/src/Events.Functions", functions);

app.Run();

bool InFunctions(string listener) => builder.Configuration.GetValue("Listeners:" + listener, "Functions") switch
{
    "Functions" => true,
    "Api" => false,
    var other => throw new InvalidOperationException($"Listeners:{listener} is '{other}'. Use 'Functions' or 'Api'."),
};

// Writes ".env.Aspire" in the Bruno collection, which Bruno builds that read .env.<environment name> files use while the Aspire
// environment is selected. It is git-ignored and written on every start, so it always matches the stack from this checkout.
void WriteBrunoEnvironment(string password)
{
    string collection = Path.Combine(builder.AppHostDirectory, Root, "test", "bruno");
    File.WriteAllLines(Path.Combine(collection, ".env.Aspire"),
    [
        "# Written by tools/aspire/apphost.cs on every start. Edits here are lost.",
        "TOKEN_URL=" + authUrl,
        "TOKEN_BASIC_AUTH_USER=mock",
        "TOKEN_BASIC_AUTH_PW=" + password,
        $"ALTINN_SLACK_WEBHOOK={webhooksUrl}ok/bruno",
    ]);
}

// Puts the public part of the test certificates mock-auth signs platform access tokens with in the vault, where the API looks up
// "<issuer>-access-token-public-cert" for the issuer of each token.
async Task SeedKeyVaultAsync(ILogger logger, CancellationToken cancellationToken)
{
    bool trustWarned = false;
    using var handler = new SocketsHttpHandler
    {
        // Straight to the container, so the seeding does not depend on how the machine resolves the vault's host name.
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, keyVaultPort, ct);
            return new NetworkStream(socket, ownsSocket: true);
        },
        SslOptions = new SslClientAuthenticationOptions
        {
            // The API checks the certificate. Here it is only reported, since the API's error says less about the cause.
            RemoteCertificateValidationCallback = (_, _, _, errors) =>
            {
                if (errors != SslPolicyErrors.None && !trustWarned)
                {
                    trustWarned = true;
                    logger.LogError("The development certificate is not trusted ({Errors}), so the API cannot reach the vault or the webhook receiver. Run 'dotnet dev-certs https --trust'.", errors);
                }

                return true;
            },
        },
    };

    using var client = new HttpClient(handler) { BaseAddress = new Uri(keyVaultUrl) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "lowkey-vault");

    foreach (var (issuer, file) in new[] { ("platform", "platform-org.pfx"), ("ttd", "ttd-org.pfx") })
    {
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(builder.AppHostDirectory, Root, "test/Altinn.Platform.Events.Tests", file), null);
        string name = issuer + "-access-token-public-cert";
        var response = await client.PutAsJsonAsync($"secrets/{name}?api-version=7.4", new { value = Convert.ToBase64String(certificate.Export(X509ContentType.Cert)) }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not add {name} to the vault: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }

    // Events.Functions signs its calls to the API with this one (KeyVault:PlatformCertSecretId), and the API checks them against
    // platform-access-token-public-cert above.
    using (var platformCertificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(builder.AppHostDirectory, Root, "test/Altinn.Platform.Events.Tests", "platform-org.pfx"), null, X509KeyStorageFlags.Exportable))
    {
        const string importPassword = "import";
        var response = await client.PostAsJsonAsync(
            "certificates/platform-access-token-private-cert/import?api-version=7.4",
            new { value = Convert.ToBase64String(platformCertificate.Export(X509ContentType.Pfx, importPassword)), pwd = importPassword },
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not add platform-access-token-private-cert to the vault: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }

    logger.LogInformation("Added the platform and ttd access token certificates to {Vault}", keyVaultUrl);
}

// A throwaway RSA key as a base64-encoded PKCS#8 private key, the format MockAuthSettings:SigningKey takes. New for each run.
static string CreateSigningKey()
{
    using var rsa = RSA.Create(2048);
    return Convert.ToBase64String(rsa.ExportPkcs8PrivateKey());
}

// The project runs in src/Events, so the file goes in src/accesstoken, which git ignores. An existing file is kept.
void CreateAccessTokenSigningCertificate()
{
    string folder = Path.Combine(builder.AppHostDirectory, Root, "src", "accesstoken");
    string path = Path.Combine(folder, "accesstokencredentials.pfx");
    if (File.Exists(path))
    {
        return;
    }

    Directory.CreateDirectory(folder);
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=altinn-events-aspire", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
    File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx));
}

// The webhook receiver serves https with the ASP.NET Core development certificate. The export is protected with a password made
// for this run, and goes in tools/aspire/.local, which git ignores.
(string Path, string Password) ExportDevelopmentCertificate()
{
    if (RunDotnet("dev-certs", "https", "--check", "--trust").ExitCode != 0)
    {
        Console.Error.WriteLine("warn: The ASP.NET Core development certificate is not trusted, so the API cannot send to the webhook receiver. Run 'dotnet dev-certs https --trust'.");
    }

    string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    string path = Path.Combine(localDirectory, "devcert.pfx");
    var (exitCode, output) = RunDotnet("dev-certs", "https", "--export-path", path, "--password", password, "--format", "Pfx");
    if (exitCode != 0 || !File.Exists(path))
    {
        throw new InvalidOperationException($"Could not export the development certificate. Run 'dotnet dev-certs https --trust' first. {output}");
    }

    return (path, password);
}

static (int ExitCode, string Output) RunDotnet(params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo("dotnet", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output);
}

void AddTests<T>(string name, IResourceBuilder<T> service, string project, string displayName = "Run tests")
    where T : IResource
{
    var tests = builder.AddExecutable(name, "dotnet", ".", "test", project)
        .WithExplicitStart()
        .WithParentRelationship(service.Resource);

    builder.Eventing.Subscribe<BeforeStartEvent>(async (e, ct) =>
    {
        var notifications = e.Services.GetRequiredService<ResourceNotificationService>();
        await notifications.PublishUpdateAsync(tests.Resource, s => s with { IsHidden = true });

        var stopping = e.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        _ = ShowTestResultAsync(notifications, tests.Resource, stopping);
    });

    service.WithCommand(
        "run-" + name,
        displayName,
        async context =>
        {
            await context.Services.GetRequiredService<ResourceNotificationService>().PublishUpdateAsync(tests.Resource, s => s with { IsHidden = false });
            return await context.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(tests.Resource, KnownResourceCommands.StartCommand, context.CancellationToken);
        },
        new CommandOptions { IconName = "Beaker", IsHighlighted = false });
}

// .sql is left out because the API build regenerates a .sql file under src on every run.
FileSystemWatcher WatchSource<T>(IServiceProvider services, string folder, IResourceBuilder<T> service)
    where T : IResource
{
    string[] extensions = [".cs", ".csproj", ".json"];
    var sourceWatcher = new FileSystemWatcher(Path.Combine(builder.AppHostDirectory, folder)) { IncludeSubdirectories = true };

    FileSystemEventHandler onChange = (_, e) =>
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        if (!extensions.Contains(Path.GetExtension(e.FullPath)) || e.FullPath.Contains($"{separator}bin{separator}") || e.FullPath.Contains($"{separator}obj{separator}"))
        {
            return;
        }

        _ = NotifyChangedAsync(services, service.Resource);
    };

    sourceWatcher.Changed += onChange;
    sourceWatcher.Created += onChange;
    sourceWatcher.Deleted += onChange;
    sourceWatcher.Renamed += (sender, e) => onChange(sender, e);
    sourceWatcher.EnableRaisingEvents = true;
    return sourceWatcher;
}

async Task NotifyChangedAsync(IServiceProvider services, IResource service)
{
    lock (pendingRestarts)
    {
        if (!pendingRestarts.Add(service.Name))
        {
            return;
        }
    }

    await Task.Delay(TimeSpan.FromSeconds(2));

    var result = await services.GetRequiredService<IInteractionService>().PromptNotificationAsync(
        $"{service.Name} has changed",
        "Rebuild it to pick up the changes.",
        new NotificationInteractionOptions { Intent = MessageIntent.Warning, PrimaryButtonText = "Rebuild" });

    lock (pendingRestarts)
    {
        pendingRestarts.Remove(service.Name);
    }

    if (!result.Canceled && result.Data)
    {
        await services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(service, KnownResourceCommands.RebuildCommand);
    }
}

async Task ShowTestResultAsync(ResourceNotificationService notifications, IResource tests, CancellationToken cancellationToken)
{
    await foreach (var update in notifications.WatchAsync(cancellationToken))
    {
        string? state = update.Snapshot.State?.Text;
        if (update.Resource != tests || update.Snapshot.ExitCode is not int exitCode || (state != KnownResourceStates.Finished && state != KnownResourceStates.Exited))
        {
            continue;
        }

        var result = exitCode == 0
            ? new ResourceStateSnapshot("Passed", KnownResourceStateStyles.Success)
            : new ResourceStateSnapshot("Failed", KnownResourceStateStyles.Error);

        await notifications.PublishUpdateAsync(tests, s => s with { State = result });
    }
}
