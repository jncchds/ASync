using System.Globalization;
using System.Text;
using System.Text.Json;
using ASync.Client.Core;
using ASync.Client.Core.Background;
using ASync.Client.Core.Sync;
using ASync.Contracts;

namespace ASync.App.iOS;

// The decisions of the iPhone's background work (AGENTS.md "iOS background work (task 22)"), in plain C# so they are tested
// on Linux (ASync.App.Tests links this file): which BGTaskScheduler requests the folder list asks for, which folders a task
// runs and how it reports, the run conditions from what iOS tells, the reminders, the silent pushes, whether this build can
// register for APNs, and the background-time assertion around runs. The iOS calls behind the interfaces are in IosBackground.cs.

/// <summary>
/// The kinds of background task the app registers (<c>BGTaskSchedulerPermittedIdentifiers</c> in Info.plist). Charging is a processing
/// task of its own for the folders that sync only while charging, so they do not make the other folders' wait for a charger.
/// </summary>
public enum IosTaskKind { Refresh, Processing, Charging }

/// <summary>
/// One <c>BGTaskRequest</c> to submit: a <c>BGAppRefreshTaskRequest</c> (a short slot, about 30 s: download folders, small
/// changes) or a <c>BGProcessingTaskRequest</c> (minutes, usually overnight while the phone charges and idles), with its
/// earliest begin <paramref name="DelayMinutes"/> after it is submitted.
/// </summary>
public sealed record IosTaskRequest(IosTaskKind Kind, int DelayMinutes, bool RequiresNetwork, bool RequiresExternalPower)
{
    public const string RefreshId = "ua.pp.chds.async.refresh";
    public const string ProcessingId = "ua.pp.chds.async.processing";

    public const string ChargingId = "ua.pp.chds.async.charging";

    public string Identifier => IdOf(Kind);

    public static string IdOf(IosTaskKind kind) => kind switch
    {
        IosTaskKind.Refresh => RefreshId,
        IosTaskKind.Charging => ChargingId,
        _ => ProcessingId,
    };

    /// <summary>Changes whenever the request must be submitted again (not when only time passed).</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{DelayMinutes}|{RequiresNetwork}|{RequiresExternalPower}");

    /// <summary>The request a kept <see cref="Key"/> stands for; null for anything else.</summary>
    public static IosTaskRequest? FromKey(IosTaskKind kind, string key) =>
        key.Split('|') is [var delay, var network, var power] && int.TryParse(delay, CultureInfo.InvariantCulture, out var minutes)
        && bool.TryParse(network, out var n) && bool.TryParse(power, out var p) ? new IosTaskRequest(kind, minutes, n, p) : null;

    public static IosTaskKind? KindOf(string identifier) =>
        identifier switch { RefreshId => IosTaskKind.Refresh, ProcessingId => IosTaskKind.Processing, ChargingId => IosTaskKind.Charging, _ => null };
}

/// <summary>What to change with BGTaskScheduler: submit these (afresh), cancel those.</summary>
public sealed record IosTaskChanges(IReadOnlyList<IosTaskRequest> Submit, IReadOnlyList<IosTaskKind> Cancel)
{
    public bool IsEmpty => Submit.Count == 0 && Cancel.Count == 0;
}

public static class IosBackgroundPlan
{
    /// <summary>
    /// The shortest earliest-begin delay asked for. iOS treats it as "not before": when a task really runs is iOS's decision
    /// (how often the app is used, battery, Low Power Mode, Background App Refresh), usually hours apart, never more than one
    /// pending request per identifier.
    /// </summary>
    public const int MinimumDelayMinutes = BackgroundPlanner.MinimumIntervalMinutes;

    /// <summary>A folder counts as due this long before its interval is over (iOS's slots are rare: take the run).</summary>
    public static readonly TimeSpan DueSlack = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The requests the folders need (<see cref="BackgroundPlanner.Plan"/>), all with network: for the folders that need no charger a
    /// refresh and a processing task at their shortest interval; for those that sync only while charging a processing task of their own
    /// that asks for external power. A folder whose last run was cut off (<paramref name="interrupted"/>) asks for the earliest slot
    /// instead of its interval: it has more to send.
    /// </summary>
    public static IReadOnlyList<IosTaskRequest> Requests(IReadOnlyList<ScheduledFolder> plan, IReadOnlySet<int>? interrupted = null)
    {
        int Delay(List<ScheduledFolder> folders) => Math.Max(MinimumDelayMinutes,
            folders.Min(f => interrupted?.Contains(f.FolderId) == true ? MinimumDelayMinutes : f.IntervalMinutes));
        var requests = new List<IosTaskRequest>();
        var anyPower = plan.Where(f => !f.ChargingOnly).ToList();
        var charging = plan.Where(f => f.ChargingOnly).ToList();
        if (anyPower.Count > 0)
        {
            requests.Add(new IosTaskRequest(IosTaskKind.Refresh, Delay(anyPower), true, false));
            requests.Add(new IosTaskRequest(IosTaskKind.Processing, Delay(anyPower), true, false));
        }
        if (charging.Count > 0) requests.Add(new IosTaskRequest(IosTaskKind.Charging, Delay(charging), true, true));
        return requests;
    }

