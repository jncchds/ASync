using ASync.Api.HostedServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Server;

/// <summary><see cref="ScheduledService"/>: runs on its schedule, survives a failed pass, and does nothing when turned off.</summary>
public class ScheduledServiceTests
{
    private sealed class Job(bool enabled, Func<int, Task> pass)
        : ScheduledService(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger.Instance)
    {
        public int Passes;
        public readonly TaskCompletionSource ThirdPass = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override bool Enabled => enabled;
        protected override TimeSpan Every => TimeSpan.FromMilliseconds(10);
        protected override string Failed => "failed";

        protected override async Task RunAsync(IServiceProvider services, CancellationToken ct)
        {
            var n = ++Passes;
            if (n == 3) ThirdPass.TrySetResult();
            await pass(n);
        }
    }

    [Fact]
    public async Task RunsAgainAndAgain_EvenAfterAFailedPass()
    {
        var job = new Job(true, n => n == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask);
        await job.StartAsync(CancellationToken.None);
        await job.ThirdPass.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await job.StopAsync(CancellationToken.None);
        Assert.True(job.Passes >= 3);
    }

    [Fact]
    public async Task WhenTurnedOff_NeverRuns()
    {
        var job = new Job(false, _ => Task.CompletedTask);
        await job.StartAsync(CancellationToken.None);
        await job.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)); // returns at once
        await Task.Delay(50);
        Assert.Equal(0, job.Passes);
        await job.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stopping_EndsTheLoop()
    {
        var job = new Job(true, _ => Task.CompletedTask);
        await job.StartAsync(CancellationToken.None);
        await job.ThirdPass.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await job.StopAsync(CancellationToken.None);
        Assert.True(job.ExecuteTask!.IsCompletedSuccessfully);
    }
}
