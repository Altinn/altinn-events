using Altinn.Platform.Events.Tools.PlatformMocks.Configuration;
using Altinn.Platform.Events.Tools.PlatformMocks.Mocks.Webhooks;

using Xunit;

namespace Altinn.Platform.Events.Tools.Tests.PlatformMocks;

public class WebhookBehaviorTests
{
    private static readonly WebhooksMockSettings Settings = new() { SlowSeconds = 2, TimeoutSeconds = 7 };

    [Fact]
    public void Parse_NoParameters_Answers200()
    {
        var behavior = Parse("ok/a");

        Assert.Equal(new WebhookOutcome(WebhookOutcomeKind.Ok, 200, 0), behavior.Decide("e", 1));
        Assert.Equal(200, behavior.ValidationStatus);
    }

    [Fact]
    public void Parse_Shortcuts_SetTheirBehavior()
    {
        Assert.Equal(503, Parse("fail/a").Status);
        Assert.Equal(200, Parse("fail/a").ValidationStatus);
        Assert.Equal((2000, 2000), Parse("slow/a").DelayMilliseconds);
        Assert.Equal(400, Parse("unvalidated/a").ValidationStatus);
        Assert.Equal(200, Parse("unvalidated/a").Status);
        Assert.Equal(200, Parse("a/fail").Status);
    }

    [Fact]
    public void Parse_Query_OverridesShortcutAndIgnoresOtherParameters()
    {
        var behavior = Parse("fail/a", ("STATUS", "202"), ("code", "secret"), ("delay", "100-200"), ("validationStatus", "418"));

        Assert.Equal(202, behavior.Status);
        Assert.Equal(418, behavior.ValidationStatus);
        Assert.Equal((100, 200), behavior.DelayMilliseconds);
    }

    [Theory]
    [InlineData("status", "abc")]
    [InlineData("status", "42")]
    [InlineData("failRate", "2")]
    [InlineData("failRate", "-0.1")]
    [InlineData("delay", "500-100")]
    [InlineData("delay", "-5")]
    [InlineData("failFirst", "-1")]
    [InlineData("faultRate", "x")]
    [InlineData("seed", "x")]
    public void Parse_InvalidValue_Throws(string name, string value)
    {
        var exception = Assert.Throws<FormatException>(() => Parse("a", (name, value)));
        Assert.Contains(name, exception.Message);
    }

    [Fact]
    public void Decide_FailFirst_FailsTheFirstDeliveriesOfEachEvent()
    {
        var behavior = Parse("a", ("failFirst", "2"), ("failStatus", "500"));

        Assert.Equal(WebhookOutcomeKind.FailFirst, behavior.Decide("e", 1).Kind);
        Assert.Equal(500, behavior.Decide("e", 2).Status);
        Assert.Equal(new WebhookOutcome(WebhookOutcomeKind.Ok, 200, 0), behavior.Decide("e", 3));
    }

    [Fact]
    public void Decide_StatusOutsideSuccess_IsStatusOutcome()
    {
        Assert.Equal(new WebhookOutcome(WebhookOutcomeKind.Status, 410, 0), Parse("a", ("status", "410")).Decide("e", 1));
    }

    [Fact]
    public void Decide_Seed_IsRepeatableAndHitsTheRate()
    {
        var behavior = Parse("a", ("failRate", "0.3"), ("delay", "0-1000"), ("seed", "42"));
        var outcomes = Enumerable.Range(0, 2000).Select(i => behavior.Decide("event-" + i, 1)).ToList();

        Assert.Equal(outcomes, Enumerable.Range(0, 2000).Select(i => behavior.Decide("event-" + i, 1)));
        Assert.InRange(outcomes.Count(o => o.Kind == WebhookOutcomeKind.FailRate) / 2000.0, 0.25, 0.35);
        Assert.All(outcomes, o => Assert.InRange(o.DelayMilliseconds, 0, 1000));
        Assert.InRange(outcomes.Average(o => o.DelayMilliseconds), 400, 600);

        var otherSeed = Parse("a", ("failRate", "0.3"), ("delay", "0-1000"), ("seed", "43"));
        Assert.NotEqual(outcomes, Enumerable.Range(0, 2000).Select(i => otherSeed.Decide("event-" + i, 1)));
    }

    [Fact]
    public void Decide_FaultRate_AnswersWithAnInvalidStatus()
    {
        Assert.Equal(new WebhookOutcome(WebhookOutcomeKind.Fault, 99, 0), Parse("a", ("faultRate", "1"), ("failFirst", "3")).Decide("e", 1));
        Assert.Equal(WebhookOutcomeKind.Ok, Parse("a", ("faultRate", "0")).Decide("e", 1).Kind);
    }

    [Fact]
    public void Decide_Timeout_HoldsForTimeoutSeconds()
    {
        Assert.Equal(new WebhookOutcome(WebhookOutcomeKind.Timeout, 200, 7100), Parse("a", ("timeoutRate", "1"), ("delay", "100")).Decide("e", 1));
        Assert.Equal(2000, Parse("a", ("timeoutRate", "1"), ("timeoutSeconds", "2")).Decide("e", 1).DelayMilliseconds);
    }

    private static WebhookBehavior Parse(string path, params (string Name, string Value)[] query)
    {
        return WebhookBehavior.Parse(path, query.ToDictionary(q => q.Name, q => q.Value), Settings);
    }
}