    /// <summary>
    /// What to submit and cancel. <paramref name="applied"/>: the keys last submitted (kept in the store);
    /// <paramref name="pending"/>: what BGTaskScheduler still has (null = not known; a force-quit or a reinstall drops them).
    /// <paramref name="ran"/>: a task of this kind just ran (or was cut off), so its next one is submitted afresh with a new
    /// earliest begin. Otherwise an unchanged request stays as it is: submitting it again would move its earliest begin on
    /// with every folder-list change.
    /// </summary>
    public static IosTaskChanges Diff(IReadOnlyDictionary<IosTaskKind, string> applied, IReadOnlySet<IosTaskKind>? pending,
        IReadOnlyList<IosTaskRequest> requests, IosTaskKind? ran = null)
    {
        var submit = requests.Where(r => r.Kind == ran || !applied.TryGetValue(r.Kind, out var key) || key != r.Key
                                         || pending is not null && !pending.Contains(r.Kind)).ToList();
        var cancel = applied.Keys.Concat(pending ?? (IEnumerable<IosTaskKind>)[]).Distinct()
            .Where(k => requests.All(r => r.Kind != k)).Order().ToList();
        return new IosTaskChanges(submit, cancel);
    }

    /// <summary>
    /// The folders a task runs now: those due (no successful run known here, or their interval is over, less
    /// <see cref="DueSlack"/>, or their last run was cut off); only a charging task takes folders that sync only while charging
    /// unless the phone charges.
    /// Their run conditions are checked again by the agent (a blocked one ends <i>Deferred</i>).
    /// </summary>
    public static IReadOnlyList<int> FoldersFor(IosTaskKind kind, IReadOnlyList<ScheduledFolder> plan,
        IReadOnlyDictionary<int, DateTimeOffset> lastSuccess, DateTimeOffset now, bool? charging = null, IReadOnlySet<int>? interrupted = null) =>
        [.. plan.Where(f => kind == IosTaskKind.Charging || !f.ChargingOnly || charging == true)
            .Where(f => interrupted?.Contains(f.FolderId) == true || IsDue(f, lastSuccess, now))
            .Select(f => f.FolderId)];

    public static bool IsDue(ScheduledFolder folder, IReadOnlyDictionary<int, DateTimeOffset> lastSuccess, DateTimeOffset now) =>
        !lastSuccess.TryGetValue(folder.FolderId, out var last) || now - last >= TimeSpan.FromMinutes(folder.IntervalMinutes) - DueSlack;

    /// <summary>
    /// What the task reports with <c>setTaskCompleted(success:)</c>: success when it was not cut off and every folder ran or
    /// waited for its conditions; not when iOS ended it first (the runs were stopped and continue next time), a folder failed
    /// (reported to the server, which alerts), or another device held one.
    /// </summary>
    public static bool Succeeded(IEnumerable<FolderRunResult> results, bool expired) =>
        !expired && results.All(r => r.Ok && (!r.Skipped || r.Deferred && !IsStopped(r)));

    /// <summary>A run that <c>SyncAgent.CancelRuns</c> stopped ("Stopped: …; it continues on the next run").</summary>
    public static bool IsStopped(FolderRunResult r) => r is { Deferred: true } && r.Message.StartsWith("Stopped", StringComparison.Ordinal);
}

/// <summary>The battery as UIDevice reports it (UIDeviceBatteryState).</summary>
public enum IosBatteryState { Unknown, Unplugged, Charging, Full }

/// <summary>
/// The run conditions from what iOS tells: the network from NWPathMonitor (metered = <c>isExpensive</c>, a cellular
/// connection or a phone's hotspot, or <c>isConstrained</c>, Low Data Mode; unknown without a usable path), the power
/// from UIDevice (charging = Charging or Full; low = at most 15 % and not charging) and Low Power Mode, which counts as a
/// low battery (iOS holds background work back then too). The simulator reports an unknown battery: nothing blocks there.
/// The charge and the kind of network go to the server with each report (the Devices page).
/// </summary>
public static class IosConditions
{
    public static DeviceConditions Map(bool? pathSatisfied, bool expensive, bool constrained, IosBatteryState battery, float level, bool lowPowerMode,
        NetworkKind network = NetworkKind.Unknown)
    {
        bool? metered = pathSatisfied == true ? expensive || constrained : null;
        bool? charging = battery == IosBatteryState.Unknown ? null : battery is IosBatteryState.Charging or IosBatteryState.Full;
        bool? low = lowPowerMode ? true
            : battery == IosBatteryState.Unknown || level < 0 ? null
            : charging == false && (int)Math.Round(level * 100) <= RunConditions.LowBatteryPercent; // UIDevice reports 5 % steps as floats
        return new DeviceConditions(metered, charging, low, lowPowerMode)
        {
            BatteryPercent = battery == IosBatteryState.Unknown || level < 0 ? null : (int)Math.Round(level * 100),
            Network = pathSatisfied == false ? NetworkKind.None : pathSatisfied == true ? network : NetworkKind.Unknown,
        };
    }
}

/// <summary>A silent push (<c>{"aps":{"content-available":1},"async":"wake","reason":…}</c>) and what the app answers.</summary>
public static class IosWake
{
    /// <summary>The time iOS gives a woken app is 30 s; runs are stopped cleanly after this and continue later.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>iOS gets its answer after this whatever still goes on (<see cref="IosDeadline"/>): stopping the runs, telling the server.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(28);

