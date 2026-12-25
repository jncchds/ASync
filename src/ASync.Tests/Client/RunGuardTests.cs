using System.Net;
using System.Net.Http.Json;
using ASync.Client.Core;
using ASync.Contracts;
using ASync.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Tmds.DBus.Protocol;

namespace ASync.Tests.Client;

/// <summary>
/// Run conditions that change while a folder runs: the guard itself (the network at once, power after a minute), no request over a
/// metered network (retries included), and the agent: stopped runs wait and start again, without flipping on an unstable network.
/// </summary>
public class RunGuardTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly RunConditionsDto WifiOnly = new(UnmeteredOnly: true);
    private static readonly RunConditionsDto ChargingOnly = new(ChargingOnly: true);

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private sealed class Probe : IDeviceConditionsProbe
    {
        public volatile DeviceConditions Now = new(Metered: false, Charging: true, BatteryLow: false);
        public volatile Action? Changed;

        public DeviceConditions Read() => Now;

        public IDisposable Watch(Action changed)
        {
            Changed = changed;
            return new Unwatch(() => Changed = null);
        }

        /// <summary>The device changes and the system says so.</summary>
        public void Set(bool? metered = false, bool? charging = true, bool? low = false)
        {
            Now = new DeviceConditions(metered, charging, low);
            Changed?.Invoke();
        }
    }

    private static (RunGuard Guard, Probe Probe, ManualTimeProvider Clock, CancellationTokenSource Run) Guarded(RunConditionsDto rules,
        TimeSpan? networkRecheck = null)
    {
        var (probe, clock, run) = (new Probe(), new ManualTimeProvider(Start), new CancellationTokenSource());
        return (new RunGuard(rules, probe, clock, run, networkRecheck), probe, clock, run);
    }

    // ── The guard ─────────────────────────────────────────────────────────────

    [Fact]
    public void ALostNetwork_StopsTheRunWhenItIsStillLostAfterTheRecheck()
    {
        var (guard, probe, clock, run) = Guarded(WifiOnly);
        guard.Look();
        guard.CheckNetwork();
        Assert.False(run.IsCancellationRequested);
        probe.Now = new DeviceConditions(true, true, false);
        guard.Look();
        clock.Advance(RunGuard.DefaultNetworkRecheck - TimeSpan.FromSeconds(1));
        Assert.False(run.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(run.IsCancellationRequested);
        Assert.StartsWith("Stopped: no longer on Wi-Fi", guard.Lost);
    }

    [Fact]
    public void AMomentOnMobileData_DoesNotStopTheRun_EvenWithoutAnEvent()
    {
        var (guard, probe, clock, run) = Guarded(WifiOnly);
        probe.Now = new DeviceConditions(true, true, false);
        guard.Look();
        clock.Advance(TimeSpan.FromSeconds(2));
        probe.Now = new DeviceConditions(false, true, false); // iOS updates its reading, and says nothing
        clock.Advance(TimeSpan.FromSeconds(1)); // read again every second
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(run.IsCancellationRequested);
        Assert.Null(guard.Lost);
    }

    [Fact]
    public async Task ARequestDuringTheRecheck_Waits_AndGoesOutOnWifi_OrIsNotSent()
    {
        var (guard, probe, clock, run) = Guarded(WifiOnly);
        probe.Now = new DeviceConditions(true, true, false);
        var request = Task.Run(guard.CheckNetwork);
        await Task.Delay(200);
        Assert.False(request.IsCompleted); // nothing over mobile data
        probe.Now = new DeviceConditions(false, true, false);
        guard.Look(); // the system's event (the agent follows it for the guard)
        await request.WaitAsync(TimeSpan.FromSeconds(5)); // Wi-Fi again: it goes out

        probe.Now = new DeviceConditions(true, true, false);
        request = Task.Run(guard.CheckNetwork);
        await Task.Delay(200);
        Assert.False(request.IsCompleted);
        clock.Advance(RunGuard.DefaultNetworkRecheck);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(run.IsCancellationRequested);
    }

    [Fact]
    public void WithoutAnyEvent_TheRunLooksByItself()
    {
        var (_, probe, clock, run) = Guarded(WifiOnly);
        probe.Now = new DeviceConditions(true, true, false);
        clock.Advance(TimeSpan.FromSeconds(30));
        clock.Advance(RunGuard.DefaultNetworkRecheck - TimeSpan.FromSeconds(1));
        Assert.False(run.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(run.IsCancellationRequested);
    }

    [Fact]
    public void AShortUnplugging_DoesNotStopTheRun_ALongOneDoes()
    {
        var (guard, probe, clock, run) = Guarded(ChargingOnly);
        probe.Now = new DeviceConditions(false, false, false);
        guard.Look();
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.False(run.IsCancellationRequested);
        probe.Now = new DeviceConditions(false, true, false);
        guard.Look(); // plugged in again: the minute starts over next time
        probe.Now = new DeviceConditions(false, false, false);
        guard.Look();
        clock.Advance(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(run.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(run.IsCancellationRequested);
        Assert.StartsWith("Stopped: no longer charging", guard.Lost);
    }

    [Fact]
    public void ALowBattery_StopsAfterAMinute_AndTheNetworkStillAtOnce()
    {
        var (guard, probe, clock, run) = Guarded(new RunConditionsDto(UnmeteredOnly: true, BatteryNotLow: true));
        probe.Now = new DeviceConditions(false, false, true);
        guard.Look();
        guard.CheckNetwork(); // the network holds: requests go on during the minute
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(run.IsCancellationRequested);
        probe.Now = new DeviceConditions(true, false, true);
        guard.Look();
        clock.Advance(RunGuard.DefaultNetworkRecheck); // before the battery's minute is over
        Assert.True(run.IsCancellationRequested);
        Assert.Contains("Wi-Fi", guard.Lost);

        (guard, probe, clock, run) = Guarded(new RunConditionsDto(BatteryNotLow: true));
        probe.Now = new DeviceConditions(false, false, true, LowPowerMode: true);
        guard.Look();
        clock.Advance(RunGuard.PowerGrace);
        Assert.True(run.IsCancellationRequested);
        Assert.Contains("Low Power Mode", guard.Lost);
    }

    [Fact]
    public void UnknownValues_IgnoredRules_AndAFinishedRun_StopNothing()
    {
        var (guard, probe, clock, run) = Guarded(RunConditionsDto.All);
        probe.Now = DeviceConditions.Unknown;
        guard.Look();
        guard.CheckNetwork();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(run.IsCancellationRequested);

        guard.Dispose();
        probe.Now = new DeviceConditions(true, false, true);
        guard.Look();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(run.IsCancellationRequested);

        (guard, probe, clock, run) = Guarded(RunConditionsDto.All.Without(WifiOnly));
        probe.Now = new DeviceConditions(true, true, false);
        guard.Look();
        guard.CheckNetwork();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(run.IsCancellationRequested);
    }

    [Fact]
    public void AnUnstableNetwork_MakesTheFolderWaitLongerEachTime()
    {
        var clock = new ManualTimeProvider(Start);
        var steady = new SteadyWait(clock);
        Assert.Equal(TimeSpan.Zero, steady.Left());
        steady.Stopped();
        Assert.Equal(TimeSpan.Zero, steady.Left()); // the first time: at once
        steady.Stopped();
        Assert.Equal(TimeSpan.FromSeconds(30), steady.Left());
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(10), steady.Left());
        steady.Broken(); // it must hold without a break
        Assert.Equal(TimeSpan.FromSeconds(30), steady.Left());
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.Zero, steady.Left());
        steady.Stopped();
        Assert.Equal(TimeSpan.FromSeconds(60), steady.Left());
        for (var i = 0; i < 40; i++) steady.Stopped();
        Assert.Equal(SteadyWait.Longest, steady.Left());
        steady.WentThrough();
        Assert.Equal(TimeSpan.Zero, steady.Left());
        steady.Stopped();
        steady.Stopped();
        clock.Advance(SteadyWait.Forget + TimeSpan.FromSeconds(1));
        steady.Stopped(); // long ago: the first again
        Assert.Equal(TimeSpan.Zero, steady.Left());
    }

    // ── What the platforms read ───────────────────────────────────────────────

    [Theory]
    [InlineData(0u, null)]
    [InlineData(0x1u, false)]
    [InlineData(0x2u, true)]
    [InlineData(0x4u, true)]
    [InlineData(0x40001u, true)] // roaming
    [InlineData(0x80001u, false)] // only approaching a limit
    public void WindowsConnectionCosts_AreReadAsMetered(uint cost, bool? metered) => Assert.Equal(metered, WindowsNetworkCost.FromCost(cost));

    [Fact]
    public void ThisComputersConditions_CanBeReadAndFollowed()
    {
        // The real system calls (on Windows COM): they answer or say unknown, and following them fails nowhere.
        var probe = new DesktopConditions();
        using var watching = probe.Watch(() => { });
        Assert.NotNull(probe.Read());
        if (OperatingSystem.IsWindows()) _ = WindowsNetworkCost.Metered();
    }

    /// <summary>A private bus with a NetworkManager and a UPower on it that say something changed (the CI runners have neither).</summary>
    [SkippableFact]
    public async Task Linux_FollowsNetworkManagerAndUPower_OverDBus()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/dbus-daemon"), "needs dbus-daemon");
        using var daemon = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/dbus-daemon",
            ["--session", "--nofork", "--print-address=1", $"--address=unix:path={Path.Combine(_dir.Path, "bus")}"]) { RedirectStandardOutput = true })!;
        try
        {
            var address = (await daemon.StandardOutput.ReadLineAsync())!;
            var (looks, followed) = (0, 0);
            using var watching = LinuxConditionsEvents.Follow(() => Interlocked.Increment(ref looks), on => Volatile.Write(ref followed, on ? 1 : -1), address);
            await Until(() => Volatile.Read(ref followed) == 1 && Volatile.Read(ref looks) == 1, "the signals to be followed");

            using var services = new DBusConnection(address);
            await services.ConnectAsync();
            await services.RequestNameAsync("org.freedesktop.NetworkManager", RequestNameOptions.None);
            await services.RequestNameAsync("org.freedesktop.UPower", RequestNameOptions.None);
            void Changed(string path, string name)
            {
                using var writer = services.GetMessageWriter();
                writer.WriteSignalHeader(path: path, @interface: "org.freedesktop.DBus.Properties", member: "PropertiesChanged", signature: "sa{sv}as");
                writer.WriteString(name);
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["Metered"] = 1u });
                writer.WriteArray(Array.Empty<string>());
                services.TrySendMessage(writer.CreateMessage());
            }
            Changed("/org/freedesktop/NetworkManager", "org.freedesktop.NetworkManager");
            await Until(() => Volatile.Read(ref looks) == 2, "NetworkManager's signal");
            Changed("/org/freedesktop/UPower", "org.freedesktop.UPower");
            await Until(() => Volatile.Read(ref looks) == 3, "UPower's signal");
            Changed("/org/freedesktop/NetworkManager/Devices/1", "org.freedesktop.NetworkManager.Device"); // not ours
            Changed("/org/freedesktop/UPower/devices/DisplayDevice", "org.freedesktop.UPower.Device");
            await Until(() => Volatile.Read(ref looks) == 4, "the battery's signal");
            await Task.Delay(200);
            Assert.Equal(4, Volatile.Read(ref looks));

            daemon.Kill(); // the bus goes away: following ends, and nothing fails
            await Until(() => Volatile.Read(ref followed) == -1, "the end of the bus");
        }
        finally { if (!daemon.HasExited) daemon.Kill(); }
    }

    [Fact]
    public async Task Linux_WithoutABus_NothingIsFollowed()
    {
        var followed = 0;
        using var watching = LinuxConditionsEvents.Follow(() => Assert.Fail("nothing to follow"), on => Volatile.Write(ref followed, on ? 1 : -1),
            $"unix:path={Path.Combine(_dir.Path, "missing")}");
        await Until(() => Volatile.Read(ref followed) == -1, "the connection to fail");
    }

    // ── No request over mobile data ───────────────────────────────────────────

    /// <summary>A gateway whose connection breaks on the first part upload, as the device moves from Wi-Fi to mobile data.</summary>
    private sealed class SwitchingGateway(Probe probe, bool ranged) : HttpMessageHandler
    {
        public readonly List<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/device-auth/", StringComparison.Ordinal)) return Task.FromResult(SignIn(path)!);
            lock (Requests) Requests.Add($"{request.Method} {path[(path.IndexOf("/storage", StringComparison.Ordinal) + 8)..]}");
            if (!ranged && path.EndsWith("/uploads", StringComparison.Ordinal))
                return Task.FromResult(Json(new UploadSessionDto(Guid.Empty, 16 * 1024 * 1024, 3, [])));
            probe.Now = new DeviceConditions(true, true, false); // no event: only the check before the retry can see it
            throw new HttpRequestException("The network changed");
        }
    }

    internal static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType(), options: AsyncApiClient.Json) };

    internal static HttpResponseMessage? SignIn(string path) => path switch
    {
        "/api/device-auth/challenge" => Json(new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(2))),
        "/api/device-auth/token" => Json(new DeviceTokenDto("token", DateTime.UtcNow.AddMinutes(15))),
        _ => null,
    };

    private static DeviceIdentity Identity() => new("http://127.0.0.1:9", Guid.NewGuid(), 1, "me", "phone", DeviceIdentity.NewKeyPair().PrivateKey);

    [Fact]
    public async Task ARetryAfterTheSwitchToMobileData_IsNotSent()
    {
        var (guard, probe, _, run) = Guarded(WifiOnly, networkRecheck: TimeSpan.Zero);
        var gateway = new SwitchingGateway(probe, ranged: false);
        var identity = Identity();
        using var api = new AsyncApiClient(identity.ServerUrl, identity, gateway);
        var backend = new RemoteStorageBackend(api, 7) { BeforeRequest = guard.CheckNetwork, RetryDelay = TimeSpan.Zero, MaxPartsInFlight = 1 };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            backend.WriteAsync("film.mkv", new MemoryStream(new byte[40 * 1024 * 1024]), ct: run.Token));
        Assert.Equal(["POST /uploads", $"PUT /uploads/{Guid.Empty}/parts/0"], gateway.Requests); // neither the retry nor the next part
        Assert.True(run.IsCancellationRequested);
        Assert.Contains("Wi-Fi", guard.Lost);

        // Nothing else goes out for this run either: the next file, a listing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.OpenReadAsync("next.txt"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.StatAsync("next.txt"));
        Assert.Equal(2, gateway.Requests.Count);
    }

    // ── The agent ─────────────────────────────────────────────────────────────

    /// <summary>One folder; every run hangs on asking for the lease until it is stopped, so the leases count the runs.</summary>
    private sealed class HangingServer(DeviceFolderDto folder) : HttpMessageHandler
    {
        public int Leases;
        public int Hanging;
        /// <summary>The held request fails with a broken connection instead of being cancelled.</summary>
        public volatile TaskCompletionSource? Break;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/sync/folders/7/lease")
            {
                Interlocked.Increment(ref Leases);
                Interlocked.Increment(ref Hanging);
                try
                {
                    if (Break is { } breaks)
                    {
                        await breaks.Task;
                        throw new HttpRequestException("The network changed");
                    }
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally { Interlocked.Decrement(ref Hanging); }
            }
            return SignIn(path) ?? path switch
            {
                "/api/sync/folders" => Json(new List<DeviceFolderDto> { folder }),
                "/api/sync/folders/alerts" => Json(new List<DeviceFolderAlertDto>()),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            };
        }
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    private sealed record Rig(SyncAgent Agent, HangingServer Server, Probe Probe, ManualTimeProvider Clock, Func<Task> Stop)
    {
        public string? Waiting => Agent.Folders.Single().Waiting;

        public Task RunningAsync(int run) => Until(() => Server.Leases == run && Server.Hanging == 1 && Agent.AnyActive, $"run {run}");

        public Task WaitsAsync(string why) => Until(() => !Agent.AnyActive && Waiting?.Contains(why) == true, $"waiting for {why} (now: {Waiting})");

        public async Task NoNewRunAsync(int runs)
        {
            await Task.Delay(200);
            Assert.Equal(runs, Server.Leases);
        }
    }

    private async Task<Rig> StartAsync(RunConditionsDto conditions, bool rests = false)
    {
        var folder = new DeviceFolderDto(7, "docs", SyncMode.TwoWay, FolderEncryption.Transport, FolderKind.Files, 60, [],
            new RetentionDto(), 30, 30, 1, true, "/nowhere", null, false, conditions);
        var server = new HangingServer(folder);
        var (probe, clock) = (new Probe(), new ManualTimeProvider(Start));
        var identity = Identity();
        var api = new AsyncApiClient(identity.ServerUrl, identity, server);
        // As on the phones: no interval, so only the system's events (and the clock) can start a waiting folder.
        var agent = new SyncAgent(api, new FileClientStore(Path.Combine(_dir.Path, $"store-{Guid.NewGuid():N}")), NullLogger.Instance)
        {
            Conditions = probe, RunAtStart = false, RunOnInterval = false, Clock = clock,
            NetworkRecheck = TimeSpan.Zero, // the guard's tests cover the recheck
            RestAfterSystemStop = rests,
        };
        var cts = new CancellationTokenSource();
        var running = agent.RunAsync(cts.Token);
        await Until(() => agent.Folders.Count == 1 && probe.Changed is not null, "the folder list");
        return new Rig(agent, server, probe, clock, async () =>
        {
            await cts.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            await agent.DisposeAsync();
            api.Dispose();
            Assert.Null(probe.Changed); // no longer followed
        });
    }

    [Fact]
    public async Task ARunOnMobileData_StopsAsDeferred_WaitsAndStartsAgainOnWifi()
    {
        var rig = await StartAsync(WifiOnly);
        try
        {
            var run = rig.Agent.RequestRunAsync(7, automatic: true);
            await rig.RunningAsync(1);
            rig.Probe.Set(metered: true);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result is { Deferred: true, Skipped: true, Ok: true });
            Assert.StartsWith("Stopped: no longer on Wi-Fi", result.Message);
            await rig.WaitsAsync("Waiting for Wi-Fi");
            await rig.NoNewRunAsync(1);

            rig.Probe.Set(metered: false); // at once, without the interval or the clock
            await rig.RunningAsync(2);
            Assert.Null(rig.Waiting);
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task ATransferBrokenByTheSwitch_IsNoFailure()
    {
        var rig = await StartAsync(ChargingOnly);
        try
        {
            rig.Server.Break = new TaskCompletionSource();
            var run = rig.Agent.RequestRunAsync(7, automatic: true);
            await rig.RunningAsync(1);
            rig.Probe.Set(charging: false);
            await Task.Delay(200); // the guard starts its minute
            rig.Clock.Advance(RunGuard.PowerGrace);
            rig.Server.Break.SetResult(); // the connection breaks rather than being cancelled
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result is { Deferred: true, Ok: true }, result.Message);
            await rig.WaitsAsync("charger");
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task IgnoredConditions_StayIgnoredWhenTheyAreLostDuringTheRun()
    {
        var rig = await StartAsync(new RunConditionsDto(UnmeteredOnly: true, ChargingOnly: true));
        try
        {
            var run = rig.Agent.RequestRunAsync(7, ignore: WifiOnly);
            await rig.RunningAsync(1);
            rig.Probe.Set(metered: true);
            await Task.Delay(200);
            rig.Clock.Advance(TimeSpan.FromMinutes(2));
            await rig.NoNewRunAsync(1);
            Assert.Equal(1, rig.Server.Hanging); // still the same run

            rig.Probe.Set(metered: true, charging: false); // the one it keeps
            await Task.Delay(200);
            rig.Clock.Advance(RunGuard.PowerGrace);
            Assert.StartsWith("Stopped: no longer charging", (await run.WaitAsync(TimeSpan.FromSeconds(10))).Message);
            await rig.WaitsAsync("charger");
            rig.Probe.Set(metered: true, charging: true); // going on, it still ignores Wi-Fi
            await rig.RunningAsync(2);
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task ASyncNowTheSystemStopped_GoesOnWithoutTheIgnoredConditions()
    {
        var rig = await StartAsync(ChargingOnly);
        try
        {
            rig.Probe.Set(charging: false);
            var run = rig.Agent.RequestRunAsync(7, ignore: ChargingOnly);
            await rig.RunningAsync(1);
            Assert.Equal(1, rig.Agent.CancelRuns(cause: StopCause.System, why: "iOS ended it")); // the app left the screen and its time is over
            var stopped = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((true, false), (stopped.Deferred, stopped.Conditions));
            Assert.StartsWith("Stopped: iOS ended it; it continues on the next run", stopped.Message);
            rig.Agent.TriggerAll("app opened");
            await rig.RunningAsync(2);

            Assert.Equal(1, rig.Agent.CancelRuns()); // the person stops it: from here on it is the folder's own runs again
            await Until(() => !rig.Agent.AnyActive, "the stop");
            rig.Agent.TriggerAll("app opened");
            await rig.WaitsAsync("charger");
            await rig.NoNewRunAsync(2);
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task AfterTheSystemStoppedTheRuns_NoneStartsUntilTheAppHasTimeAgain()
    {
        var rig = await StartAsync(new RunConditionsDto(), rests: true);
        try
        {
            var run = rig.Agent.RequestRunAsync(7, automatic: true);
            await rig.RunningAsync(1);
            rig.Agent.Trigger(7, "new photos"); // waits for the run to end
            rig.Agent.CancelRuns(cause: StopCause.System, why: "iOS ended it");
            Assert.True((await run.WaitAsync(TimeSpan.FromSeconds(10))).Deferred);
            rig.Agent.Trigger(7, "new photos");
            await rig.NoNewRunAsync(1); // it would be frozen half way

            rig.Agent.Resume();
            await rig.RunningAsync(2); // what was asked for meanwhile

            // A run that somebody waits for: the app was woken.
            rig.Agent.CancelRuns(cause: StopCause.System);
            await Until(() => !rig.Agent.AnyActive, "the stop");
            await rig.NoNewRunAsync(2);
            _ = rig.Agent.RequestRunAsync(7, automatic: true);
            await rig.RunningAsync(3);

            // Nothing was asked for: nothing runs.
            rig.Agent.CancelRuns(cause: StopCause.System);
            await Until(() => !rig.Agent.AnyActive, "the stop");
            rig.Agent.Resume();
            await rig.NoNewRunAsync(3);
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task AStopBetweenWifiAndMobileData_WaitsForWifi()
    {
        var rig = await StartAsync(WifiOnly);
        try
        {
            var run = rig.Agent.RequestRunAsync(7, automatic: true);
            await rig.RunningAsync(1);
            rig.Probe.Set(metered: null); // no network for a moment
            Assert.Equal(1, rig.Agent.CancelRuns(cause: StopCause.Network)); // Android's scheduler notices first
            await Task.Delay(300);
            rig.Probe.Set(metered: true);
            Assert.StartsWith("Stopped: no longer on Wi-Fi", (await run.WaitAsync(TimeSpan.FromSeconds(10))).Message);
            await rig.WaitsAsync("Waiting for Wi-Fi");
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task AnUnfinishedSyncNow_IgnoresConditionsForHalfADayOnly_AndANewOneDecidesAgain()
    {
        var rig = await StartAsync(ChargingOnly);
        try
        {
            rig.Probe.Set(charging: false);
            _ = rig.Agent.RequestRunAsync(7, ignore: ChargingOnly);
            await rig.RunningAsync(1);
            rig.Agent.CancelRuns(cause: StopCause.System);
            await Until(() => !rig.Agent.AnyActive, "the stop");
            rig.Clock.Advance(SyncAgent.IgnoreKept);
            rig.Agent.TriggerAll("app opened");
            await rig.WaitsAsync("charger");

            _ = rig.Agent.RequestRunAsync(7, ignore: ChargingOnly);
            await rig.RunningAsync(2);
            rig.Agent.CancelRuns(cause: StopCause.System);
            await Until(() => !rig.Agent.AnyActive, "the second stop");
            Assert.True((await rig.Agent.RequestRunAsync(7, ignore: RunConditionsDto.None).WaitAsync(TimeSpan.FromSeconds(10))).Deferred);
            rig.Agent.TriggerAll("app opened");
            await rig.NoNewRunAsync(2);
        }
        finally { await rig.Stop(); }
    }

    [Fact]
    public async Task AnUnstableNetwork_DoesNotMakeTheFolderFlip()
    {
        var rig = await StartAsync(WifiOnly);
        try
        {
            rig.Agent.Trigger(7, "test");
            await rig.RunningAsync(1);
            rig.Probe.Set(metered: true);
            await rig.WaitsAsync("Wi-Fi");
            rig.Probe.Set(metered: false);
            await rig.RunningAsync(2); // once: at once
            rig.Probe.Set(metered: true);
            await rig.WaitsAsync("Wi-Fi");
            rig.Probe.Set(metered: false);
            await rig.WaitsAsync("steady"); // twice: Wi-Fi has to hold first
            rig.Agent.TriggerAll("reconnected"); // what comes with every change of the network
            await rig.NoNewRunAsync(2);

            rig.Clock.Advance(TimeSpan.FromSeconds(20));
            rig.Probe.Set(metered: true);
            await rig.WaitsAsync("Wi-Fi");
            rig.Probe.Set(metered: false);
            await rig.WaitsAsync("steady");
            rig.Clock.Advance(TimeSpan.FromSeconds(20)); // not without a break
            await rig.NoNewRunAsync(2);
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
            await rig.RunningAsync(3);

            // A person does not wait for it.
            rig.Probe.Set(metered: true);
            await rig.WaitsAsync("Wi-Fi");
            rig.Probe.Set(metered: false);
            await rig.WaitsAsync("steady");
            _ = rig.Agent.RequestRunAsync(7, ignore: RunConditionsDto.None).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            await rig.RunningAsync(4);
        }
        finally { await rig.Stop(); }
    }
}
