using ASync.Agent.Control;
using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.Contracts;

namespace ASync.App.Tests;

/// <summary>The shell's connection loop, pages, tray state and notifications, against a fake agent.</summary>
public class ShellViewModelTests
{
    [Fact]
    public async Task WithoutAnAgent_ItOffersToInstallTheService_ThenConnects()
    {
        await using var f = new ShellFixture();
        f.Agent.Available = false;
        f.Service.State = AgentServiceState.NotInstalled;
        f.Service.OnInstall = () => f.Agent.Available = true;
        f.Start();

        await ShellFixture.Until(() => f.Shell.Page is ServiceSetupViewModel, "the service page");
        var setup = (ServiceSetupViewModel)f.Shell.Page;
        Assert.True(setup.CanInstall);
        Assert.Equal(TrayStatus.Problem, f.Shell.TrayStatus);

        await setup.InstallCommand.ExecuteAsync(null);
        Assert.Equal(["install"], f.Service.Calls);
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel, "the dashboard");
        Assert.Equal("installed", f.Shell.Message);
    }

    [Fact]
    public async Task AnInstalledButStoppedService_IsStartedOnce_WithoutAsking()
    {
        await using var f = new ShellFixture();
        f.Agent.Available = false;
        f.Service.State = AgentServiceState.Stopped;
        f.Start();

        await ShellFixture.Until(() => f.Shell.Page is ServiceSetupViewModel, "the service page after the start did not help");
        Assert.Equal(["start"], f.Service.Calls); // tried once, then offers the button instead of starting it in a loop
        Assert.True(((ServiceSetupViewModel)f.Shell.Page).CanStart);

        f.Agent.Available = true;
        f.Shell.Retry();
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel, "the dashboard");
    }

    [Fact]
    public async Task WhenTheAgentStops_ItWaits_AndReconnects()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder()));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);

        f.Service.State = AgentServiceState.Running; // restarting under its service manager
        f.Agent.Stop();
        await ShellFixture.Until(() => f.Shell.Page is ConnectingViewModel, "the connecting page");
        Assert.Null(f.Shell.Session);
        Assert.Equal(TrayStatus.Problem, f.Shell.TrayStatus);

        f.Agent.Available = true;
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel && f.Agent.Connects == 2, "the reconnect");
    }

    [Fact]
    public async Task NotEnrolled_ShowsTheEnrollPage_AndEnrollmentSwitchesToTheDashboard()
    {
        await using var f = new ShellFixture().Start(Statuses.NotEnrolled());
        await ShellFixture.Until(() => f.Shell.Page is EnrollViewModel, "the enroll page");
        Assert.Equal(TrayStatus.Problem, f.Shell.TrayStatus);

        f.Agent.PushStatus(Statuses.Connected());
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        Assert.Equal("laptop", f.Shell.Dashboard.DeviceName);
        await ShellFixture.Until(() => f.Shell.TrayStatus == TrayStatus.Ok); // set right after the page
        Assert.Equal("ASync: no folders yet", f.Shell.TrayToolTip);
        Assert.True(f.Shell.Dashboard.HasNoFolders);
    }

    [Fact]
    public async Task TheTray_ShowsSyncing_ThenAProblem_ThenOk()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder(), Statuses.Folder(2, "Photos", "/p")));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        Assert.Equal(TrayStatus.Ok, f.Shell.TrayStatus);

        f.Agent.PushFolder(Statuses.Folder() with { Activity = FolderActivity.Syncing, Progress = new ProgressDto(2, 4, 1024, 4096, "a.txt") });
        await ShellFixture.Until(() => f.Shell.TrayStatus == TrayStatus.Syncing);
        Assert.Equal("ASync: syncing 1 folder", f.Shell.TrayToolTip);

        f.Agent.PushRun(Statuses.Folder() with { LastResult = new FolderRunDto(1, "Docs", false, "disk full", false, DateTimeOffset.UtcNow) });
        await ShellFixture.Until(() => f.Shell.TrayStatus == TrayStatus.Problem);
        Assert.Equal("ASync: Docs failed", f.Shell.TrayToolTip);

        f.Agent.PushRun(Statuses.Folder() with { LastResult = new FolderRunDto(1, "Docs", true, "1 up", false, DateTimeOffset.UtcNow) });
        await ShellFixture.Until(() => f.Shell.TrayStatus == TrayStatus.Ok);

        f.Agent.PushFolder(Statuses.Folder(2, "Photos", "/p") with { Alerts = [new FolderAlertDto(AlertKind.Overdue, "no run for 5 h", DateTimeOffset.UtcNow)] });
        await ShellFixture.Until(() => f.Shell.TrayStatus == TrayStatus.Problem);
        Assert.Equal("ASync: Photos: overdue", f.Shell.TrayToolTip);
    }

    [Fact]
    public async Task Notifications_ForTheFirstFailure_TheRecovery_AndConflicts_UnlessTurnedOff()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder()));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        FolderStatusDto Ran(bool ok, string message, int conflicts = 0) =>
            Statuses.Folder() with { LastResult = new FolderRunDto(1, "Docs", ok, message, false, DateTimeOffset.UtcNow, conflicts) };

        f.Agent.PushRun(Ran(false, "server unreachable"));
        f.Agent.PushRun(Ran(false, "server unreachable")); // the retry fails too: no second notification
        f.Agent.PushRun(Ran(true, "3 up", conflicts: 2));
        await ShellFixture.Until(() => f.Platform.Notifications.Count == 3, "three notifications");
        Assert.Equal(("Sync failed: Docs", "server unreachable"), f.Platform.Notifications[0]);
        Assert.Equal("Docs syncs again", f.Platform.Notifications[1].Title);
        Assert.Equal("2 conflicts in Docs", f.Platform.Notifications[2].Title);

        f.Shell.SaveSettings(f.Shell.Settings with { Notifications = false });
        f.Agent.PushRun(Ran(false, "again"));
        f.Agent.PushRun(Ran(true, "ok", conflicts: 1));
        await ShellFixture.Until(() => f.Shell.Dashboard.Folders[0].LastResultText == "ok");
        Assert.Equal(3, f.Platform.Notifications.Count);
    }

    [Fact]
    public async Task ALockedFolder_RaisesNoFailureNotification()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder() with { Locked = true }));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        f.Agent.PushRun(Statuses.Folder() with
        {
            Locked = true, LastResult = new FolderRunDto(1, "Docs", false, "locked", false, DateTimeOffset.UtcNow),
        });
        await ShellFixture.Until(() => f.Shell.Dashboard.Folders[0].LastResultText == "Failed: locked");
        Assert.Empty(f.Platform.Notifications);
    }

    [Fact]
    public async Task SuccessMessages_GoAwayByThemselves_ErrorsStay()
    {
        var agent = new FakeAgent();
        await using var shell = new ShellViewModel(agent, new FakeService(), new FakePlatform(), new MemorySettings())
        {
            MessageLifetime = TimeSpan.FromMilliseconds(100),
        };
        shell.ShowMessage("done");
        await ShellFixture.Until(() => shell.Message is null, "the message to go");
        shell.ShowMessage("broken", error: true);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal("broken", shell.Message);
    }

    [Fact]
    public async Task PauseAll_PausesEveryFolder_ThenResumeAll()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder(), Statuses.Folder(2, "Photos", "/p")));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        Assert.Equal("Pause all", f.Shell.PauseAllText);

        await f.Shell.PauseAllCommand.ExecuteAsync(null);
        Assert.Equal(["pause 1", "pause 2"], f.Agent.Calls);

        f.Agent.PushStatus(Statuses.Connected(Statuses.Folder() with { Paused = true }, Statuses.Folder(2, "Photos", "/p") with { Paused = true }));
        await ShellFixture.Until(() => f.Shell.AllPaused);
        Assert.Equal("Resume all", f.Shell.PauseAllText);
        f.Agent.Calls.Clear();
        await f.Shell.PauseAllCommand.ExecuteAsync(null);
        Assert.Equal(["resume 1", "resume 2"], f.Agent.Calls);
    }

    [Fact]
    public async Task SyncAll_ReportsTheResults_AndErrorsAreShown()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder()));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);

        await f.Shell.SyncAllCommand.ExecuteAsync(null);
        Assert.Equal("Synced 1 folder.", f.Shell.Message);
        Assert.False(f.Shell.MessageIsError);

        f.Agent.Fail = new ControlException("The agent is stopping.");
        await f.Shell.SyncAllCommand.ExecuteAsync(null);
        Assert.Equal(("The agent is stopping.", true), (f.Shell.Message, f.Shell.MessageIsError));
    }

    [Fact]
    public async Task OpenWebUi_OpensTheServer()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        await f.Shell.OpenWebUiCommand.ExecuteAsync(null);
        Assert.Equal(["https://sync.example.com"], f.Platform.Opened);
    }

    [Fact]
    public async Task VersionPill_OpensTheRepository()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        await f.Shell.OpenRepositoryCommand.ExecuteAsync(null);
        Assert.Equal(["https://github.com/jncchds/ASync"], f.Platform.Opened);
    }

    // ── Overlay stack ─────────────────────────────────────────────────────────

    private sealed class Overlay(bool dialog = false) : IOverlay
    {
        public int Closed { get; private set; }
        public bool IsDialog => dialog;
        public void OnClosed() => Closed++;
    }

    private sealed class OtherOverlay : IOverlay;

    [Fact]
    public async Task BusyFlag_IsSetWhileTheWorkRuns_AndClearedWhenItEndsOrThrows()
    {
        var seen = new List<bool>();
        var gate = new TaskCompletionSource<int>();
        var run = BusyFlag.Run(seen.Add, () => gate.Task);
        Assert.Equal([true], seen);
        gate.SetResult(7);
        Assert.Equal(7, await run);
        Assert.Equal([true, false], seen);

        await Assert.ThrowsAsync<IOException>(() => BusyFlag.Run(seen.Add, () => Task.FromException(new IOException("gone"))));
        Assert.Equal([true, false, true, false], seen);
    }

    [Fact]
    public async Task TryAsync_ReturnsTheError_ForAFormToShow_InsteadOfTheBanner()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        await ShellFixture.Until(() => f.Shell.Session is not null, "the session");
        Assert.Equal("refused", await f.Shell.TryAsync((_, _) => Task.FromException<string?>(new ControlException("refused"))));
        Assert.Null(f.Shell.Message);
        Assert.Null(await f.Shell.TryAsync((_, _) => Task.FromResult<string?>("done")));
        Assert.Equal("done", f.Shell.Message);
    }

    [Fact]
    public async Task Overlays_PushAndPop_DialogsSitOverCovers_AndEachIsClosedOnce()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        var shell = f.Shell;
        Assert.Null(shell.Current);
        Assert.False(shell.Pop());

        var dialog = new Overlay(dialog: true);
        var cover = new OtherOverlay();
        shell.Push(dialog);
        shell.Push(cover); // a cover opened later still sits below the dialog
        Assert.Same(dialog, shell.Current);
        Assert.Same(dialog, shell.CurrentDialog);
        Assert.Same(cover, shell.CurrentCover);

        Assert.True(shell.Pop());
        Assert.Equal(1, dialog.Closed);
        Assert.Same(cover, shell.Current);
        Assert.Null(shell.CurrentDialog);

        shell.Close(dialog); // not open any more: nothing happens
        Assert.Equal(1, dialog.Closed);
        Assert.True(shell.Pop());
        Assert.Empty(shell.Overlays);
    }

    [Fact]
    public async Task Overlays_PushReplacesOneOfTheSameType_AndMovesTheSameOneToTheTop()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        var shell = f.Shell;
        var first = new Overlay();
        var other = new OtherOverlay();
        shell.Push(first);
        shell.Push(other);
        shell.Push(first); // already open: to the top, not closed
        Assert.Equal(0, first.Closed);
        Assert.Equal([other, first], shell.Overlays);

        var second = new Overlay();
        shell.Push(second);
        Assert.Equal(1, first.Closed);
        Assert.Equal([other, second], shell.Overlays);
        Assert.Same(second, shell.Open<Overlay>());
    }

    [Fact]
    public async Task Back_ClosesTheLog_ThenSettings_ThenTheMessage()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected(Statuses.Folder()));
        await ShellFixture.Until(() => f.Shell.Page is DashboardViewModel);
        f.Shell.OpenSettingsCommand.Execute(null);
        await f.Shell.OpenLogCommand.ExecuteAsync(null);
        f.Shell.ShowMessage("Synced.");
        Assert.True(f.Shell.CoverFillsHeight);

        Assert.True(f.Shell.GoBack());
        Assert.Null(f.Shell.Open<LogViewModel>());
        Assert.IsType<SettingsViewModel>(f.Shell.Current);
        Assert.False(f.Shell.CoverFillsHeight);
        Assert.True(f.Shell.GoBack());
        Assert.Null(f.Shell.Current);
        Assert.True(f.Shell.GoBack());
        Assert.Null(f.Shell.Message);
        Assert.False(f.Shell.GoBack());
    }

    // ── Pairing links ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AnOpenedLink_WaitsForTheEnrollmentForm_AndIsDroppedOnceEnrolled()
    {
        var inbox = new PairingLinkInbox();
        Assert.False(inbox.Offer("https://example.com/"));
        Assert.True(inbox.Offer("async://pair?s=http%3A%2F%2F192.168.1.5%3A5100&c=ABCD-EFGH-JKMN"));
        Assert.False(inbox.Deliver(null)); // launched by the link: no shell yet

        await using var f = new ShellFixture();
        f.Agent.Status = Statuses.NotEnrolled();
        f.Start();
        inbox.Attach(f.Shell);
        await ShellFixture.Until(() => f.Shell.Page is EnrollViewModel, "the enrollment form");
        await ShellFixture.Until(() => !inbox.HasPending, "the link delivered");
        Assert.Equal(("http://192.168.1.5:5100", "ABCD-EFGH-JKMN"), (f.Shell.Enroll.Server, f.Shell.Enroll.Code));
        Assert.True(f.Shell.Enroll.UseCode);

        await using var enrolled = await new ShellFixture().StartAndWait(Statuses.Connected());
        await ShellFixture.Until(() => enrolled.Shell.Page is DashboardViewModel);
        Assert.True(inbox.Offer("ASYNC://pair?s=https%3A%2F%2Fother&c=QQQQ-RRRR-SSSS"));
        Assert.False(inbox.Deliver(enrolled.Shell));
        Assert.False(inbox.HasPending); // of no use when enrolled: dropped, and the person is told
        Assert.Contains("already added", enrolled.Shell.Message);
    }

    [Fact]
    public async Task ALinkArrivingWhileTheFormShows_IsDeliveredAtOnce_AndAnotherShellIsNotFilled()
    {
        await using var f = new ShellFixture();
        f.Agent.Status = Statuses.NotEnrolled();
        f.Start();
        var inbox = new PairingLinkInbox();
        inbox.Attach(f.Shell);
        await ShellFixture.Until(() => f.Shell.Page is EnrollViewModel, "the enrollment form");
        Assert.False(inbox.Deliver(f.Shell)); // nothing pending

        Assert.True(inbox.Offer("async://pair?s=https%3A%2F%2Fsync.example&c=WXYZ-2345-6789"));
        Assert.True(inbox.Deliver(f.Shell));
        Assert.Equal(("https://sync.example", "WXYZ-2345-6789"), (f.Shell.Enroll.Server, f.Shell.Enroll.Code));
        Assert.False(inbox.HasPending);
    }
}