    /// <summary>The wake's reason, or null when the notification is not ours. Unknown reasons count as a change.</summary>
    public static string? Reason(IReadOnlyDictionary<string, string?> userInfo)
    {
        if (!userInfo.TryGetValue("async", out var tag) || tag != "wake") return null;
        return userInfo.TryGetValue("reason", out var reason) && reason is PushWake.Changed or PushWake.Overdue or PushWake.Due or PushWake.Test or PushWake.Browse or PushWake.SyncNow
            ? reason : PushWake.Changed;
    }

    /// <summary>What a Sync now wake-up asks for; null for other wakes and from servers before 1.8.</summary>
    public static SyncNowWake? Sync(IReadOnlyDictionary<string, string?> userInfo) => Reason(userInfo) == PushWake.SyncNow
        ? SyncNowWake.Parse(userInfo.GetValueOrDefault(SyncNowWake.FolderField), userInfo.GetValueOrDefault(SyncNowWake.IgnoreField))
        : null;

    public enum FetchResult { NewData, NoData, Failed }

    /// <summary>The fetch completion's value: NewData when a folder ran, Failed when one failed, else NoData.</summary>
    public static FetchResult Result(IReadOnlyCollection<FolderRunResult> results) =>
        results.Any(r => !r.Ok) ? FetchResult.Failed
        : results.Any(r => r is { Ok: true, Skipped: false }) ? FetchResult.NewData
        : FetchResult.NoData;
}

/// <summary>Whether this build may register for remote notifications, and in which APNs environment.</summary>
public sealed record ApnsDecision(bool Register, string? Environment, string Why);

/// <summary>
/// APNs needs the <c>aps-environment</c> entitlement, which only a build signed with a paid account's profile has. The
/// app reads its own <c>embedded.mobileprovision</c> (a signed plist; its XML is searched as text):
/// <list type="bullet">
/// <item>the simulator: no registration (the ad hoc build has no entitlement; <c>xcrun simctl push</c> delivers anyway);</item>
/// <item>a profile with <c>aps-environment</c> (development or ad hoc builds): register in that environment;</item>
/// <item>a profile without it (SideStore/AltStore re-signing with a free account, the unsigned .ipa): no registration, no
///   error, no prompt: the app relies on iOS's background tasks, the reminder and being opened ("Working without push");</item>
/// <item>no profile on a device: an App Store or TestFlight build, whose profile Apple removed: register for production.</item>
/// </list>
/// </summary>
public static class ApnsEntitlement
{
    public static string? ApsEnvironment(byte[]? profile)
    {
        if (profile is null || profile.Length == 0) return null;
        var text = Encoding.Latin1.GetString(profile);
        var key = text.IndexOf("<key>aps-environment</key>", StringComparison.Ordinal);
        if (key < 0) return null;
        var start = text.IndexOf("<string>", key, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf("</string>", start, StringComparison.Ordinal);
        return end < 0 ? null : text[(start + "<string>".Length)..end].Trim() is { Length: > 0 } v ? v : null;
    }

    public static ApnsDecision Decide(bool simulator, byte[]? profile)
    {
        if (simulator) return new ApnsDecision(false, null, "The simulator has no APNs token; the server cannot wake it.");
        if (profile is null) return new ApnsDecision(true, "production", "An App Store or TestFlight build.");
        return ApsEnvironment(profile) is { } environment
            ? new ApnsDecision(true, environment, $"Signed with push ({environment}).")
            : new ApnsDecision(false, null,
                "This build is not signed for push (sideloaded): the server cannot wake it. Folders sync when iOS gives the app background time and when you open it.");
    }

    /// <summary>The device token as hex, as APNs and the server want it.</summary>
    public static string Hex(ReadOnlySpan<byte> token) => Convert.ToHexStringLower(token);
}

/// <summary>A folder's local reminder notification to (re)schedule (<c>UNTimeIntervalNotificationTrigger</c>).</summary>
public sealed record IosReminder(int FolderId, TimeSpan Delay, string Title, string Body)
{
    public string Identifier => ReminderId(FolderId);
    public static string ReminderId(int folderId) => string.Create(CultureInfo.InvariantCulture, $"reminder-{folderId}");
}

/// <summary>What the background side keeps between launches (Library/Application Support/async/ios-background.json).</summary>
public sealed class IosBackgroundState
{
    /// <summary>The BGTask requests last submitted (kind → <see cref="IosTaskRequest.Key"/>).</summary>
    public Dictionary<IosTaskKind, string> Applied { get; set; } = [];
    /// <summary>When each request was submitted and its earliest begin (for the folder view and the tests).</summary>
    public Dictionary<IosTaskKind, DateTimeOffset> EarliestBegin { get; set; } = [];
    /// <summary>The folders scheduled (id → <see cref="ScheduledFolder.Key"/>): a new one gets its reminder.</summary>
    public Dictionary<int, string> Scheduled { get; set; } = [];
    /// <summary>Each folder's last successful run here (due folders, reminders).</summary>
    public Dictionary<int, DateTimeOffset> LastSuccess { get; set; } = [];
    /// <summary>Folders whose last run iOS cut off: they have more to send and ask for the next slot soon.</summary>
    public HashSet<int> Interrupted { get; set; } = [];
    /// <summary>The person turned "Wake ASync when this iPhone moves" on.</summary>
    public bool WakeOnMove { get; set; }
    public DateTimeOffset? LastMove { get; set; }
    public int ReminderDays { get; set; } = 3;
    /// <summary>The last background task that ran: kind, when, how it ended.</summary>
    public string? LastTask { get; set; }
    public string? ApnsToken { get; set; }
    public string? ApnsEnvironment { get; set; }
    /// <summary>The server took the current token.</summary>
    public bool ApnsRegistered { get; set; }
    public string? ApnsProblem { get; set; }
}

/// <summary>
/// The answer iOS waits for at the end of a wake-up. It ends an app that gives none in time, and a run may take long to stop (a photo being
/// read, a request to a slow server). So the answer is given in time even when the work goes on; it continues when iOS lets the app run again.
/// </summary>
public static class IosDeadline
{
    /// <summary>What <paramref name="work"/> returns, or <paramref name="otherwise"/> when it is not done <paramref name="grace"/> after <paramref name="ended"/>.</summary>
    public static async Task<T> WithinAsync<T>(Task<T> work, CancellationToken ended, TimeSpan grace, T otherwise, Action? late = null)
    {
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ended.Register(() => over.TrySetResult()))
            await Task.WhenAny(work, over.Task);
        if (!work.IsCompleted && grace > TimeSpan.Zero) await Task.WhenAny(work, Task.Delay(grace, CancellationToken.None));
        if (work.IsCompleted) return await work;
        late?.Invoke();
        return otherwise;
    }
}

