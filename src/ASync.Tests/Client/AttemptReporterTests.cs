using ASync.Client.Core;
using ASync.Contracts;

namespace ASync.Tests.Client;

public class AttemptReporterTests
{
    private static readonly DeviceConditions Phone = new(true, false, false) { BatteryPercent = 40, Network = NetworkKind.Cellular };

    [Fact]
    public async Task AnAttempt_GoesWithTheNetworkAndBattery()
    {
        var sent = new List<RunAttemptsRequest>();
        var reporter = new AttemptReporter((r, _) => { sent.Add(r); return Task.CompletedTask; }, () => Phone, TimeProvider.System);
        await reporter.Report(3, RunAttemptOutcome.Waiting, "Waiting for Wi-Fi", "push changed");

        var attempt = Assert.Single(Assert.Single(sent).Attempts);
        Assert.Equal((3, RunAttemptOutcome.Waiting, "push changed"), (attempt.FolderId, attempt.Outcome, attempt.Trigger));
        Assert.Equal(new DeviceStatusDto(NetworkKind.Cellular, true, false, 40, false), attempt.Status);
        Assert.NotNull(attempt.At);
    }

    [Fact]
    public async Task Offline_TheyWait_AndGoWithTheNextOne_InOrder()
    {
        var sent = new List<RunAttemptsRequest>();
        var online = false;
        var reporter = new AttemptReporter((r, _) =>
        {
            if (!online) throw new HttpRequestException("no network");
            sent.Add(r);
            return Task.CompletedTask;
        }, () => null, TimeProvider.System);

        await reporter.Report(1, RunAttemptOutcome.Waiting, "first", null);
        await reporter.Report(1, RunAttemptOutcome.Skipped, "second", null);
        Assert.Equal(2, reporter.Pending);
        Assert.Empty(sent);

        online = true;
        await reporter.Report(null, RunAttemptOutcome.Woken, "third", "push test");
        Assert.Equal(["first", "second", "third"], Assert.Single(sent).Attempts.Select(a => a.Message));
        Assert.Equal(0, reporter.Pending);
    }

    [Fact]
    public async Task Offline_KeepsTheNewest_AndARefusalIsNotSentAgain()
    {
        var reporter = new AttemptReporter((_, _) => throw new HttpRequestException("no network"), () => null, TimeProvider.System);
        for (var i = 0; i < RunAttemptLimits.MaxBatch + 5; i++) await reporter.Report(null, RunAttemptOutcome.Woken, $"wake {i}", null);
        Assert.Equal(RunAttemptLimits.MaxBatch, reporter.Pending);

        var refusing = new AttemptReporter((_, _) => throw new ApiException(System.Net.HttpStatusCode.NotFound, "Not found"), () => null, TimeProvider.System);
        await refusing.Report(null, RunAttemptOutcome.Woken, "old server", null);
        Assert.Equal(0, refusing.Pending);
    }

    [Fact]
    public void AMacsConditions_CarryTheCharge()
    {
        var mac = DesktopConditions.ParsePmset(" -InternalBattery-0 (id=1)\t54%; discharging; 3:00 remaining present: true\nNow drawing from 'Battery Power'");
        Assert.Equal((54, false), (mac.BatteryPercent, mac.Charging));
        Assert.Null(DesktopConditions.ParsePmset("Now drawing from 'AC Power'").BatteryPercent);
    }
}
