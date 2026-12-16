namespace Altinn.Platform.Events.Functions.Configuration;

/// <summary>
/// Settings for the subscription probe handler, which tests subscriber endpoints with and
/// without a Maskinporten bearer token.
/// </summary>
public class SubscriptionProbeSettings
{
    /// <summary>
    /// Whether probe requests carry a Maskinporten bearer token. Run the probe once with this
    /// off and once with it on to compare the responses.
    /// </summary>
    public bool SendBearerToken { get; set; } = false;

    /// <summary>
    /// The number of seconds a probe request will wait for a response before timing out.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 30;
}