/// <summary>
/// The state file, read once and written on every change (under one lock). A file that is there but cannot be read (iOS started the app before
/// the first unlock) is read again the next time, and never written over: the push token and the settings are in it.
/// </summary>
public sealed class IosBackgroundStore(string path)
{
    private readonly Lock _gate = new();
    private IosBackgroundState? _current;

    public string Path { get; } = path;

    public IosBackgroundState Load()
    {
        lock (_gate)
        {
            if (_current is not null) return _current;
            try { _current = File.Exists(Path) ? JsonSerializer.Deserialize<IosBackgroundState>(File.ReadAllText(Path)) : null; }
            catch (JsonException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new IosBackgroundState(); }
            return _current ??= new IosBackgroundState();
        }
    }

    public T Update<T>(Func<IosBackgroundState, T> change)
    {
        lock (_gate)
        {
            var state = Load();
            var result = change(state);
            if (_current is null) return result; // not readable yet
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, Path, overwrite: true);
            return result;
        }
    }
}

/// <summary>BGTaskScheduler (the iOS head: <c>BgTaskScheduler</c>; the tests: a fake).</summary>
public interface IIosTaskScheduler
{
    /// <summary>Submits (replaces) the request, not to begin before <paramref name="earliestBegin"/>; the error, or null.</summary>
    string? Submit(IosTaskRequest request, DateTimeOffset earliestBegin);
    void Cancel(IosTaskKind kind);
    void CancelAll();
}

/// <summary>UNUserNotificationCenter's pending requests (the iOS head; the tests: a fake).</summary>
public interface IIosReminderScheduler
{
    /// <summary>Adds or replaces the request with this identifier.</summary>
    void Schedule(IosReminder reminder);
    void Cancel(string identifier);
}

