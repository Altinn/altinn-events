using System;
using System.Diagnostics;
using System.Threading.Tasks;

using Altinn.Platform.Events.Wolverine.Policies;

using Microsoft.Extensions.Hosting;

using Wolverine;
using Wolverine.Attributes;

using Xunit;

namespace Altinn.Platform.Events.Tests.TestingUtils;

public class WolverineHandlerTimingPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerPipeline_RecordsDurationForSuccessAndFailure(bool fail)
    {
        using IHost host = Host.CreateDefaultBuilder()
            .UseWolverine(options =>
            {
                options.Discovery.IncludeType(typeof(TimingTestHandler));
                options.Policies.Add(new WolverineHandlerTimingPolicy());
            })
            .Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        using Activity parent = new Activity("test").Start();
        TimingTestCommand command = new() { Fail = fail };

        if (fail)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => host.InvokeAsync(command));
        }
        else
        {
            await host.InvokeAsync(command);
        }

        Assert.NotNull(command.HandlerActivity);
        Assert.True(Assert.IsType<int>(command.HandlerActivity.GetTagItem("handle.duration.ms")) >= 0);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public sealed class TimingTestCommand
{
    public bool Fail { get; set; }

    public Activity HandlerActivity { get; set; }
}

[WolverineHandler]
public static class TimingTestHandler
{
    public static void Handle(TimingTestCommand command)
    {
        command.HandlerActivity = Activity.Current;
        if (command.Fail)
        {
            throw new InvalidOperationException("Expected test failure");
        }
    }
}
