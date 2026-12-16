using Altinn.ApiClients.Maskinporten.Extensions;
using Altinn.ApiClients.Maskinporten.Services;
using Altinn.Platform.Events.Functions.Configuration;
using Altinn.Platform.Events.Functions.Services;
using Altinn.Platform.Events.Functions.Wolverine.Handlers;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Altinn.Platform.Events.Functions.Extensions;

/// <summary>
/// Extension methods for registering the http client used to push events to subscriber webhooks.
/// </summary>
public static class WebhookServiceCollectionExtensions
{
    /// <summary>
    /// Registers the named webhook http client. When <see cref="EventsOutboundSettings.EnableWebhookAuthentication"/>
    /// is set, requests are authenticated with a Maskinporten token. Throws if the Maskinporten JWK is missing
    /// from configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="config">The configuration collection.</param>
    public static IServiceCollection AddWebhookHttpClient(this IServiceCollection services, IConfiguration config)
    {
        var eventsOutboundSettings = config.GetSection("EventsOutboundSettings").Get<EventsOutboundSettings>()
            ?? new EventsOutboundSettings();

        IConfigurationSection maskinportenSection = config.GetSection("EventsWebhookClient:MaskinportenSettings");

        if (eventsOutboundSettings.EnableWebhookAuthentication)
        {
            if (string.IsNullOrEmpty(maskinportenSection["EncodedJwk"]))
            {
                throw new InvalidOperationException("Webhook authentication is enabled, but the Maskinporten EncodedJwk was not found in configuration.");
            }

            services.AddMaskinportenHttpClient<SettingsJwkClientDefinition>(AsbWebhookService.HttpClientName, maskinportenSection);
        }
        else
        {
            services.AddHttpClient(AsbWebhookService.HttpClientName);
        }

        return services;
    }

    /// <summary>
    /// Registers the named http client used by the subscription probe handler. When
    /// <see cref="SubscriptionProbeSettings.SendBearerToken"/> is set, requests carry a Maskinporten token
    /// regardless of <see cref="EventsOutboundSettings.EnableWebhookAuthentication"/>. Throws if the
    /// Maskinporten JWK is missing from configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="config">The configuration collection.</param>
    public static IServiceCollection AddSubscriptionProbeHttpClient(this IServiceCollection services, IConfiguration config)
    {
        var probeSettings = config.GetSection("SubscriptionProbe").Get<SubscriptionProbeSettings>()
            ?? new SubscriptionProbeSettings();

        IConfigurationSection maskinportenSection = config.GetSection("EventsWebhookClient:MaskinportenSettings");

        if (probeSettings.SendBearerToken)
        {
            if (string.IsNullOrEmpty(maskinportenSection["EncodedJwk"]))
            {
                throw new InvalidOperationException("Subscription probe bearer token is enabled, but the Maskinporten EncodedJwk was not found in configuration.");
            }

            services.AddMaskinportenHttpClient<SettingsJwkClientDefinition>(ProbeSubscriptionHandler.HttpClientName, maskinportenSection);
        }
        else
        {
            services.AddHttpClient(ProbeSubscriptionHandler.HttpClientName);
        }

        return services;
    }
}