/// <summary>
/// The iPhone's background side, behind the iOS calls: keeps the BGTask requests and the reminders in line with the folder
/// list, runs a background task's folders (and stops them cleanly when iOS ends it), and handles silent pushes.
/// Nothing is applied before the folder list was fetched once (a starting agent's empty list would cancel everything).
/// </summary>
public sealed class IosBackgroundCoordinator(IIosTaskScheduler tasks, IIosReminderScheduler reminders, IosBackgroundStore store, TimeProvider clock,
    Action<string> log, Action<string>? warn = null)
{
    private readonly Action<string> _warn = warn ?? log;
    private readonly Lock _gate = new();
    private IReadOnlyList<DeviceFolderDto> _folders = [];
    private bool _loaded;

    public IosBackgroundStore Store => store;

    /// <summary>The folders the agent has now (the last list given to <see cref="FoldersChanged"/>).</summary>
    public IReadOnlyList<DeviceFolderDto> Folders => _folders;

    /// <summary>The requests the current folder list asks for.</summary>
    public IReadOnlyList<IosTaskRequest> Requests => IosBackgroundPlan.Requests(BackgroundPlanner.Plan(_folders), store.Load().Interrupted);

    /// <summary>
    /// The folder list changed. <paramref name="loaded"/> false: not fetched yet (nothing happens); <paramref name="signedOut"/>:
    /// every request and reminder goes. <paramref name="pending"/>: BGTaskScheduler's pending requests, when known.
    /// </summary>
    public void FoldersChanged(IReadOnlyList<DeviceFolderDto> folders, bool loaded, bool signedOut, IReadOnlySet<IosTaskKind>? pending = null)
    {
        lock (_gate)
        {
            if (signedOut)
            {
                _folders = [];
                _loaded = false;
                CancelEverything();
                return;
            }
            if (!loaded) return;
            _folders = folders;
            _loaded = true;
            Apply(pending, ran: null);
            EnsureReminders();
        }
    }

    private void Apply(IReadOnlySet<IosTaskKind>? pending, IosTaskKind? ran)
    {
        var state = store.Load();
        var requests = IosBackgroundPlan.Requests(BackgroundPlanner.Plan(_folders), state.Interrupted);
        var changes = IosBackgroundPlan.Diff(new Dictionary<IosTaskKind, string>(state.Applied), pending, requests, ran);
        if (changes.IsEmpty) return;
        var now = clock.GetUtcNow();
        var submitted = new List<(IosTaskRequest Request, DateTimeOffset At)>();
        foreach (var request in changes.Submit)
        {
            var at = now + TimeSpan.FromMinutes(request.DelayMinutes);
            if (tasks.Submit(request, at) is { } error) _warn($"Background: cannot schedule the {request.Kind} task: {error}");
            else
            {
                submitted.Add((request, at));
                log($"Background: {request.Kind} task not before {TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone):HH:mm} ({request.DelayMinutes} min){(request.RequiresExternalPower ? ", on external power" : "")}.");
            }
        }
        foreach (var kind in changes.Cancel)
        {
            tasks.Cancel(kind);
            log($"Background: the {kind} task is no longer needed.");
        }
        store.Update(s =>
        {
            foreach (var (request, at) in submitted)
            {
                s.Applied[request.Kind] = request.Key;
                s.EarliestBegin[request.Kind] = at;
            }
            foreach (var kind in changes.Cancel)
            {
                s.Applied.Remove(kind);
                s.EarliestBegin.Remove(kind);
            }
            return 0;
        });
    }

    private void CancelEverything()
    {
        var state = store.Load();
        if (state.Applied.Count == 0 && state.Scheduled.Count == 0) return;
        tasks.CancelAll();
        foreach (var id in state.Scheduled.Keys) reminders.Cancel(IosReminder.ReminderId(id));
        store.Update(s =>
        {
            s.Applied.Clear();
            s.EarliestBegin.Clear();
            s.Scheduled.Clear();
            s.LastSuccess.Clear();
            s.Interrupted.Clear();
            s.ApnsRegistered = false;
            return 0;
        });
        log("Background: signed out, every background task and reminder cancelled.");
    }

    /// <summary>The next task of this kind, asked for as soon as one began: a run that iOS cuts off, or the app with it, must not be the last.</summary>
    private void AskForNext(IosTaskKind kind)
    {
        lock (_gate)
        {
            if (_loaded) Apply(null, ran: kind);
            // The folder list did not come (no network): the same slot again.
            else if (store.Load().Applied.TryGetValue(kind, out var key) && IosTaskRequest.FromKey(kind, key) is { } request)
                if (tasks.Submit(request, clock.GetUtcNow() + TimeSpan.FromMinutes(request.DelayMinutes)) is { } error)
                    _warn($"Background: cannot schedule the {kind} task: {error}");
        }
    }

    /// <summary>New folders get their reminder (from their last success here, or from now); folders gone lose theirs.</summary>
    private void EnsureReminders()
    {
        var plan = BackgroundPlanner.Plan(_folders);
        var state = store.Load();
        var added = plan.Where(p => !state.Scheduled.ContainsKey(p.FolderId)).ToList();
        var removed = state.Scheduled.Keys.Where(id => plan.All(p => p.FolderId != id)).ToList();
        if (added.Count == 0 && removed.Count == 0) return;
        foreach (var id in removed) reminders.Cancel(IosReminder.ReminderId(id));
        foreach (var p in added)
            if (_folders.FirstOrDefault(f => f.FolderId == p.FolderId) is { } folder)
                ScheduleReminder(folder, state.LastSuccess.TryGetValue(p.FolderId, out var last) ? last : null, state.ReminderDays);
        store.Update(s =>
        {
            s.Scheduled = plan.ToDictionary(p => p.FolderId, p => p.Key);
            foreach (var id in removed)
            {
                s.LastSuccess.Remove(id);
                s.Interrupted.Remove(id);
            }
            return 0;
        });
    }

    private void ScheduleReminder(DeviceFolderDto folder, DateTimeOffset? lastSuccess, int days)
    {
        var id = IosReminder.ReminderId(folder.FolderId);
        if (BackgroundPlanner.ReminderDelay(lastSuccess, clock.GetUtcNow(), days) is not { } delay)
        {
            reminders.Cancel(id);
            return;
        }
        var (title, body) = BackgroundPlanner.ReminderText(folder.Name, folder.Mode, days, BackgroundPlanner.IosReminderHint);
        // A trigger needs a positive interval: one already due fires in a second.
        reminders.Schedule(new IosReminder(folder.FolderId, delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, title, body));
    }

    /// <summary>A run ended (any trigger): a success moves the folder's reminder on and counts for the next due check.</summary>
    public void FolderRan(FolderRunResult result)
    {
        if (!result.Ok || result.Skipped) return;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var finished = store.Update(s =>
            {
                s.LastSuccess[result.FolderId] = now;
                return s.Interrupted.Remove(result.FolderId);
            });
            if (finished && _loaded) Apply(null, ran: null);
            if (_folders.FirstOrDefault(f => f.FolderId == result.FolderId) is { } folder && !folder.Paused)
                ScheduleReminder(folder, now, store.Load().ReminderDays);
        }
    }

    /// <summary>iOS cut these folders' runs off: the next slot is asked for soon instead of after their interval.</summary>
    public void Interrupted(IReadOnlyCollection<int> folderIds)
    {
        if (folderIds.Count == 0) return;
        lock (_gate)
        {
            if (store.Load().Interrupted.IsSupersetOf(folderIds)) return;
            store.Update(s =>
            {
                s.Interrupted.UnionWith(folderIds);
                return 0;
            });
            if (_loaded) Apply(null, ran: null);
        }
    }

    /// <summary>The shortest time between two runs because the phone moved (a train ride tells it every few minutes).</summary>
    public static readonly TimeSpan MoveEvery = TimeSpan.FromMinutes(10);

    /// <summary>The phone moved: whether to run the folders that are due for it.</summary>
    public bool TakeMove()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (store.Load() is not { WakeOnMove: true } state || now - state.LastMove < MoveEvery) return false;
            store.Update(s => s.LastMove = now);
            return true;
        }
    }

    /// <summary>Days without a successful run before the reminder (0 = never): every folder's reminder starts again from now.</summary>
    public int ReminderDays
    {
        get => store.Load().ReminderDays;
        set
        {
            lock (_gate)
            {
                store.Update(s => s.ReminderDays = Math.Max(0, value));
                foreach (var p in BackgroundPlanner.Plan(_folders))
                    if (_folders.FirstOrDefault(f => f.FolderId == p.FolderId) is { } folder) ScheduleReminder(folder, null, value);
            }
        }
    }

    /// <summary>Every folder's reminder again from its last success (after iOS allowed notifications: before, it drops them).</summary>
    public void RefreshReminders()
    {
        lock (_gate)
        {
            var state = store.Load();
            foreach (var p in BackgroundPlanner.Plan(_folders))
                if (_folders.FirstOrDefault(f => f.FolderId == p.FolderId) is { } folder)
                    ScheduleReminder(folder, state.LastSuccess.TryGetValue(p.FolderId, out var last) ? last : null, state.ReminderDays);
        }
    }

    /// <summary>The folders a task of this kind runs now (<see cref="IosBackgroundPlan.FoldersFor"/>).</summary>
    public IReadOnlyList<int> FoldersFor(IosTaskKind kind, bool? charging = null) =>
        IosBackgroundPlan.FoldersFor(kind, BackgroundPlanner.Plan(_folders), store.Load().LastSuccess, clock.GetUtcNow(), charging, store.Load().Interrupted);

    /// <summary>
    /// A background task: runs its folders (automatic runs: their conditions apply), stops them cleanly when iOS ends the task
    /// (<paramref name="expired"/>: <paramref name="cancelRuns"/>, the runs end <i>Deferred</i>, not failures), submits the next
    /// task of this kind afresh, and returns what <c>setTaskCompleted(success:)</c> reports. The folder list must have been
    /// loaded (<paramref name="waitForFolders"/> waits for the agent that iOS just started).
    /// </summary>
    /// <param name="report">Gets what the task did in a line, for the server's log.</param>
    /// <param name="occasion">Not iOS's task but another moment to do the same (the phone moved), in words.</param>
    public async Task<bool> RunTaskAsync(IosTaskKind kind, Func<int, CancellationToken, Task<FolderRunResult>> run, Func<int> cancelRuns,
        Func<CancellationToken, Task<bool>> waitForFolders, bool? charging, CancellationToken expired, Action<string>? report = null, string? occasion = null)
    {
        IReadOnlyList<FolderRunResult> results = [];
        var stopped = false;
        var arrived = false;
        var began = clock.GetUtcNow();
        using (expired.Register(() =>
               {
                   stopped = true;
                   var n = cancelRuns();
                   log($"Background: iOS ended the {kind} task; {n} run(s) stopped, they continue next time.");
               }))
        {
            try
            {
                arrived = await waitForFolders(expired);
                if (occasion is null) AskForNext(kind);
                if (arrived)
                {
                    var ids = FoldersFor(kind, charging);
                    log($"Background: {kind} task runs {ids.Count} folder(s).");
                    results = await Task.WhenAll(ids.Select(id => run(id, expired)));
                }
                else _warn($"Background: {kind} task: the folder list did not arrive in time.");
            }
            catch (OperationCanceledException) when (expired.IsCancellationRequested) { }
        }
        var ok = IosBackgroundPlan.Succeeded(results, stopped || expired.IsCancellationRequested);
        var summary = results.Count == 0 ? "nothing due" : string.Join("; ", results.Select(r => $"{r.Name}: {r.Message}"));
        var outcome = ok ? "done" : stopped ? "ended by iOS" : "not done";
        store.Update(s => s.LastTask = $"{kind} at {clock.GetUtcNow():yyyy-MM-dd HH:mm:ss}Z: {outcome} ({summary})");
        report?.Invoke($"{occasion ?? $"iOS gave the app a background slot ({kind})"}: {outcome} after {IosWords.Time(clock.GetUtcNow() - began)}"
            + $" ({(arrived ? IosWords.Runs(results) : "the folder list did not arrive in time")})");
        Interrupted([.. results.Where(IosBackgroundPlan.IsStopped).Select(r => r.FolderId)]);
        return ok;
    }

    /// <summary>
    /// A silent push: runs <see cref="BackgroundPlanner.FoldersToWake"/> (a Sync now only its folder, <paramref name="sync"/>) within <see cref="IosWake.Budget"/>, then stops what still
    /// runs (it continues at the next run) and answers the fetch completion.
    /// </summary>
    /// <param name="report">Gets what the wake-up did in a line, for the server's log.</param>
    public async Task<IosWake.FetchResult> WakeAsync(string reason, Func<int, CancellationToken, Task<FolderRunResult>> run, Func<int> cancelRuns,
        Func<CancellationToken, Task<bool>> waitForFolders, TimeSpan? budget = null, Action<string>? report = null,
        SyncNowWake? sync = null)
    {
        var began = clock.GetUtcNow();
        using var limit = new CancellationTokenSource(budget ?? IosWake.Budget);
        using var stop = limit.Token.Register(() => cancelRuns());
        try
        {
            if (!await waitForFolders(limit.Token))
            {
                report?.Invoke($"Woken by the server ({reason}): the folder list did not arrive in time, so nothing ran");
                return IosWake.FetchResult.NoData;
            }
            // "Due" is a background slot the server asked for: what a refresh task would run.
            var ids = reason == PushWake.Due ? FoldersFor(IosTaskKind.Refresh)
                : BackgroundPlanner.FoldersToWake(sync is null ? _folders : _folders.Where(f => f.FolderId == sync.FolderId), reason);
            log($"Woken by the server ({reason}): {ids.Count} folder(s).");
            var results = await Task.WhenAll(ids.Select(id => run(id, limit.Token)));
            Interrupted([.. results.Where(IosBackgroundPlan.IsStopped).Select(r => r.FolderId)]);
            report?.Invoke($"Woken by the server ({reason}): "
                + (results.Length == 0 ? "no folder to run" : $"{IosWords.Runs(results)}, after {IosWords.Time(clock.GetUtcNow() - began)}"));
            return IosWake.Result(results);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            report?.Invoke($"Woken by the server ({reason}): iOS's time ran out; the runs continue next time");
            return IosWake.FetchResult.NoData;
        }
    }
}

