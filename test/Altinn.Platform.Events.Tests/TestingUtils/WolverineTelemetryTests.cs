using System;
using System.Diagnostics;

using Altinn.Platform.Events.Telemetry;
using Altinn.Platform.Events.Wolverine.Middleware;

using Wolverine;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingUtils;

public class WolverineTelemetryTests
{
    [Theory]
    [InlineData("messaging.message_type")]
    [InlineData("message_type")]
    [InlineData("wolverine.message_type")]
    [InlineData("MESSAGING.MESSAGE_TYPE")]
    public void OnEnd_ReceiveWithMessageType_AppendsType(string tag)
    {
        using ActivityListener listener = CreateListener();
        using ActivitySource source = new("WolverineTelemetryTests");
        using Activity activity = source.StartActivity("ASB receive", ActivityKind.Consumer);
        Assert.NotNull(activity);
        activity.SetTag(tag, "ExampleCommand");

        new WolverineActivityNameProcessor().OnEnd(activity);

        Assert.Equal("ASB receive ExampleCommand", activity.DisplayName);
    }

    [Fact]
    public void OnEnd_ReceiveWithMatchingTagVariants_UsesFirstMatch()
    {
        using ActivityListener listener = CreateListener();
        using ActivitySource source = new("WolverineTelemetryTests");
        using Activity activity = source.StartActivity("ASB receive", ActivityKind.Consumer);
        Assert.NotNull(activity);
        activity.SetTag("MESSAGING.MESSAGE_TYPE", "FirstCommand");
        activity.SetTag("messaging.message_type", "SecondCommand");

        new WolverineActivityNameProcessor().OnEnd(activity);

        Assert.Equal("ASB receive FirstCommand", activity.DisplayName);
    }

    [Theory]
    [InlineData("messaging.destination")]
    [InlineData("messaging.destination.name")]
    public void OnEnd_SendWithDestination_PrefersQueueToMessageType(string destinationTag)
    {
        using ActivityListener listener = CreateListener();
        using ActivitySource source = new("WolverineTelemetryTests");
        using Activity activity = source.StartActivity("ASB send", ActivityKind.Producer);
        Assert.NotNull(activity);
        activity.SetTag(destinationTag, "sb://namespace.servicebus.windows.net/example-queue");
        activity.SetTag("messaging.message_type", "ExampleCommand");

        new WolverineActivityNameProcessor().OnEnd(activity);

        Assert.Equal("ASB send example-queue", activity.DisplayName);
    }

    [Fact]
    public void OnEnd_ReceiveWithUriDestination_UsesQueueName()
    {
        using ActivityListener listener = CreateListener();
        using ActivitySource source = new("WolverineTelemetryTests");
        using Activity activity = source.StartActivity("ASB receive", ActivityKind.Consumer);
        Assert.NotNull(activity);
        activity.SetTag("messaging.destination", new Uri("sb://namespace.servicebus.windows.net/example-queue"));

        new WolverineActivityNameProcessor().OnEnd(activity);

        Assert.Equal("ASB receive example-queue", activity.DisplayName);
    }

    [Theory]
    [InlineData(ActivityKind.Internal, "ASB receive")]
    [InlineData(ActivityKind.Consumer, "custom operation")]
    [InlineData(ActivityKind.Producer, "ASB send ExampleCommand")]
    public void OnEnd_ActivitiesOutsideNamingRules_AreUnchanged(ActivityKind kind, string name)
    {
        using ActivityListener listener = CreateListener();
        using ActivitySource source = new("WolverineTelemetryTests");
        using Activity activity = source.StartActivity(name, kind);
        Assert.NotNull(activity);
        activity.SetTag("messaging.message_type", "ExampleCommand");

        new WolverineActivityNameProcessor().OnEnd(activity);

        Assert.Equal(name, activity.DisplayName);
    }

    [Fact]
    public void Timing_RecordsDurationAndRemovesHeader()
    {
        using Activity activity = new Activity("handler").Start();
        Envelope envelope = new(new object());

        WolverineHandlerTimingMiddleware.Before(envelope);
        Assert.True(envelope.Headers.ContainsKey("wolverine-handler-started-at"));
        WolverineHandlerTimingMiddleware.After(envelope);

        Assert.True(Assert.IsType<int>(activity.GetTagItem("handle.duration.ms")) >= 0);
        Assert.False(envelope.Headers.ContainsKey("wolverine-handler-started-at"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-timestamp")]
    public void Timing_MissingOrInvalidTimestamp_DoesNotSetDuration(string timestamp)
    {
        using Activity activity = new Activity("handler").Start();
        Envelope envelope = new(new object());
        if (timestamp != null)
        {
            envelope.Headers["wolverine-handler-started-at"] = timestamp;
        }

        WolverineHandlerTimingMiddleware.After(envelope);

        Assert.Null(activity.GetTagItem("handle.duration.ms"));
    }

    private static ActivityListener CreateListener()
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "WolverineTelemetryTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