/// <summary>
/// UIApplication's background time (<c>beginBackgroundTask</c>) around runs, whoever started them: a run that began while the
/// app was open goes on for the time iOS grants after the app leaves the screen (about 30 s, sometimes minutes) instead of
/// being frozen at once. When iOS says the time is up, the runs are stopped cleanly (transfers resume at the next run, "Large
/// files") and the assertion ends, as iOS requires.
/// iOS kills an app that has not ended it a few seconds after that, and calls the handler on the main thread. So the stopping
/// happens on another thread, and the assertion ends after <paramref name="stopLimit"/> (1 s) even when that is not done yet.
/// During a background task (<see cref="Slot"/>) none of this applies: the task has minutes of its own, and iOS says when they end. The
/// background time ends earlier (5 minutes at most), and stopping the runs then gave the rest of the task away.
/// </summary>
/// <param name="keptAlive">iOS lets the app go on for another reason (<see cref="IosContinuedSync"/>): the runs are not stopped.</param>
public sealed class RunKeeper(IBackgroundAssertion system, Func<bool> anyActive, Func<int> cancelRuns, Action<string> log, TimeSpan? stopLimit = null,
    Func<bool>? keptAlive = null, Action<string>? warn = null)
{
    private readonly Action<string> _warn = warn ?? log;
    private readonly Lock _gate = new();
    private object? _handle;
    private int _slots;

    /// <summary>iOS runs a background task of the app until this is disposed (before iOS is told that the task is done).</summary>
    public IDisposable Slot()
    {
        lock (_gate) _slots++;
        return new SlotEnd(this);
    }

    private sealed class SlotEnd(RunKeeper keeper) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (keeper._gate) keeper._slots--;
            keeper.Update(); // runs that go on have the usual background time from here
        }
    }

    public bool Holding
    {
        get { lock (_gate) return _handle is not null; }
    }

    /// <summary>A folder started or stopped running: begin or end the assertion.</summary>
    public void Update()
    {
        lock (_gate)
        {
            var active = anyActive();
            if (active && _handle is null && _slots == 0) _handle = system.Begin("async-runs", Expired);
            else if (!active && _handle is { } handle)
            {
                _handle = null;
                system.End(handle);
            }
        }
    }

    private void Expired()
    {
        // Taken before the stopping: runs that end meanwhile call Update, which must not end it a second time.
        object? handle;
        bool inSlot;
        lock (_gate) (handle, _handle, inSlot) = (_handle, null, _slots > 0);
        if (inSlot || keptAlive?.Invoke() == true)
        {
            if (handle is not null) system.End(handle);
            return;
        }
        try
        {
            var stopping = Task.Run(() =>
            {
                try { log($"Background time is up: {cancelRuns()} run(s) stopped, they continue at the next run."); }
                catch (Exception e) { _warn($"Background time is up; stopping the runs failed: {e.Message}"); }
            });
            if (!stopping.Wait(stopLimit ?? TimeSpan.FromSeconds(1))) _warn("Background time is up: the runs are still stopping.");
        }
        finally
        {
            if (handle is not null) system.End(handle);
        }
    }
}

/// <summary>
/// Whether the end of some background time (a task's, a silent push's, the uploads' wake-up, the continued sync's) may stop the runs:
/// not while the app is on the screen. iOS lets it go on then, whatever ended, and the person is looking at the sync.
/// </summary>
public static class IosStop
{
    public static int Runs(bool appOpen, string why, Func<string, int> stop, Action<string> log)
    {
        if (!appOpen) return stop(why);
        log($"Background: {why}; the app is open, so the runs go on.");
        return 0;
    }
}

/// <summary>iOS 26's <c>BGContinuedProcessingTask</c>, as thin as it can be (the iOS head; the tests: a fake).</summary>
public interface IIosContinuedTask
{
    /// <summary>
    /// Asks iOS to let the work the person just started go on after the app is left. False: this iOS has no such task or refuses it.
    /// <paramref name="started"/> comes when iOS started it, <paramref name="expired"/> when the person or iOS ends it.
    /// </summary>
    bool Submit(string title, string subtitle, Action started, Action expired);

    /// <param name="millionths">How far it is, of 1,000,000: iOS may end a task that does not get on, and a thousandth of a first backup
    /// takes minutes.</param>
    void Report(int millionths, string subtitle);

    void Complete(bool success);
}

/// <summary>
/// A sync the person started goes on after they leave the app, with its progress in iOS's own display, where it can be stopped (iOS 26).
/// iOS allows this only for something a person asked for, so automatic runs never use it. Without it, or once iOS ends it, everything is
/// as before: about 30 seconds, then the runs stop cleanly and continue later.
/// </summary>
/// <param name="stopRuns">Ends the runs cleanly; called when iOS or the person ends the task. Leaves them alone while the app is on the
/// screen (<see cref="IosStop"/>): the task is only about the time after leaving it.</param>
public sealed class IosContinuedSync(IIosContinuedTask task, Func<bool> anyActive, Func<IReadOnlyList<(string Folder, ProgressSnapshot? Progress)>> running,
    Func<int> stopRuns, Action<string> log, TimeSpan? tick = null, Action<string>? warn = null)
{
    private readonly Action<string> _warn = warn ?? log;
    private readonly Lock _gate = new();
    private readonly TimeSpan _tick = tick ?? TimeSpan.FromSeconds(1);
    private bool _submitted, _active;
    private int _reached;

    /// <summary>iOS keeps the app running for the sync now.</summary>
    public bool Active
    {
        get { lock (_gate) return _active; }
    }

    /// <summary>The person started a sync (the app is on the screen). One task covers whatever runs until everything is done.</summary>
    public void Requested()
    {
        lock (_gate)
        {
            if (_submitted) return;
            _submitted = true;
            _reached = 0;
        }
        var ok = false;
        try { ok = task.Submit("Syncing with ASync", "Starting", Started, Expired); }
        catch (Exception e) { _warn($"Going on in the background: {e.Message}"); }
        if (!ok) lock (_gate) _submitted = false;
    }

    private void Started()
    {
        lock (_gate) _active = true;
        _ = Task.Run(FollowAsync);
    }

    private async Task FollowAsync()
    {
        // A run ends and the next one of the same request begins: over only when nothing ran for two looks.
        IReadOnlyList<(string Folder, ProgressSnapshot? Progress)> before = [];
        for (var idle = 0; idle < 2;)
        {
            await Task.Delay(_tick);
            if (!Active) return; // expired
            idle = anyActive() ? 0 : idle + 1;
            if (idle > 0) continue;
            var now = running();
            var (millionths, subtitle) = Describe(now);
            // More to do may turn up, and the display never goes back. Work without a number (reading the snapshots, the storage's list)
            // moves it a little: only when something was done.
            var worked = !now.SequenceEqual(before);
            before = now;
            _reached = millionths > _reached ? millionths : worked ? Math.Min(990_000, _reached + 100) : _reached;
            try { task.Report(_reached, subtitle); }
            catch (Exception e) { _warn($"Going on in the background: {e.Message}"); }
        }
        if (End()) task.Complete(true);
    }

    private void Expired()
    {
        if (!End()) return;
        try { log($"iOS ended the sync that went on in the background; {stopRuns()} run(s) stopped, they continue later."); }
        catch (Exception e) { _warn($"Stopping the runs failed: {e.Message}"); }
        task.Complete(false);
    }

    private bool End()
    {
        lock (_gate)
        {
            var was = _submitted;
            _submitted = _active = false;
            return was;
        }
    }

    /// <summary>How far all running folders are (of 1,000,000, by bytes, else by files; at most 990,000 until they are through), and in words.</summary>
    public static (int Millionths, string Subtitle) Describe(IReadOnlyList<(string Folder, ProgressSnapshot? Progress)> running)
    {
        if (running.Count == 0) return (0, "Finishing");
        double sum = 0;
        foreach (var (_, p) in running)
            sum += p switch
            {
                { TotalBytes: > 0 and var total } => Math.Min(1, p.Bytes / (double)total),
                { TotalFiles: > 0 and var files } => Math.Min(1, p.Files / (double)files),
                _ => 0,
            };
        var (folder, first) = running[0];
        var count = first is { TotalFiles: > 0 } f ? $": {f.Files:N0} of {f.TotalFiles:N0} files" : first?.Step is { } step ? $": {step}" : "";
        return ((int)Math.Min(990_000, sum / running.Count * 1_000_000), $"{folder}{count}{(running.Count > 1 ? $", and {running.Count - 1} more" : "")}");
    }
}

/// <summary><c>UIApplication.beginBackgroundTask</c>/<c>endBackgroundTask</c> (the iOS head; the tests: a fake).</summary>
public interface IBackgroundAssertion
{
    /// <summary>Begins; null when iOS refused (no background time left).</summary>
    object? Begin(string name, Action expired);
    void End(object handle);
}
