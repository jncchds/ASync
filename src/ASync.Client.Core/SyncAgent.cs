using System.Globalization;
using System.Collections.Concurrent;
using ASync.Client.Core.Media;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Storage;
using ASync.Engine.Local;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ASync.Client.Core;

/// <summary>
/// One run's outcome. <paramref name="Deferred"/>: it did not run and is no failure to retry soon: the folder's run
/// conditions do not hold (a Wi-Fi-only folder on mobile data), or the run was stopped (cancelled, or the system ended the
/// background work); the next scheduled run picks it up. <paramref name="Unsettled"/>: files left for the next run because
/// they changed moments ago (<see cref="Sync.SyncOptions.SettleTime"/>). <paramref name="Conditions"/>: it is deferred because of the
/// folder's run conditions (never began, or stopped by one), and goes on once they hold.
/// </summary>
public sealed record FolderRunResult(int FolderId, string Name, bool Ok, string Message, bool Skipped = false, int Conflicts = 0,
    bool Deferred = false, int Unsettled = 0, MediaCountsDto? Media = null, CollectionCountsDto? Collections = null,
    DateTimeOffset? SettlesAt = null, bool Conditions = false)
{
    /// <summary>
    /// How the local side was scanned ("full scan (why)", "N changed paths"; task 26), for the log line. Null: no scan (skipped,
    /// failed before it, a photo library).
    /// </summary>
    public string? Scan { get; init; }

    /// <summary>
    /// The run went through with the local changes it was given (task 26): the paths it could not finish, which count as changed
    /// for the next run. Null: it did not get through (skipped, stopped, failed): everything it was given counts again.
    /// </summary>
    public IReadOnlyCollection<string>? Retry { get; init; }

    /// <summary>The next run must scan in full (a backup with unreadable files: they are not in its change set any more).</summary>
    public string? NextFull { get; init; }

    /// <summary>A backup run: the snapshot it ended with (new, or the unchanged newest one).</summary>
    public string? Snapshot { get; init; }

    /// <summary>How the storage was read ("full listing (why)", "N remote changes"; task 26), for the log line.</summary>
    public string? RemoteScan { get; init; }

    /// <summary>Files the system still uploads or downloads (<see cref="ISystemUploads"/>): the run is fine, but not everything is on both sides.</summary>
    public int Pending { get; init; }

    /// <summary>Everything of the folder is on both sides: nothing pending, postponed, unsettled, unread or failed.</summary>
    public bool Complete { get; init; }
}

/// <summary>
/// How a worker's run holds back files that are still changing (task 26): the settle time and its cap, and the per-path
/// "first seen changing" times it keeps across runs (see <see cref="Sync.SyncOptions.SettleCap"/>).
/// </summary>
public sealed record SettleRules(TimeSpan SettleTime, TimeSpan? Cap, IDictionary<string, DateTimeOffset>? FirstSeen, DateTimeOffset? ChangedSince);

/// <summary>The agent's link to the server, for status displays.</summary>
public enum AgentConnection { Connecting, Connected, Reconnecting, Offline, Revoked }

public enum WorkerActivity { Idle, Syncing, BackingUp, Maintenance }

/// <summary>One folder as the running agent sees it (see <see cref="SyncAgent.Folders"/>).</summary>
/// <param name="Waiting">Why automatic runs wait now (the run conditions), or null.</param>
/// <param name="ChangesWaitingUntil">Local changes wait for the folder's quiet period (task 26): when they will run; null when none wait.</param>
public sealed record FolderState(DeviceFolderDto Folder, WorkerActivity Activity, ProgressSnapshot? Progress, FolderRunResult? LastResult,
    DateTimeOffset? LastRunAt, DateTimeOffset? NextRunAt, string? Waiting = null, DateTimeOffset? ChangesWaitingUntil = null);

/// <summary>Who or what stops a run (<see cref="SyncAgent.CancelRuns"/>).</summary>
public enum StopCause
{
    Person,
    /// <summary>The phone's system: background time is over.</summary>
    System,
    /// <summary>The phone's system, because the network went away (mobile data may follow).</summary>
    Network,
}

/// <summary>
/// Syncs every folder of this device, and keeps doing so. Each folder runs when its interval is due, when files in
/// it change (TwoWay and Mirror Upload, debounced), and when the server says another device changed it (TwoWay and
/// Mirror Download). The folder list follows the server: a <c>config.changed</c> event reloads it. One run per folder
/// at a time; different folders run in parallel.
/// </summary>
public sealed class SyncAgent : IAsyncDisposable
{
    private readonly AsyncApiClient _api;
    private readonly IClientStore _store;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<int, FolderWorker> _workers = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private DeviceRevokedException? _revoked;
    private HubConnection? _hub;
    private volatile bool _hubReconnecting;
    private volatile AgentConnection _connection = AgentConnection.Connecting;
    private volatile string? _problem;
    private volatile bool _loaded;

    /// <summary>
    /// How long opening the live connection, and fetching the folder list, may take before they count as failed and are tried
    /// again: a connection that went dead without a word (a phone's network changed, or the system froze the app) has no end.
    /// </summary>
    internal TimeSpan ConnectLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The live-updates connection to the server (and whether the device was revoked).</summary>
    public AgentConnection Connection => _connection;

    /// <summary>The last connection problem, or the revocation message.</summary>
    public string? ConnectionProblem => _problem;

    /// <summary>Raised when <see cref="Connection"/> or the folder list changes. Handlers must be quick and not throw.</summary>
    public event Action? StatusChanged;

    /// <summary>Raised with a folder id when its activity or last result changes. Handlers must be quick and not throw.</summary>
    public event Action<int>? FolderStatusChanged;

    private void SetConnection(AgentConnection connection, string? problem = null)
    {
        if (_connection == AgentConnection.Revoked) return;
        _connection = connection;
        _problem = problem;
        Raise(StatusChanged);
    }

    private void Raise(Action? handler)
    {
        try { handler?.Invoke(); }
        catch (Exception e) { _logger.LogDebug("A status listener failed: {Message}", e.Message); }
    }

    private void RaiseFolder(int folderId)
    {
        try { FolderStatusChanged?.Invoke(folderId); }
        catch (Exception e) { _logger.LogDebug("A status listener failed: {Message}", e.Message); }
    }

    /// <summary>The folders of the running agent (<see cref="RunAsync"/>), by id.</summary>
    public IReadOnlyList<FolderState> Folders =>
        [.. _workers.Values.Select(w => w.State()).OrderBy(f => f.Folder.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// Asks the running agent to run a folder now (as a trigger does) and returns the result of that run: a run that
    /// starts after the request, so it sees changes made before it. Throws <see cref="KeyNotFoundException"/> when the
    /// folder has no worker, and <see cref="OperationCanceledException"/> when its worker stopped (replaced after a
    /// settings change, or the agent stopping) before the run finished.
    /// </summary>
    /// <param name="automatic">A run the device starts by itself (background work, a wake-up): it waits for the folder's
    /// run conditions, and answers with a <see cref="FolderRunResult.Deferred"/> result when they do not hold. People's
    /// "Sync now" is not automatic and ignores those <paramref name="ignore"/> names.</param>
    /// <param name="reason">What asked for it, for the server's log ("push test", "background refresh" …).</param>
    /// <param name="ignore">A person's run (not <paramref name="automatic"/>): the run conditions it ignores; null ignores them
    /// all. One that is not ignored and does not hold defers the run, as an automatic one is (the folder runs once it holds).</param>
    public Task<FolderRunResult> RequestRunAsync(int folderId, bool allowMassDeletion = false, CancellationToken ct = default, bool automatic = false,
        string? reason = null, RunConditionsDto? ignore = null)
    {
        if (!_workers.TryGetValue(folderId, out var worker)) throw new KeyNotFoundException($"Folder {folderId} is not assigned to this device.");
        ct.ThrowIfCancellationRequested(); // the time of whoever asks is over: that is no reason to go on
        Resume();
        return worker.Request(allowMassDeletion, automatic, reason, automatic ? null : ignore ?? RunConditionsDto.All).WaitAsync(ct);
    }

    /// <summary>Starts an automatic run of one folder (its run conditions apply); false when there is no such folder.</summary>
    public bool Trigger(int folderId, string reason)
    {
        if (!_workers.TryGetValue(folderId, out var worker)) return false;
        worker.Trigger(reason);
        return true;
    }

    /// <summary>
    /// The server said a folder's content changed on another device (<c>folder.changed</c>), for any folder of this device,
    /// Backup ones included; or the connection came back (folder id 0: anything may have changed). Handlers must be quick.
    /// </summary>
    public event Action<int>? RemoteChanged;

    /// <summary>Starts an automatic run of every folder (a phone's app when it is opened), as a trigger does.</summary>
    public void TriggerAll(string reason)
    {
        foreach (var worker in _workers.Values) worker.Trigger(reason);
    }

    /// <summary>
    /// Stops the running run of one folder, or of all: it ends as <see cref="FolderRunResult.Deferred"/> ("stopped"), what
    /// was transferred stays (interrupted transfers continue next time), and the folder runs again when it is next due.
    /// Returns how many runs were stopped.
    /// </summary>
    /// <param name="cause">When not a person stops it, what is left of a person's Sync now still ignores the conditions they chose
    /// (<see cref="IgnoreKept"/>).</param>
    /// <param name="why">What stopped it, for the run's message ("iOS ended the background time"); null: a person or the system, from the cause.</param>
    public int CancelRuns(int? folderId = null, StopCause cause = StopCause.Person, string? why = null)
    {
        if (cause == StopCause.Person) SystemUploads?.Cancel(folderId); // what a person stops does not go on in the background
        if (cause == StopCause.System && folderId is null && RestAfterSystemStop) _resting = true; // before the runs end: what waits must not start then
        return _workers.Values.Where(w => folderId is null || w.Folder.FolderId == folderId).Count(w => w.CancelRun(cause, why));
    }

    /// <summary>
    /// After the system stopped the runs (<see cref="StopCause.System"/>, all folders), triggers start none until <see cref="Resume"/>: the app
    /// has no time left (iOS), and a run that starts then is frozen half way or costs the app its life. What was asked for meanwhile runs
    /// afterwards. A run somebody waits for (<see cref="RequestRunAsync"/>) starts and ends the rest: the system gave the app time again.
    /// </summary>
    public bool RestAfterSystemStop { get; init; }
    private volatile bool _resting;

    /// <summary>The app has time again (opened, woken, a background slot): what was triggered since the stop runs.</summary>
    public void Resume()
    {
        if (!_resting) return;
        _resting = false;
        foreach (var worker in _workers.Values) worker.Resume();
    }

    /// <summary>
    /// A person's Sync now that does not get through (stopped by the system or a lost condition, waiting for one it keeps, failed,
    /// or the folder was busy) goes on with the same ignored conditions, for this long after they asked.
    /// </summary>
    public static readonly TimeSpan IgnoreKept = TimeSpan.FromHours(12);

    /// <summary>The folder list was fetched at least once (an empty <see cref="Folders"/> then means "no folders").</summary>
    public bool FoldersLoaded => _loaded;

    /// <summary>Whether a folder is running (syncing, backing up or doing maintenance) now.</summary>
    public bool AnyActive => _workers.Values.Any(w => w.Busy);

    /// <summary>Set once the server refused this device's sign-in; <see cref="RunAsync"/> then stops with it.</summary>
    public DeviceRevokedException? Revoked => _revoked;

    private void Observe(Exception e)
    {
        if (e is not DeviceRevokedException revoked || Interlocked.CompareExchange(ref _revoked, revoked, null) is not null) return;
        _logger.LogError("{Message}", revoked.Message);
        _problem = revoked.Message;
        _connection = AgentConnection.Revoked;
        Raise(StatusChanged);
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    public SyncAgent(AsyncApiClient api, IClientStore store, ILogger logger)
    {
        _api = api;
        _store = store;
        _logger = logger;
    }

    public bool AllowMassDeletion { get; init; }

    /// <summary>
    /// Opens a folder's local path: directories by default; the Android app adds its document trees (content URIs).
    /// </summary>
    public ILocalTreeFactory LocalTrees { get; init; } = FileSystemTreeFactory.Instance;

    /// <summary>The device's network and power, for the folders' run conditions (null: conditions are not checked).</summary>
    public IDeviceConditionsProbe? Conditions { get; init; }

    private AttemptReporter? _attempts;

    /// <summary>
    /// Sends the runs that did not go through (did not start, were stopped) and wake-ups to the server's log, with the device's
    /// network and battery; finished runs go with their report (<see cref="RunFolderAsync"/>). Never on a timer.
    /// </summary>
    public AttemptReporter Attempts => _attempts ??= new AttemptReporter((r, ct) => _api.ReportAttemptsAsync(r, ct), ReadConditions, Clock);

    /// <summary>The network and battery now, for reports (null without a probe or when it fails).</summary>
    private DeviceConditions? ReadConditions()
    {
        try { return Conditions?.Read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// <summary>
    /// What a folder's due full rescan waits for, on top of the folder's own run conditions (task 26): phones set Wi-Fi and the
    /// charger, so the walk of a large folder does not spend battery or data; until they hold, runs stay incremental. Null: none.
    /// </summary>
    public RunConditionsDto? FullRescanConditions { get; init; }

    /// <summary>How long a just-modified file waits before it is uploaded (<see cref="SyncOptions.SettleTime"/>).</summary>
    public TimeSpan SettleTime { get; init; }

    /// <summary>
    /// Run every folder once when the agent starts (default). The Android app turns it off: its process is started by
    /// background work for one folder at a time, and the app opening triggers all of them itself.
    /// </summary>
    public bool RunAtStart { get; init; } = true;

    /// <summary>
    /// Run folders on their interval (default). Off on Android, where WorkManager schedules them (with the constraints);
    /// the agent then runs on triggers only (requests, file changes, the server's events).
    /// </summary>
    public bool RunOnInterval { get; init; } = true;

    /// <summary>
    /// While a folder's run conditions do not hold, how often the agent looks again by itself (with <see cref="RunOnInterval"/>);
    /// it also looks whenever the system reports a change (<see cref="IDeviceConditionsProbe.Watch"/>), phones only then.
    /// </summary>
    public TimeSpan ConditionsRecheck { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The network or the power changed: runs whose conditions are lost stop, waiting folders whose conditions hold start.</summary>
    private void ConditionsChanged() => _ = Task.Run(() => // off the system's thread (a phone's main thread)
    {
        foreach (var worker in _workers.Values) worker.ConditionsChanged();
    });

    /// <summary>The system's reports of changes, or null (none, or following them failed: then the agent only looks from time to time).</summary>
    private IDisposable? WatchConditions()
    {
        try { return Conditions?.Watch(ConditionsChanged); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _logger.LogWarning("Network and power changes cannot be followed: {Message}", e.Message);
            return null;
        }
    }

    /// <summary>Called after each stored part of a large upload: path (on the storage), bytes stored, size.</summary>
    public Action<string, long, long>? UploadProgress { get; init; }

    /// <summary>
    /// Answers the web UI's requests to list this device's directories (through the server, over the hub), and tells the
    /// server whether it may. Null: the device does not offer browsing (a one-off <c>async-cli sync</c>).
    /// </summary>
    public Browse.DeviceBrowser? Browser { get; init; }

    /// <summary>Reads this device's log for the web UI, under the same setting as browsing. Null: it does not offer it.</summary>
    public Func<DeviceLogRequest, DeviceLogReply>? ReadLog { get; init; }

    /// <summary>
    /// The device's photo library (task 19): what its Photos folders back up, and the albums the web UI asks for. Null: none (computers,
    /// the CLI agent): their Photos folders fail with a message, and they report <see cref="MediaAccess.Unsupported"/>.
    /// </summary>
    public IMediaLibrary? Media { get; init; }

    /// <summary>How long a metered network must last before a Wi-Fi-only run stops (<see cref="RunGuard.DefaultNetworkRecheck"/>).</summary>
    public TimeSpan NetworkRecheck { get; init; } = RunGuard.DefaultNetworkRecheck;

    private PhotoIndexer? _indexer;
    private long _indexTriggeredAt = long.MinValue / 2;

    /// <summary>Reads <see cref="Media"/> apart from the runs (open-layout Photos folders upload from it as it grows); null without a library.</summary>
    public PhotoIndexer? Indexer
    {
        get
        {
            if (Media is null) return null;
            if (Volatile.Read(ref _indexer) is { } made) return made;
            var indexer = new PhotoIndexer(Media, _logger);
            if (Interlocked.CompareExchange(ref _indexer, indexer, null) is { } other) return other;
            indexer.Read += LibraryRead;
            return indexer;
        }
    }

    /// <summary>The open-layout Photos folders that upload from what the indexer read.</summary>
    private static bool ReadsFromIndex(DeviceFolderDto f) =>
        f is { Kind: FolderKind.Photos, Mode: SyncMode.Backup, Layout: FolderLayout.Open, Paused: false };

    /// <summary>More of the library is known: its folders run (at most every <see cref="IndexRunEvery"/> until all is read).</summary>
    private void LibraryRead(bool done)
    {
        var now = Environment.TickCount64;
        if (!done && now - Interlocked.Read(ref _indexTriggeredAt) < (long)IndexRunEvery.TotalMilliseconds) return;
        Interlocked.Exchange(ref _indexTriggeredAt, now);
        foreach (var worker in _workers.Values.Where(w => ReadsFromIndex(w.Folder)))
            worker.Trigger(done ? "photo library read" : "more of the photo library read");
    }

    /// <summary>How often the indexer runs the Photos folders while it reads the library.</summary>
    public static readonly TimeSpan IndexRunEvery = TimeSpan.FromSeconds(20);

    /// <summary>Starts reading the library when a folder uploads from it.</summary>
    private void EnsureIndexed()
    {
        if (_workers.Values.Any(w => ReadsFromIndex(w.Folder))) Indexer?.Ensure(_stop.Token);
    }

    /// <summary>The system's uploads (iOS), which go on while the app is suspended. Null: runs do all uploads.</summary>
    public ISystemUploads? SystemUploads { get; init; }

    /// <summary>The server is too old for <see cref="SystemUploads"/> (asked once per start of the agent).</summary>
    private volatile bool _noUploadTickets;

    /// <summary>
    /// Null when the run uploads everything itself: no system uploads here, an old server, or a person started it to go now over mobile
    /// data although the folder runs on Wi-Fi only (the system's uploads would keep that rule and wait).
    /// </summary>
    private GatewayHandOff? HandOffFor(DeviceFolderDto folder, IStorageBackend live, RunGuard? guard)
    {
        var unmeteredOnly = folder.Conditions is { UnmeteredOnly: true };
        return SystemUploads is null || _noUploadTickets || unmeteredOnly && Conditions is not null && guard is not { KeepsUnmetered: true }
            ? null
            : new GatewayHandOff(_api, folder.FolderId, live, SystemUploads, unmeteredOnly);
    }

    /// <summary>The same for downloads.</summary>
    private GatewayDownloads? DownloadsFor(DeviceFolderDto folder, RemoteStorageBackend backend, IStorageBackend live, RunGuard? guard)
    {
        var unmeteredOnly = folder.Conditions is { UnmeteredOnly: true };
        return SystemUploads is not ISystemDownloads system || _noDownloadTickets || unmeteredOnly && Conditions is not null && guard is not { KeepsUnmetered: true }
            ? null
            : new GatewayDownloads(_api, folder.FolderId, backend, live, system, unmeteredOnly);
    }

    private volatile bool _noDownloadTickets;

    /// <summary>Which library the sidecars name ("android-mediastore").</summary>
    public string MediaSource { get; init; } = "";

    /// <summary>The device's address book (task 20): what its Contacts folders back up. Null: none (computers, the CLI agent).</summary>
    public Collections.IContactsSource? Contacts { get; init; }

    /// <summary>The device's calendars (task 20): what its Calendars folders back up. Null: none.</summary>
    public Collections.ICalendarSource? Calendars { get; init; }

    /// <summary>Which providers account.json and calendar.json name ("android-contacts", "android-calendar").</summary>
    public string ContactsSource { get; init; } = "";
    public string CalendarsSource { get; init; } = "";

    /// <summary>The clock "events since" counts back from (tests set it).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// What a Photos run may do now: a folder that runs on Wi-Fi only downloads no cloud originals (iCloud Photos) on a metered
    /// network either, also when the person started the run (they wait for a run on Wi-Fi; nothing is taken for deleted).
    /// </summary>
    public MediaReadOptions MediaOptions(DeviceFolderDto folder)
    {
        if (folder.Conditions is not { UnmeteredOnly: true } || Conditions is not { } probe) return MediaReadOptions.Default;
        try { return new MediaReadOptions(AllowNetwork: probe.Read().Metered != true); }
        catch (Exception e) when (e is not OperationCanceledException) { return MediaReadOptions.Default; }
    }

    private static MediaAccess AccessOf(Func<MediaAccess>? read)
    {
        try { return read?.Invoke() ?? MediaAccess.Unsupported; }
        catch (Exception e) when (e is not OperationCanceledException) { return MediaAccess.None; }
    }

    /// <summary>The browsing state with what the device can read of its photo library, contacts and calendars.</summary>
    private DeviceBrowseState BrowseState(Browse.DeviceBrowser browser) => browser.State with
    {
        Log = ReadLog is not null,
        Media = AccessOf(Media is { } m ? () => m.Access : null),
        Contacts = AccessOf(Contacts is { } c ? () => c.Access : null),
        Calendars = AccessOf(Calendars is { } k ? () => k.Access : null),
    };

    /// <summary>The contact accounts or calendars for the web UI (the hub's "collections" client result), under the browsing setting.</summary>
    public CollectionsReply ListCollections(CollectionsRequest request)
    {
        var contacts = request.Kind == FolderKind.Contacts;
        if (Browser is not { } browser || !browser.State.Allowed)
            return new CollectionsReply(Refusal: DeviceBrowseRefusal.TurnedOff, Message: "Browsing from the web is turned off on this device.");
        if (request.Kind is not (FolderKind.Contacts or FolderKind.Calendars) || (contacts ? Contacts : (object?)Calendars) is null)
            return new CollectionsReply(Access: MediaAccess.Unsupported, Refusal: DeviceBrowseRefusal.Failed,
                Message: contacts ? "This device has no contacts ASync can read." : "This device has no calendars ASync can read.");
        try
        {
            var access = contacts ? Contacts!.Access : Calendars!.Access;
            if (access is MediaAccess.None or MediaAccess.Unsupported)
                return new CollectionsReply(Access: access, Refusal: DeviceBrowseRefusal.Unreadable,
                    Message: contacts ? "ASync may not read the contacts on this phone yet: allow it in the app."
                        : "ASync may not read the calendars on this phone yet: allow it in the app.");
            var list = contacts
                ? Contacts!.Accounts().Select(a => new CollectionDto(a.Id, a.Name, a.Contacts, a.TypeLabel, null, a.ReadOnly)).ToList()
                : Calendars!.Calendars().Select(c => new CollectionDto(c.Id, c.Name, c.Events, c.AccountName, c.Color, c.ReadOnly)).ToList();
            return new CollectionsReply(
                [.. list.OrderBy(c => c.Account ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(Math.Clamp(request.Max, 1, CollectionLimits.MaxCollections))],
                access, list.Sum(c => c.Count));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new CollectionsReply(Refusal: DeviceBrowseRefusal.Failed, Message: $"Could not list them: {e.Message}");
        }
    }

    /// <summary>The tree a Contacts or Calendars folder backs up on this device.</summary>
    private Collections.CollectionTree CollectionTreeFor(DeviceFolderDto folder) => folder.Kind == FolderKind.Contacts
        ? Collections.CollectionTree.Contacts(
            Contacts ?? throw new SyncRefusedException("This device has no contacts ASync can back up: Contacts folders are for phones."),
            folder.Collections, ContactsSource,
            new Collections.GeneratedSizeCache(Path.Combine(_store.StateDirectory(folder.FolderId), Collections.GeneratedSizeCache.FileName("contacts"))))
        : Collections.CollectionTree.Calendars(
            Calendars ?? throw new SyncRefusedException("This device has no calendars ASync can back up: Calendars folders are for phones."),
            folder.Collections, Clock.GetUtcNow().ToUnixTimeMilliseconds(), CalendarsSource);

    /// <summary>The albums for the web UI (the hub's "albums" client result): under the browsing setting, with what the permissions allow.</summary>
    public MediaAlbumsReply ListAlbums(MediaAlbumsRequest request)
    {
        if (Browser is not { } browser || !browser.State.Allowed)
            return new MediaAlbumsReply(Refusal: DeviceBrowseRefusal.TurnedOff, Message: "Browsing from the web is turned off on this device.");
        if (Media is not { } media) return new MediaAlbumsReply(Access: MediaAccess.Unsupported, Refusal: DeviceBrowseRefusal.Failed, Message: "This device has no photo library.");
        try
        {
            var access = media.Access;
            if (access is MediaAccess.None or MediaAccess.Unsupported)
                return new MediaAlbumsReply(Access: access, Refusal: DeviceBrowseRefusal.Unreadable,
                    Message: "ASync may not read the photos on this phone yet: allow access to photos and videos in the app.");
            var albums = media.Albums();
            return new MediaAlbumsReply(
                [.. albums.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).Take(Math.Clamp(request.MaxAlbums, 1, MediaLimits.MaxAlbums))
                    .Select(a => new MediaAlbumDto(a.Id, a.Name, a.Photos, a.Videos, a.Path))],
                access, albums.Sum(a => a.Photos), albums.Sum(a => a.Videos));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new MediaAlbumsReply(Refusal: DeviceBrowseRefusal.Failed, Message: $"Could not list the albums: {e.Message}");
        }
    }

    /// <summary>The web UI asked this device to list a directory (any thread; handlers must be quick).</summary>
    public event Action? BrowseRequested;

    private DateTimeOffset _hubStartedAt;

    /// <summary>
    /// Makes sure the live connection is fresh, now: the server woke this device for browsing (a "browse" push), so the
    /// person is waiting. A phone the system froze still believes its old connection is open and would notice only after the
    /// client's 30-second server timeout, then wait its reconnect delay; so a connection that was not opened in the last few
    /// seconds is closed and opened again at once. A cold start (the process began with this wake) is left alone.
    /// </summary>
    public async Task RefreshLiveConnectionAsync(CancellationToken ct = default)
    {
        if (_hub is not { } hub) return;
        if (hub.State == HubConnectionState.Connecting) return;
        if (hub.State == HubConnectionState.Connected && DateTimeOffset.UtcNow - _hubStartedAt < TimeSpan.FromSeconds(10)) return;
        _logger.LogInformation("Woken for browsing: opening a fresh live connection.");
        try { if (hub.State != HubConnectionState.Disconnected) await hub.StopAsync(ct); }
        catch (Exception e) when (e is not OperationCanceledException) { _logger.LogDebug("Closing the old connection: {Message}", e.Message); }
        if (!await TryStartHubAsync(ct, logFailure: true))
        {
            _ = KeepConnectingAsync(ct);
            return;
        }
        // Events sent while the old connection was already dead (a frozen process) are lost, as after any reconnect: a folder
        // created or attached meanwhile would otherwise appear only after the next reconnect (seen in the Android smoke test).
        try { await ReloadAsync(ct); }
        catch (Exception e) when (e is ApiException or HttpRequestException or IOException) { _logger.LogDebug("Reload after the fresh connection: {Message}", e.Message); }
    }

    /// <summary>Tells the server the browsing state now (after the setting or the phone's All files access changed).</summary>
    public async Task ReportBrowseStateAsync(CancellationToken ct = default)
    {
        if (Browser is not { } browser || _hub is not { State: HubConnectionState.Connected } hub) return;
        try { await hub.InvokeAsync("ReportBrowse", BrowseState(browser), ct); }
        catch (Exception e) when (e is HubException or InvalidOperationException or IOException or TimeoutException or TaskCanceledException)
        {
            // An older server has no such method: the web UI then has no browsing to offer anyway.
            _logger.LogDebug("Could not report the browsing state: {Message}", e.Message);
        }
    }

    /// <summary>
    /// Tells the server that a folder's local changes wait for its quiet period until <paramref name="until"/>, or that none wait
    /// (null), for the web UI (task 26). Fire and forget: offline, or an older server without the method, it is only logged.
    /// </summary>
    private void ReportChangesWaiting(int folderId, DateTimeOffset? until)
    {
        if (_hub is not { State: HubConnectionState.Connected } hub) return;
        _ = Task.Run(async () =>
        {
            try { await hub.InvokeAsync("ReportChangesWaiting", folderId, until, _stop.Token); }
            catch (Exception e) when (e is HubException or InvalidOperationException or IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
            {
                _logger.LogDebug("Could not report waiting changes: {Message}", e.Message);
            }
        });
    }

    /// <summary>Raised after every folder run (for UIs and logs).</summary>
    public event Action<FolderRunResult>? FolderRan;

    // ── One-off runs ──────────────────────────────────────────────────────────

    /// <summary>Syncs (or backs up) one folder now and reports the outcome to the server.</summary>
    /// <param name="progress">Filled in while the run goes (see <see cref="RunProgress"/>).</param>
    /// <param name="allowMassDeletion">For this run, instead of <see cref="AllowMassDeletion"/>.</param>
    /// <param name="guard">Watches the run conditions this run keeps and cancels <paramref name="ct"/>; null: none to keep.</param>
    /// <param name="settle">How files still changing are held back (the worker's quiet period and cap); null: <see cref="SettleTime"/>, no cap.</param>
    public async Task<FolderRunResult> RunFolderAsync(DeviceFolderDto folder, CancellationToken ct = default, RunProgress? progress = null,
        bool? allowMassDeletion = null, SettleRules? settle = null, LocalChanges? changes = null, string? fullRescan = null, string? trigger = null,
        RunGuard? guard = null)
    {
        if (folder.Paused) return new FolderRunResult(folder.FolderId, folder.Name, true, "Paused", Skipped: true);
        var identity = _api.Identity ?? throw new InvalidOperationException("Not enrolled.");
        var partUploaded = UploadProgress;
        if (progress is not null)
            partUploaded = (path, stored, size) =>
            {
                progress.FileBytes(stored);
                UploadProgress?.Invoke(path, stored, size);
            };
        var backend = new RemoteStorageBackend(_api, folder.FolderId) { PartUploaded = partUploaded, BeforeRequest = () =>
        {
            guard?.CheckNetwork();
            progress?.Worked();
        } };
        FolderRunResult outcome;
        SyncReportRequest report;
        try
        {
            if (folder.Mode == SyncMode.Backup)
            {
                var photos = folder.Kind == FolderKind.Photos
                    ? new MediaTree(Media ?? throw new SyncRefusedException("This device has no photo library ASync can back up: Photos folders are for phones."),
                        folder.Media, MediaSource, options: MediaOptions(folder))
                    : null;
                var collection = folder.Kind is FolderKind.Contacts or FolderKind.Calendars ? CollectionTreeFor(folder) : null;
                progress?.Step("Opening the backup repository");
                var tree = (ILocalTree?)photos ?? (ILocalTree?)collection ?? LocalTrees.Open(folder.LocalPath);
                var treeChanges = photos is null && collection is null ? changes : null;
                BackupJobResult backup;
                SyncResult? synced = null; // open layout: the sync of the live tree that came before the snapshot
                if (folder.Layout == FolderLayout.Open)
                {
                    var open = await RepositoryAccess.OpenFolderAsync(_api, _store, folder, backend, ct);
                    // Contacts and calendars are small: the run has sent them before the system would have begun.
                    var handOff = collection is null ? HandOffFor(folder, open.Live, guard) : null;
                    var fromIndex = photos is not null && Indexer is not null;
                    var run = await new OpenBackupJob(open, folder, identity.DeviceId, identity.DeviceName, tree, _store.StateDirectory(folder.FolderId))
                        { Changes = treeChanges, HandOff = handOff, LibraryReadElsewhere = fromIndex }.RunAsync(progress, ct);
                    // A few new photos the run read itself; more go to the indexer, which runs the folder again as it reads them.
                    if (run.Backup.Reading is not null) Indexer!.Ensure(_stop.Token);
                    if (handOff is { Unsupported: true }) _noUploadTickets = true;
                    (synced, backup) = (run.Sync, run.Backup);
                }
                else
                {
                    var repo = await RepositoryAccess.OpenAsync(_api, _store, folder, backend, ct);
                    backup = await new BackupJob(repo, folder, identity.DeviceId, identity.DeviceName, tree) { Changes = treeChanges, ShortRuns = Media is not null }.RunAsync(progress, ct);
                }
                var (snapshot, forgotten) = backup;
                var s = snapshot.Stats;
                // Files the library could not give now (iCloud-only originals): kept from earlier snapshots, read next run, no error.
                List<string> errors = [.. ((IEnumerable<string>)(synced?.Errors ?? [])).Concat(s.Errors).Where(e => photos is null || !photos.IsPostponed(e))];
                // Before the whole library is read its counts would make the run read the rest itself.
                var counts = backup.Reading is null ? photos?.Counts(synced?.Pending) : null;
                var items = collection?.Counts();
                var message = (backup.Reading is { } reading
                                  ? $"No snapshot yet, the photo library is being read ({reading.Known:N0} of {reading.All:N0} photos and videos): "
                                  : snapshot.Id.Length == 0 ? "No snapshot yet: " : backup.Unchanged
                                  ? $"No changes since snapshot {ASync.Engine.Repository.Repository.ShortSnapshotId(snapshot.Id)}: "
                                  : $"Snapshot {ASync.Engine.Repository.Repository.ShortSnapshotId(snapshot.Id)}: ") +
                              (counts is { } c
                                  ? $"{Plural(c.Photos, "photo")}, {Plural(c.Videos, "video")} ({Size(c.Bytes)}){(c.Access == MediaAccess.Partial ? " of those this phone lets ASync see" : "")}, "
                                  : "") +
                              (items is { } i
                                  ? folder.Kind == FolderKind.Contacts
                                      ? $"{Plural(i.Items, "contact")} in {Plural(i.Collections, "account")} ({Size(i.Bytes)}), "
                                      : $"{Plural(i.Items, "event")} in {Plural(i.Collections, "calendar")} ({Size(i.Bytes)}), "
                                  : "") +
                              $"{s.FilesNew} new, {s.FilesChanged} changed, {s.FilesUnmodified} unchanged, " +
                              (synced is { } up ? $"{up.Uploaded} uploaded ({Size(up.Bytes)}), {up.DeletedRemote} deleted" : $"{Size(s.BytesAdded)} added") +
                              (synced is { HandedOff: > 0 } handed ? $", {Plural(handed.HandedOff, "file")} left to the system to upload" : "") +
                              (forgotten > 0 ? $", {forgotten} old snapshots forgotten" : "") +
                              (photos is { Postponed: > 0 } p ? $", {p.Postponed} left for the next run ({p.PostponedReason})" : "") +
                              (errors.Count > 0 ? $", {errors.Count} unreadable: {errors[0]}" : "");
                outcome = new FolderRunResult(folder.FolderId, folder.Name, errors.Count == 0, message, Media: counts, Collections: items)
                {
                    Scan = photos is null && collection is null ? backup.Scan : null,
                    Retry = [],
                    Snapshot = snapshot.Id.Length == 0 ? null : snapshot.Id,
                    Pending = synced?.HandedOff ?? 0,
                    Complete = errors.Count == 0 && (synced is null or { HandedOff: 0, Unsettled: 0 }) && backup.Reading is null && (photos is null or { Postponed: 0 }),
                    NextFull = s.Errors.Count > 0 ? "the last backup could not read every file" : null,
                };
                report = new SyncReportRequest(errors.Count == 0, message, Uploaded: synced?.Uploaded ?? s.FilesNew + s.FilesChanged,
                    Deleted: synced?.DeletedRemote ?? 0, Bytes: synced?.Bytes ?? s.BytesAdded, Media: counts, Collections: items);
                if (photos is not null) await ReportAlbumsAsync(ct);
                if (collection is not null) await ReportCollectionsAsync(folder.Kind, ct);
            }
            else
            {
                progress?.Step("Asking the server for the folder's lease");
                var lease = await _api.AcquireLeaseAsync(folder.FolderId, ct);
                if (lease is null) return new FolderRunResult(folder.FolderId, folder.Name, true, "Another device is syncing; will retry", Skipped: true);
                SyncResult result;
                GatewayHandOff? handOff = null;
                GatewayDownloads? downloads = null;
                using (var renew = new CancellationTokenSource())
                {
                    var renewing = RenewLeaseAsync(folder.FolderId, lease.LeaseId, renew.Token);
                    try
                    {
                        // An encrypted open-layout folder is synced through its decrypting view; an unencrypted one is the storage as it is.
                        var remote = folder.Encryption == FolderEncryption.None || folder.Layout == FolderLayout.Repository
                            ? backend
                            : (await RepositoryAccess.OpenFolderAsync(_api, _store, folder, backend, ct)).Live;
                        if (folder.Layout == FolderLayout.Open && folder.Direction != MirrorDirection.Download) handOff = HandOffFor(folder, remote, guard);
                        if (folder.Layout == FolderLayout.Open && folder.Direction != MirrorDirection.Upload) downloads = DownloadsFor(folder, backend, remote, guard);
                        result = await new FolderSyncer(remote, LocalTrees.Open(folder.LocalPath), _store.StateDirectory(folder.FolderId), new SyncOptions
                        {
                            Mode = folder.Mode, Direction = folder.Direction, Excludes = folder.AllExcludes, DeviceName = identity.DeviceName,
                            VersionsKeepDays = folder.VersionsKeepDays, TrashKeepDays = folder.TrashKeepDays,
                            AllowMassDeletion = allowMassDeletion ?? AllowMassDeletion,
                            SettleTime = settle?.SettleTime ?? SettleTime,
                            SettleCap = settle?.Cap,
                            FirstSeenChanging = settle?.FirstSeen,
                            ChangedSince = settle?.ChangedSince,
                            Clock = Clock,
                            LocalChanges = changes,
                            RemoteFeed = new GatewayChangeFeed(_api, folder.FolderId),
                            RemoteFullReason = fullRescan,
                            HandOff = handOff,
                            Downloads = downloads,
                            SamePlace = previous => LocalTrees.SamePlace(previous, folder.LocalPath),
                        }) { Progress = progress }.RunAsync(ct);
                    }
                    finally
                    {
                        await renew.CancelAsync();
                        await renewing;
                        await _api.ReleaseLeaseAsync(folder.FolderId, lease.LeaseId, CancellationToken.None);
                    }
                }
                if (handOff is { Unsupported: true }) _noUploadTickets = true;
                if (downloads is { Unsupported: true }) _noDownloadTickets = true;
                if (result.ChangedRemote) await _api.NotifyChangedAsync(folder.FolderId, ct);
                var message = $"{result.Uploaded} up, {result.Downloaded} down, {result.DeletedLocal + result.DeletedRemote} deleted" +
                              (result.Conflicts > 0 ? $", {result.Conflicts} conflicts" : "") +
                              // Interrupted transfers that were continued, with exact byte counts (the e2e test reads them).
                              (backend.UploadsResumed > 0
                                  ? $", continued {backend.UploadsResumed} upload(s): {backend.BytesResumed.ToString(CultureInfo.InvariantCulture)} bytes were already " +
                                    $"on the server, {backend.BytesSent.ToString(CultureInfo.InvariantCulture)} sent"
                                  : "") +
                              (result.BytesResumed > 0
                                  ? $", continued download(s): {result.BytesResumed.ToString(CultureInfo.InvariantCulture)} bytes were already here"
                                  : "") +
                              (result.HandedOff > 0 ? $", {Plural(result.HandedOff, "file")} left to the system to upload" : "") +
                              (result.Incoming > 0 ? $", {Plural(result.Incoming, "file")} left to the system to download" : "") +
                              (result.Unsettled > 0 ? $", {result.Unsettled} still changing (next run)" : "") +
                              (result.Errors.Count > 0 ? $", {result.Errors.Count} errors: {result.Errors[0]}" : "");
                outcome = new FolderRunResult(folder.FolderId, folder.Name, result.Ok, message, Conflicts: result.Conflicts, Unsettled: result.Unsettled,
                    SettlesAt: result.SettlesAt) { Scan = result.Scan, Retry = result.Retry, RemoteScan = result.RemoteScan,
                    Pending = result.HandedOff + result.Incoming, Complete = result.Ok && result is { HandedOff: 0, Incoming: 0, Unsettled: 0 } };
                report = new SyncReportRequest(result.Ok, message, result.Uploaded, result.Downloaded, result.DeletedLocal + result.DeletedRemote,
                    result.Conflicts, result.Bytes);
            }
        }
        catch (Exception e) when (guard?.Lost is not null && e is not OperationCanceledException)
        {
            // The network switched: the broken transfer that came with it is no failure, the run was stopped.
            throw new OperationCanceledException(guard.Lost, e, ct);
        }
        catch (ASync.Engine.Repository.RepositoryLockedException e)
        {
            // A prune (by the server or another device) has the repository to itself for a while: not a failed
            // backup, just one that has to wait.
            return new FolderRunResult(folder.FolderId, folder.Name, false, $"The repository is busy ({e.Owner}); will retry", Skipped: true);
        }
        catch (Exception e) when (e is SyncRefusedException or IOException or UnauthorizedAccessException or ApiException
                                     or HttpRequestException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            Observe(e);
            outcome = new FolderRunResult(folder.FolderId, folder.Name, false, e.Message);
            report = new SyncReportRequest(false, e.Message);
        }

        progress?.Step("Reporting the result to the server");
        report = report with { Trigger = trigger, Status = ReadConditions() is { } now ? AttemptReporter.ToStatus(now) : null };
        try { await _api.ReportAsync(folder.FolderId, report, CancellationToken.None); }
        catch (Exception e) when (e is ApiException or HttpRequestException) { _logger.LogDebug("Could not report the result: {Message}", e.Message); }
        progress?.Finish();
        FolderRan?.Invoke(outcome);
        return outcome;
    }

    private static string Plural(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>After a Photos backup: the albums for the web UI while this phone is offline (only with browsing allowed; failures are only logged).</summary>
    private async Task ReportAlbumsAsync(CancellationToken ct)
    {
        var reply = ListAlbums(new MediaAlbumsRequest());
        if (reply.Albums is not { } albums) return;
        try { await _api.ReportAlbumsAsync(new ReportAlbumsRequest(albums, reply.Access, reply.Photos, reply.Videos), ct); }
        catch (Exception e) when (e is ApiException or HttpRequestException) { _logger.LogDebug("Could not report the albums: {Message}", e.Message); }
    }

    /// <summary>After a Contacts or Calendars backup: the accounts or calendars for the web UI while this phone is offline.</summary>
    private async Task ReportCollectionsAsync(FolderKind kind, CancellationToken ct)
    {
        var reply = ListCollections(new CollectionsRequest(kind));
        if (reply.Collections is not { } list) return;
        try { await _api.ReportCollectionsAsync(new ReportCollectionsRequest(kind, list, reply.Access, reply.Items), ct); }
        catch (Exception e) when (e is ApiException or HttpRequestException) { _logger.LogDebug("Could not report the {Kind}: {Message}", kind, e.Message); }
    }

    // ── Maintenance (Backup folders) ──────────────────────────────────────────

    /// <summary>
    /// Prunes or checks a Backup folder's repository now and reports the result to the server, which shows it on
    /// the Folders page. A busy repository (a backup or download holds its lock) is not a failure and is not
    /// recorded: <see cref="MaintenanceOutcome.Busy"/>.
    /// </summary>
    public async Task<MaintenanceOutcome> RunMaintenanceAsync(DeviceFolderDto folder, MaintenanceKind kind, double readDataPercent = 0,
        CancellationToken ct = default, RunGuard? guard = null)
    {
        MaintenanceOutcome? outcome = null;
        try
        {
            try
            {
                var repo = await RepositoryAccess.OpenAsync(_api, _store, folder, new RemoteStorageBackend(_api, folder.FolderId)
                    { BeforeRequest = guard is null ? null : guard.CheckNetwork }, ct);
                outcome = kind == MaintenanceKind.Prune
                    ? await MaintenanceRunner.PruneAsync(repo, ct)
                    : await MaintenanceRunner.CheckAsync(repo, readDataPercent, ct);
            }
            catch (SyncRefusedException e) // not set up, or locked on this device: the message says what to do
            {
                outcome = new MaintenanceOutcome(false, false, e.Message);
            }
            catch (Exception e) when (e is IOException or ApiException or HttpRequestException or InvalidOperationException
                                         or System.Security.Cryptography.CryptographicException)
            {
                Observe(e);
                outcome = new MaintenanceOutcome(false, false, $"Could not open the repository: {e.Message}");
            }
            if (guard?.Lost is { } lost && !outcome.Ok)
            {
                outcome = null; // stopped, not failed: the broken transfer came with the switch of the network
                throw new OperationCanceledException(lost, ct);
            }
            return outcome;
        }
        finally
        {
            // Always answer, also when cancelled mid-run: the server then frees the job for another device.
            var report = outcome is null or { Busy: true }
                ? new MaintenanceReportRequest(kind, false, null, Skipped: true)
                : new MaintenanceReportRequest(kind, outcome.Ok, outcome.Message);
            try { await _api.ReportMaintenanceAsync(folder.FolderId, report, CancellationToken.None); }
            catch (Exception e) when (e is ApiException or HttpRequestException) { _logger.LogDebug("Could not report the {Kind}: {Message}", kind, e.Message); }
        }
    }

    /// <summary>
    /// End-to-end Backup folders unlocked on this device: asks the server whether a prune or a check is due and not
    /// taken by another device, and runs what it is given. (The server maintains Transport folders itself.)
    /// </summary>
    public async Task<List<(MaintenanceKind Kind, MaintenanceOutcome Outcome)>> RunDueMaintenanceAsync(DeviceFolderDto folder, CancellationToken ct = default,
        RunGuard? guard = null)
    {
        var done = new List<(MaintenanceKind, MaintenanceOutcome)>();
        if (folder.Mode != SyncMode.Backup || folder.Encryption != FolderEncryption.EndToEnd || folder.Paused || !folder.RepositoryReady
            || _store.LoadRepositoryKeys(folder.FolderId) is null)
            return done;

        MaintenanceClaimDto claim;
        try { claim = await _api.ClaimMaintenanceAsync(folder.FolderId, ct); }
        catch (Exception e) when (e is ApiException or HttpRequestException)
        {
            Observe(e);
            _logger.LogDebug("\"{Name}\": could not ask about maintenance: {Message}", folder.Name, e.Message);
            return done;
        }
        if (claim.Prune) done.Add((MaintenanceKind.Prune, await RunMaintenanceAsync(folder, MaintenanceKind.Prune, ct: ct, guard: guard)));
        if (claim.Check)
        {
            // Not claimed as run when cancelled before it started: say so, or the job stays taken for hours.
            if (ct.IsCancellationRequested)
            {
                try { await _api.ReportMaintenanceAsync(folder.FolderId, new MaintenanceReportRequest(MaintenanceKind.Check, false, null, Skipped: true), CancellationToken.None); }
                catch (Exception e) when (e is ApiException or HttpRequestException) { /* the claim expires by itself */ }
                ct.ThrowIfCancellationRequested();
            }
            done.Add((MaintenanceKind.Check, await RunMaintenanceAsync(folder, MaintenanceKind.Check, claim.CheckReadDataPercent, ct, guard)));
        }
        return done;
    }

    private async Task RenewLeaseAsync(int folderId, string leaseId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(45), ct);
                await _api.RenewLeaseAsync(folderId, leaseId, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is ApiException or HttpRequestException) { _logger.LogWarning("Lease renewal failed: {Message}", e.Message); }
    }

    // ── Continuous mode ───────────────────────────────────────────────────────

    /// <summary>
    /// Runs until cancelled: initial sync of everything, then as scheduled, on change and on notification. Throws
    /// <see cref="DeviceRevokedException"/> (after stopping every folder) once the device was removed from the account.
    /// </summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
        var ct = linked.Token;
        SetConnection(AgentConnection.Connecting);
        using var watching = WatchConditions();
        try
        {
            // Side by side: a phone that iOS woke for seconds needs its folders, also when the live connection is slow to open.
            await Task.WhenAll(ConnectHubAsync(ct), LoadFoldersAsync(ct));
            await ReloadAsync(ct); // what changed before the live connection was there to say so
            using var refresh = new PeriodicTimer(TimeSpan.FromMinutes(10)); // in case an event was missed
            while (await refresh.WaitForNextTickAsync(ct)) await ReloadAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }

        if (_revoked is not null)
        {
            foreach (var worker in _workers.Values) await worker.DisposeAsync();
            _workers.Clear();
            throw _revoked;
        }
    }

    /// <summary>The first fetch of the folder list, tried again soon while it fails (a phone's network is often not up yet when it wakes).</summary>
    private async Task LoadFoldersAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Short at first: a wake-up has about 15 seconds for this.
            var limit = TimeSpan.FromSeconds(6 * (attempt + 1));
            await ReloadAsync(ct, limit < ConnectLimit ? limit : ConnectLimit);
            if (_loaded || _revoked is not null) return;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(attempt, 9)))), ct);
            if (_loaded) return; // the live connection came up and loaded them
        }
    }

    private async Task ConnectHubAsync(CancellationToken ct)
    {
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_api.Server, "hubs/sync"), o => o.AccessTokenProvider = async () =>
            {
                // Reconnecting signs in afresh: the server closes a revoked device's connection while its token still
                // looks valid, and only a sign-in tells the agent why.
                // Limited: one sign-in runs at a time, so one that hangs would hold up every other request.
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { return await _api.GetTokenAsync(limit.Token, forceRefresh: _hubReconnecting); }
                catch (DeviceRevokedException e) { Observe(e); throw; }
            })
            .WithAutomaticReconnect(new ForeverRetry())
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()))
            .Build();
        _hub.On<SyncEvent>("event", e => _ = OnEventAsync(e, ct));
        _hub.On("ping", () => true); // the server asks whether this device hears its events, or needs a push
        if (Browser is { } browser)
            // A SignalR client result: the server's InvokeAsync waits (with its timeout) for what this returns. Off the
            // hub's receive loop, since listing a slow disk must not hold up events.
            _hub.On<BrowseRequest, BrowseReply>("browse", request => Task.Run(() =>
            {
                try { BrowseRequested?.Invoke(); }
                catch (Exception e) { _logger.LogDebug("A browse listener failed: {Message}", e.Message); }
                var reply = browser.Browse(request);
                _logger.LogInformation("Browse from the web UI: {Path} → {Result}", request.Path is { Length: > 0 } p ? p : "(start)",
                    reply.Listing is { } l ? $"{l.Entries.Count + l.More} entries" : reply.Refusal.ToString());
                return reply;
            }));
        if (Browser is not null)
            _hub.On<MediaAlbumsRequest, MediaAlbumsReply>("albums", request => Task.Run(() =>
            {
                try { BrowseRequested?.Invoke(); }
                catch (Exception e) { _logger.LogDebug("A browse listener failed: {Message}", e.Message); }
                var reply = ListAlbums(request);
                _logger.LogInformation("Albums for the web UI: {Result}", reply.Albums is { } a ? $"{a.Count} albums" : reply.Refusal.ToString());
                return reply;
            }));
        if (Browser is not null)
            _hub.On<CollectionsRequest, CollectionsReply>("collections", request => Task.Run(() =>
            {
                try { BrowseRequested?.Invoke(); }
                catch (Exception e) { _logger.LogDebug("A browse listener failed: {Message}", e.Message); }
                var reply = ListCollections(request);
                _logger.LogInformation("{Kind} for the web UI: {Result}", request.Kind, reply.Collections is { } c ? $"{c.Count} listed" : reply.Refusal.ToString());
                return reply;
            }));
        if (Browser is { } allowed && ReadLog is { } read)
            _hub.On<DeviceLogRequest, DeviceLogReply>("log", request => Task.Run(() =>
            {
                if (!allowed.State.Allowed) return new DeviceLogReply(Refusal: DeviceBrowseRefusal.TurnedOff, Message: "Browsing from the web is turned off on this device.");
                _logger.LogInformation("The web UI asked for this device's log.");
                try { return read(request); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new DeviceLogReply(Refusal: DeviceBrowseRefusal.Unreadable, Message: $"The log could not be read: {e.Message}"); }
            }));
        _hub.Reconnecting += e =>
        {
            _hubReconnecting = true;
            SetConnection(AgentConnection.Reconnecting, e?.Message);
            return Task.CompletedTask;
        };
        _hub.Reconnected += async _ =>
        {
            _hubReconnecting = false;
            SetConnection(AgentConnection.Connected);
            await ReportBrowseStateAsync(ct);
            ReportLiveStates();
            await ReloadAsync(ct); // events may have been missed while offline
            RaiseRemoteChanged(0);
            TriggerDownloads("reconnected"); // including folder.changed (a phone frozen in the background, say)
        };
        _hub.Closed += e =>
        {
            if (ct.IsCancellationRequested) return Task.CompletedTask;
            SetConnection(AgentConnection.Offline, e?.Message);
            // Closed by the server (a reclaim ends both installations' connections; SignalR does not reconnect then): connect
            // again unless the device was removed.
            if (_revoked is null) _ = KeepConnectingAsync(ct);
            return Task.CompletedTask;
        };
        if (!await TryStartHubAsync(ct, logFailure: true))
            _ = KeepConnectingAsync(ct);
    }

    private async Task<bool> TryStartHubAsync(CancellationToken ct, bool logFailure)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ConnectLimit);
        try
        {
            try { await _hub!.StartAsync(limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("the server did not answer in time"); }
            _hubStartedAt = DateTimeOffset.UtcNow;
            SetConnection(AgentConnection.Connected);
            await ReportBrowseStateAsync(ct);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or ApiException or System.Net.WebSockets.WebSocketException or IOException)
        {
            Observe(e);
            if (_revoked is not null) return false;
            SetConnection(AgentConnection.Offline, e.Message);
            if (logFailure) _logger.LogWarning("Live updates are unavailable ({Message}); folders sync on their schedule. Retrying in the background.", e.Message);
            return false;
        }
    }

    /// <summary>
    /// The first connection failed (no network yet at boot, the server down): SignalR only reconnects connections that
    /// once worked, so keep trying here, and reload the folders once it works.
    /// </summary>
    private async Task KeepConnectingAsync(CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; !ct.IsCancellationRequested && _revoked is null; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, Math.Min(attempt, 5)))), ct);
                if (_hub is null || _hub.State != HubConnectionState.Disconnected) return;
                if (await TryStartHubAsync(ct, logFailure: false))
                {
                    _logger.LogInformation("Live updates connected.");
                    await ReloadAsync(ct);
                    TriggerDownloads("connected");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _logger.LogWarning("Reconnecting failed: {Message}", e.Message); }
    }

    private void RaiseRemoteChanged(int folderId)
    {
        try { RemoteChanged?.Invoke(folderId); }
        catch (Exception ex) { _logger.LogDebug("A change listener failed: {Message}", ex.Message); }
    }

    /// <summary>The folders that take other devices' changes (TwoWay, Mirror Download).</summary>
    private void TriggerDownloads(string reason)
    {
        foreach (var worker in _workers.Values)
            if (worker.Folder.Mode != SyncMode.Backup && worker.Folder.Direction != MirrorDirection.Upload) worker.Trigger(reason);
    }

    private async Task OnEventAsync(SyncEvent e, CancellationToken ct)
    {
        try
        {
            switch (e.Name)
            {
                case SyncEvents.DeviceRevoked:
                    // Only a sign-in proves it (and gives the explanation): a refused one stops the agent via Observe. A
                    // reinstall that reclaimed an earlier device signs in as that one instead: its folders are another set.
                    var before = _api.Identity?.DeviceId;
                    await _api.GetTokenAsync(ct, forceRefresh: true);
                    if (_api.Identity?.DeviceId != before)
                    {
                        _logger.LogInformation("This installation is now \"{Name}\" (reclaimed after a reinstall).", _api.Identity?.DeviceName);
                        await ReloadAsync(ct);
                    }
                    break;
                case SyncEvents.ConfigChanged:
                    await ReloadAsync(ct);
                    break;
                case SyncEvents.SyncNow when e.Args.Length > 0 && int.TryParse(e.Args[0]?.ToString(), out var syncId):
                    // Sync now from the web UI: a person's request (the run conditions it ignores come along; an older server
                    // sends none, and then none apply), not awaited here.
                    if (_workers.ContainsKey(syncId))
                    {
                        var ignore = e.Args.Length > 1 ? IgnoredConditions(e.Args[1]) : null;
                        _logger.LogInformation("Sync now requested from the web UI{Honoured}.",
                            ignore is null || ignore == RunConditionsDto.All ? "" : " (some run conditions apply)");
                        _ = RequestRunAsync(syncId, ct: ct, ignore: ignore).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                    break;
                case SyncEvents.CancelRun when e.Args.Length > 0 && int.TryParse(e.Args[0]?.ToString(), out var cancelId):
                    _logger.LogInformation("Stop requested from the web UI: {Result}.", CancelRuns(cancelId) > 0 ? "the run stops" : "nothing was running");
                    break;
                case SyncEvents.FolderChanged when e.Args.Length > 0 && int.TryParse(e.Args[0]?.ToString(), out var folderId):
                    RaiseRemoteChanged(folderId);
                    if (_workers.TryGetValue(folderId, out var worker) && worker.Folder.Mode != SyncMode.Backup
                        && worker.Folder.Direction != MirrorDirection.Upload)
                        worker.Trigger("changed on another device");
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Observe(ex);
            if (_revoked is null) _logger.LogWarning("Handling {Event} failed: {Message}", e.Name, ex.Message);
        }
    }

    /// <summary>The run conditions a web UI's Sync now ignores (<see cref="SyncEvents.SyncNow"/>'s second argument); null: all.</summary>
    internal static RunConditionsDto? IgnoredConditions(object? arg)
    {
        if (arg is RunConditionsDto dto) return dto;
        if (arg is not System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } json) return null;
        bool Flag(string name)
        {
            foreach (var p in json.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value.ValueKind == System.Text.Json.JsonValueKind.True;
            return false;
        }
        return new RunConditionsDto(Flag(nameof(RunConditionsDto.UnmeteredOnly)), Flag(nameof(RunConditionsDto.ChargingOnly)), Flag(nameof(RunConditionsDto.BatteryNotLow)));
    }

    /// <summary>
    /// Tells the server what a folder does now (running, or waiting for its run conditions) for the web UI. Fire and forget:
    /// offline, or an older server without the method, it is only logged.
    /// </summary>
    private void ReportLiveState(int folderId, FolderLiveStateDto state)
    {
        if (_hub is not { State: HubConnectionState.Connected } hub) return;
        _ = Task.Run(async () =>
        {
            try { await hub.InvokeAsync("ReportFolderState", folderId, state, _stop.Token); }
            catch (Exception e) when (e is HubException or InvalidOperationException or IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
            {
                _logger.LogDebug("Could not report a folder's state: {Message}", e.Message);
            }
        });
    }

    /// <summary>After a reconnect: what every folder does now (the server forgot it when the device went offline).</summary>
    private void ReportLiveStates()
    {
        foreach (var worker in _workers.Values)
            if (worker.LiveState() is { IsEmpty: false } state) ReportLiveState(worker.Folder.FolderId, state);
    }

    /// <summary>Fetches the folder list and starts, updates or stops workers to match.</summary>
    public Task ReloadAsync(CancellationToken ct) => ReloadAsync(ct, ConnectLimit);

    private async Task ReloadAsync(CancellationToken ct, TimeSpan timeout)
    {
        await _reloadGate.WaitAsync(ct);
        try
        {
            List<DeviceFolderDto> folders;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try { folders = await _api.GetFoldersAsync(limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Could not fetch folders: the server did not answer within {Seconds:0} seconds.", timeout.TotalSeconds);
                return;
            }
            catch (Exception e) when (e is ApiException or HttpRequestException)
            {
                Observe(e);
                if (_revoked is null) _logger.LogWarning("Could not fetch folders: {Message}", e.Message);
                return;
            }
            var changed = false;

            foreach (var id in _workers.Keys.Except(folders.Select(f => f.FolderId)))
                if (_workers.TryRemove(id, out var gone))
                {
                    _logger.LogInformation("Stopped syncing \"{Name}\".", gone.Folder.Name);
                    await gone.DisposeAsync();
                    changed = true;
                }

            foreach (var folder in folders)
            {
                FolderWorker? previous = null;
                if (_workers.TryGetValue(folder.FolderId, out var existing))
                {
                    if (existing.Folder.Revision == folder.Revision) continue;
                    previous = existing;
                    await existing.DisposeAsync();
                }
                // Keeps the last result, and the requests that were waiting for a run, of the worker it replaces.
                var worker = new FolderWorker(this, folder, _logger, ct, previous);
                changed = true;
                _workers[folder.FolderId] = worker;
                _logger.LogInformation("Syncing \"{Name}\" ({Mode}) at {Path}{Paused}.", folder.Name, folder.Mode, folder.LocalPath,
                    folder.Paused ? " — paused" : "");
                // A new or changed folder runs at once; at the agent's start only with RunAtStart.
                if (RunAtStart || _loaded) worker.Trigger("started");
            }
            _loaded = true;
            EnsureIndexed();
            if (changed) Raise(StatusChanged);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers.Values) await worker.DisposeAsync();
        _workers.Clear();
        if (_hub is { } hub)
        {
            _hub = null; // its Closed event must not connect again
            await hub.DisposeAsync();
        }
        _reloadGate.Dispose();
        _stop.Dispose();
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    private sealed class ForeverRetry : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(context.PreviousRetryCount, 6))));
    }

    /// <summary>Runs one folder: on its interval, on file changes and on triggers; never two runs at once.</summary>
    private sealed class FolderWorker : IAsyncDisposable
    {
        private readonly SyncAgent _agent;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts;
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly Task _loop;
        private readonly LocalWatcher? _watcher;
        private readonly ITimer _debounce;
        private readonly Lock _changesGate = new();
        private readonly ChangeWait _changes;
        private readonly Dictionary<string, DateTimeOffset> _firstSeenChanging = new(StringComparer.Ordinal);
        private DateTimeOffset? _changesWaitingUntil;
        private DateTimeOffset? _reported;
        private string? _lastSnapshot;
        private readonly Lock _requestsGate = new();
        private List<TaskCompletionSource<FolderRunResult>> _requests = [];
        private bool _allowMassDeletionNext;
        private bool _manualNext;
        /// <summary>The run conditions the next run ignores (people's requests; null: none, as for automatic runs).</summary>
        private RunConditionsDto? _ignoreNext;
        /// <summary>The last Sync now that has not gone through yet: what its next run ignores too, and until when (<see cref="IgnoreKept"/>).</summary>
        private volatile KeptIgnore? _kept;

        private volatile StopCause _stopCause;
        private volatile string? _stopWhy;

        private sealed record KeptIgnore(RunConditionsDto Ignore, DateTimeOffset Until);

        /// <summary>The conditions the folder's next run by itself keeps: all of them, but those an unfinished Sync now ignores.</summary>
        private RunConditionsDto? RulesNow => Folder.Conditions?.Without(_kept is { } kept && _agent.Clock.GetUtcNow() < kept.Until ? kept.Ignore : null);
        private readonly ITimer _settle;
        private DateTimeOffset? _runningSince;
        private volatile CancellationTokenSource? _run;
        private volatile string? _waiting;
        /// <summary>Watches the conditions of the run in progress (null: no run, or it keeps none).</summary>
        private volatile RunGuard? _guard;
        private readonly SteadyWait _steady;
        private readonly ITimer _steadyOver;
        /// <summary>What asked for the next run (the first since the last run), for the server's log.</summary>
        private string? _trigger;
        /// <summary>The last run that did not go through, as sent to the server's log.</summary>
        private string? _skipReported;
        private TimeSpan? _nextWait;
        private volatile WorkerActivity _activity;
        private volatile RunProgress? _progress;
        private volatile FolderRunResult? _lastResult;
        private DateTimeOffset? _lastRunAt;
        private DateTimeOffset? _nextRunAt;

        public DeviceFolderDto Folder { get; }

        /// <summary>What the web UI shows of this folder now (<see cref="ReportLiveState"/>).</summary>
        public FolderLiveStateDto LiveState() => new(_runningSince, _waiting);

        public FolderState State()
        {
            DateTimeOffset? changes;
            lock (_changesGate) changes = _changesWaitingUntil;
            return new(Folder, _activity, _progress?.Snapshot(), _lastResult, _lastRunAt, _nextRunAt, _waiting, Folder.Paused ? null : changes);
        }

        /// <summary>The folder's quiet period after local changes (at least a second; the old fixed debounce was 5 s).</summary>
        private TimeSpan Quiet => TimeSpan.FromSeconds(Math.Max(1, Folder.ChangeDelaySeconds));

        /// <summary>
        /// A local file event: the run waits for the quiet period, at most the cap after the first event not synced yet. Raises the
        /// folder's status when changes start waiting or the time they run moves by more than a few seconds (not on every event).
        /// </summary>
        private void FileChanged()
        {
            var now = _agent.Clock.GetUtcNow();
            bool raise;
            DateTimeOffset due;
            lock (_changesGate)
            {
                due = _changes.Record(now);
                raise = _changesWaitingUntil is not { } shown || (due - shown).Duration() > TimeSpan.FromSeconds(5);
                _changesWaitingUntil = due;
                var delay = due - now;
                try { _debounce.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { return; }
            }
            if (!raise) return;
            _agent.RaiseFolder(Folder.FolderId);
            // The server hears of it only when the wait is worth showing (the old 5-second debounce never was), and on big moves.
            if (Quiet >= TimeSpan.FromSeconds(30) && (_reported is not { } told || (due - told).Duration() > TimeSpan.FromSeconds(30)))
            {
                _reported = due;
                _agent.ReportChangesWaiting(Folder.FolderId, due);
            }
        }

        /// <summary>A run starts, whatever started it: the changes that waited are in it. Returns the first of them.</summary>
        private DateTimeOffset? TakeChanges()
        {
            lock (_changesGate)
            {
                try { _debounce.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
                _changesWaitingUntil = null;
                if (_reported is not null)
                {
                    _reported = null;
                    _agent.ReportChangesWaiting(Folder.FolderId, null);
                }
                return _changes.Reset();
            }
        }

        /// <summary>After a run that held back files still changing: when it runs for them (shown as changes waiting).</summary>
        private void ScheduleSettled(DateTimeOffset? settlesAt)
        {
            var now = _agent.Clock.GetUtcNow();
            var at = settlesAt ?? now + _agent.SettleTime;
            var delay = at - now + TimeSpan.FromSeconds(1);
            lock (_changesGate)
            {
                if (_changesWaitingUntil is null || at < _changesWaitingUntil) _changesWaitingUntil = at;
            }
            try { _settle.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>Who stopped the run, when it was not one of its conditions.</summary>
        private string StoppedBy => _stopWhy ?? _stopCause switch
        {
            StopCause.Person => "on request",
            StopCause.Network => "the network went away",
            _ => "the system ended its background work",
        };

        public bool Busy => _activity != WorkerActivity.Idle;

        /// <summary>Stops the run in progress (true when there was one).</summary>
        public bool CancelRun(StopCause cause, string? why = null)
        {
            if (_run is not { } run || run.IsCancellationRequested) return false;
            if (cause == StopCause.Person) _kept = null;
            _stopCause = cause;
            _stopWhy = why;
            try { run.Cancel(); }
            catch (ObjectDisposedException) { return false; }
            return true;
        }

        /// <summary>
        /// The network or the power changed: the run in progress looks at its conditions, and a folder that waits runs if they hold now
        /// (or says what else it waits for).
        /// </summary>
        public void ConditionsChanged()
        {
            _guard?.Look();
            if (_waiting is not { } waiting || _agent.Conditions is not { } probe) return;
            var why = RunConditions.Blocked(RulesNow, RunGuard.ReadOrUnknown(probe));
            if (why is not null) _steady.Broken();
            if (why != waiting) Trigger("conditions hold again");
        }

        /// <summary>
        /// Why a run must wait now, or null. The conditions come first; then, after repeated stops, a run the folder starts by
        /// itself also waits until they have held for a while. One that was asked for (a person, the phone's scheduler) does not.
        /// </summary>
        private string? MustWait(RunConditionsDto? rules, bool requested)
        {
            if (Folder.Paused || _agent.Conditions is not { } probe) return null;
            if (RunConditions.Blocked(rules, RunGuard.ReadOrUnknown(probe)) is { } why)
            {
                _steady.Broken();
                return why;
            }
            if (requested || _steady.Left() is not { Ticks: > 0 } left) return null;
            try { _steadyOver.Change(left, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
            return "Waiting for a steady network and power (they changed several times during the last syncs)";
        }

        /// <summary>A run was stopped by its conditions (<paramref name="why"/>): the folder waits, and starts again once they hold.</summary>
        private void StoppedByConditions(string why)
        {
            _steady.Stopped();
            // Said before the run's end is reported, so the two reports cannot cross. They may hold again already: the trigger looks.
            _waiting = RunConditions.Blocked(RulesNow, RunGuard.ReadOrUnknown(_agent.Conditions!))
                       ?? "Waiting for this folder's conditions to hold again";
            _logger.LogInformation("\"{Name}\": {Why}.", Folder.Name, why);
            Trigger("conditions hold again");
        }

        /// <summary>A run that starts after now; its result.</summary>
        public Task<FolderRunResult> Request(bool allowMassDeletion, bool automatic = false, string? reason = null, RunConditionsDto? ignore = null)
        {
            var request = new TaskCompletionSource<FolderRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_requestsGate)
            {
                if (_cts.IsCancellationRequested)
                {
                    request.TrySetCanceled();
                    return request.Task;
                }
                _requests.Add(request);
                _allowMassDeletionNext |= allowMassDeletion;
                _manualNext |= !automatic;
                if (!automatic) _ignoreNext = RunConditionsDto.Union(_ignoreNext, ignore);
                Trigger(reason ?? (automatic ? "requested" : "sync now"));
            }
            return request.Task;
        }

        private (List<TaskCompletionSource<FolderRunResult>> Requests, bool AllowMassDeletion, bool Manual, RunConditionsDto? Ignore) TakeRequests()
        {
            lock (_requestsGate)
            {
                var taken = (_requests, _allowMassDeletionNext, _manualNext, _ignoreNext);
                _requests = [];
                _allowMassDeletionNext = false;
                _manualNext = false;
                _ignoreNext = null;
                return taken;
            }
        }

        public FolderWorker(SyncAgent agent, DeviceFolderDto folder, ILogger logger, CancellationToken ct, FolderWorker? previous = null)
        {
            _agent = agent;
            Folder = folder;
            _logger = logger;
            if (previous is not null)
            {
                _lastResult = previous._lastResult;
                _lastRunAt = previous._lastRunAt;
                (_requests, _allowMassDeletionNext, _manualNext, _ignoreNext) = previous.TakeRequests();
                _kept = previous._kept;
                if (Interlocked.Exchange(ref previous._resting, null) is { } reason) Trigger(reason);
            }
            _changes = new ChangeWait(Quiet, TimeSpan.FromSeconds(Math.Max(folder.ChangeMaxDelaySeconds, 1)));
            _steady = new SteadyWait(agent.Clock);
            _steadyOver = agent.Clock.CreateTimer(_ => Trigger("conditions hold again"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _settle = agent.Clock.CreateTimer(_ => Trigger("settled"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _debounce = agent.Clock.CreateTimer(_ => Trigger("files changed"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            // Only trees on a file system can be watched (Android's document trees, iOS, photo libraries and address books run in
            // full each time). Every such folder records what changes (task 26: incremental scans); only TwoWay and Mirror Upload
            // folders also run when files change.
            if (!folder.Paused && folder.Kind == FolderKind.Files && WatchablePath(agent, folder.LocalPath) is { } watched)
            {
                _watcher = new LocalWatcher(watched, folder.AllExcludes);
                if (folder.Mode == SyncMode.TwoWay || folder.Mode == SyncMode.Mirror && folder.Direction == MirrorDirection.Upload)
                    _watcher.Changed += FileChanged;
                _watcher.Failed += why => _logger.LogWarning("\"{Name}\": {Why}. It is scanned in full on every run.", folder.Name, why);
                if (_watcher.Changes.Broken is { } broken)
                    _logger.LogWarning("\"{Name}\": {Why}. It is scanned in full on every run.", folder.Name, broken);
            }
            _loop = Task.Run(LoopAsync);
        }

        private static string? WatchablePath(SyncAgent agent, string location)
        {
            try { return agent.LocalTrees.Open(location) is { Watchable: true, FileSystemPath: { } path } && Directory.Exists(path) ? path : null; }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        }

        /// <summary>A trigger that came while the agent rests (<see cref="RestAfterSystemStop"/>).</summary>
        private string? _resting;

        public void Resume()
        {
            if (Interlocked.Exchange(ref _resting, null) is { } reason) Trigger(reason);
        }

        public void Trigger(string reason)
        {
            _logger.LogDebug("\"{Name}\": run requested ({Reason}).", Folder.Name, reason);
            Interlocked.CompareExchange(ref _trigger, reason, null);
            try { _signal.Release(); } catch (SemaphoreFullException) { /* a run is already pending */ }
        }

        private async Task LoopAsync()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Wait for a trigger or the interval (or the next look at the run conditions), whichever comes first.
                    var interval = TimeSpan.FromMinutes(Folder.IntervalMinutes);
                    var wait = _nextWait ?? (_agent.RunOnInterval ? interval : Timeout.InfiniteTimeSpan);
                    _nextWait = null;
                    _nextRunAt = Folder.Paused ? null
                        : wait != Timeout.InfiniteTimeSpan ? DateTimeOffset.UtcNow + wait
                        : (_lastRunAt ?? DateTimeOffset.UtcNow) + interval; // roughly: the system's scheduler decides
                    var signalled = await _signal.WaitAsync(wait, ct);
                    var (requests, allowMassDeletion, manual, ignore) = TakeRequests();
                    var trigger = Interlocked.Exchange(ref _trigger, null) ?? (signalled ? "requested" : "interval");
                    if (_agent._resting && requests.Count == 0)
                    {
                        Volatile.Write(ref _resting, trigger);
                        // Resumed right now: whoever takes the note starts the run.
                        if (_agent._resting || Interlocked.Exchange(ref _resting, null) is null) continue;
                    }

                    // Automatic runs wait for the folder's run conditions; a person's request only for those it does not ignore,
                    // and so do the runs that finish it.
                    if (manual) _kept = ignore is { Any: true } ? new KeptIgnore(ignore, _agent.Clock.GetUtcNow() + IgnoreKept) : null;
                    var rules = RulesNow;
                    if (MustWait(rules, requests.Count > 0) is { } why)
                    {
                        var deferred = new FolderRunResult(Folder.FolderId, Folder.Name, true, why, Skipped: true, Deferred: true, Conditions: true);
                        // To the server's log when the reason is new or something asked for this run (a wake-up, a background
                        // slot), not on every look at the conditions.
                        if (_waiting != why || requests.Count > 0) _ = _agent.Attempts.Report(Folder.FolderId, RunAttemptOutcome.Waiting, why, trigger);
                        if (_waiting != why)
                        {
                            _waiting = why;
                            _logger.LogInformation("\"{Name}\": {Why}.", Folder.Name, why);
                            _agent.RaiseFolder(Folder.FolderId);
                            _agent.ReportLiveState(Folder.FolderId, LiveState());
                        }
                        else if (manual) _logger.LogInformation("\"{Name}\": Sync now waits: {Why}.", Folder.Name, why);
                        foreach (var r in requests) r.TrySetResult(deferred);
                        if (_agent.RunOnInterval) _nextWait = _agent.ConditionsRecheck < interval ? _agent.ConditionsRecheck : interval;
                        continue;
                    }
                    if (_waiting is not null)
                    {
                        _waiting = null;
                        _agent.RaiseFolder(Folder.FolderId);
                        if (Folder.Paused) _agent.ReportLiveState(Folder.FolderId, LiveState()); // a run reports it as it starts
                    }

                    // Whatever started this run, the local changes that waited are in it. A person's run takes every file as it is
                    // now; an automatic one leaves out files changed within the quiet period (at most the cap: see SettleRules).
                    var changedSince = TakeChanges();
                    var settle = new SettleRules(
                        manual || Folder.Mode == SyncMode.Backup ? _agent.SettleTime : Max(_agent.SettleTime, Quiet),
                        manual ? null : _changes.Cap, _firstSeenChanging, changedSince);

                    // What changed locally since the last run (task 26): null without a watcher, a full scan when it cannot be trusted.
                    var fullDue = Folder.Paused ? null : FullRescanDue();
                    var localChanges = Folder.Paused ? null : _watcher?.Changes.Take(fullDue) is { } taken ? taken with { BaseSnapshot = _lastSnapshot } : null;

                    FolderRunResult result;
                    var name = Folder.Name;
                    var progress = new RunProgress { Log = line => _logger.LogInformation("\"{Name}\": {Step}", name, line) };
                    if (!Folder.Paused) progress.Step(fullDue is not null ? $"Starting (full rescan: {fullDue})" : "Starting");
                    _progress = progress;
                    _nextRunAt = null;
                    _activity = Folder.Paused ? WorkerActivity.Idle : Folder.Mode == SyncMode.Backup ? WorkerActivity.BackingUp : WorkerActivity.Syncing;
                    _agent.RaiseFolder(Folder.FolderId);
                    using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var guard = !Folder.Paused && rules is { Any: true } && _agent.Conditions is { } watched
                        ? new RunGuard(rules, watched, _agent.Clock, run, _agent.NetworkRecheck)
                        : null;
                    _stopCause = StopCause.Person;
                    _stopWhy = null;
                    _run = run;
                    _guard = guard;
                    if (!Folder.Paused)
                    {
                        _runningSince = _agent.Clock.GetUtcNow();
                        _agent.ReportLiveState(Folder.FolderId, LiveState());
                    }
                    try
                    {
                        result = await _agent.RunFolderAsync(Folder, run.Token, progress, allowMassDeletion ? true : null, settle, localChanges, fullDue, trigger, guard);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && run.IsCancellationRequested)
                    {
                        // Stopped by CancelRun (the person, or the system ending background work): not a failure, not
                        // reported; interrupted transfers continue on the next run. Or by its guard: a condition was lost, and the
                        // folder waits for it. Android's scheduler may have noticed a lost network first: the same then.
                        guard?.Look();
                        // Between two networks there is none for a moment: see which one comes (mobile data: the run waits for Wi-Fi).
                        for (var i = 0; _stopCause == StopCause.Network && i < 20 && guard is { Lost: null }; i++)
                        {
                            await Task.Delay(250, ct);
                            guard.Look();
                        }
                        var lost = guard?.Lost;
                        result = new FolderRunResult(Folder.FolderId, Folder.Name, true, lost ?? $"Stopped: {StoppedBy}; it continues on the next run ({progress.Reached()})",
                            Skipped: true, Deferred: true, Conditions: lost is not null);
                        if (lost is not null) StoppedByConditions(lost);
                    }
                    catch (Exception e)
                    {
                        if (localChanges is not null) _watcher!.Changes.Restore(localChanges);
                        foreach (var r in requests)
                            if (e is OperationCanceledException) r.TrySetCanceled();
                            else r.TrySetException(e);
                        throw;
                    }
                    finally
                    {
                        progress.Finish();
                        _run = null;
                        _guard = null;
                        _activity = WorkerActivity.Idle;
                        _progress = null;
                        if (_runningSince is not null)
                        {
                            _runningSince = null;
                            _agent.ReportLiveState(Folder.FolderId, LiveState());
                        }
                    }
                    if (localChanges is not null)
                    {
                        // A run that went through hands on only what it could not finish; any other counts as not having happened.
                        if (result.Retry is { } retry) _watcher!.Changes.Carry(retry);
                        else _watcher!.Changes.Restore(localChanges);
                        if (result.NextFull is { } nextFull) _watcher.Changes.Lost(nextFull);
                    }
                    if (result is { Ok: true, Skipped: false }) _kept = null; // the Sync now went through
                    if (result.Snapshot is { } snapshotId) _lastSnapshot = snapshotId;
                    // The schedule counts from the first run that went through, then from each due full rescan that did.
                    if (result.Retry is not null && (_fullRescans is null || fullDue is not null)) ScheduleFullRescan();
                    _lastResult = result;
                    _lastRunAt = DateTimeOffset.UtcNow;
                    // Runs that went through were reported with their result; the others go to the server's log here.
                    // A retry that ends the same way (another device still holds the folder) is not sent again unless asked for.
                    if (result.Skipped && !Folder.Paused && (requests.Count > 0 || result.Message != _skipReported))
                        _ = _agent.Attempts.Report(Folder.FolderId, result.Deferred ? RunAttemptOutcome.Stopped : RunAttemptOutcome.Skipped, result.Message, trigger);
                    _skipReported = result.Skipped ? result.Message : null;
                    foreach (var r in requests) r.TrySetResult(result);
                    _agent.RaiseFolder(Folder.FolderId);
                    var scan = result.Scan is { } how ? $" [{how}{(result.RemoteScan is { } remoteHow ? $"; {remoteHow}" : "")}]" : "";
                    if (result.Deferred) _logger.LogInformation("\"{Name}\": {Message}.", Folder.Name, result.Message);
                    else if (result.Skipped) _logger.LogDebug("\"{Name}\": {Message}.", Folder.Name, result.Message);
                    else if (result.Ok) _logger.LogInformation("\"{Name}\": {Message}.{Scan}", Folder.Name, result.Message, scan);
                    else _logger.LogWarning("\"{Name}\" failed: {Message}{Scan}", Folder.Name, result.Message, scan);
                    if (result.Unsettled > 0) ScheduleSettled(result.SettlesAt);
                    if (result.Deferred) continue;
                    if (result.Skipped && !Folder.Paused)
                    {
                        _nextRunAt = DateTimeOffset.UtcNow.AddSeconds(30);
                        await Task.Delay(TimeSpan.FromSeconds(30), ct); // busy elsewhere: try again soon
                        Trigger("retry");
                    }
                    else if (!result.Skipped)
                    {
                        List<(MaintenanceKind Kind, MaintenanceOutcome Outcome)> maintained;
                        _activity = WorkerActivity.Maintenance;
                        // A prune or a check reads a lot: it keeps the run's conditions too.
                        var stopped = false;
                        _guard = guard;
                        try { maintained = await _agent.RunDueMaintenanceAsync(Folder, guard is null ? ct : run.Token, guard); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && run.IsCancellationRequested)
                        {
                            // The server offers the job again at the next run.
                            stopped = true;
                            if (guard?.Lost is { } lost) StoppedByConditions(lost);
                            _agent.ReportLiveState(Folder.FolderId, LiveState());
                            maintained = [];
                            _agent.RaiseFolder(Folder.FolderId);
                        }
                        finally
                        {
                            _guard = null;
                            _activity = WorkerActivity.Idle;
                        }
                        if (result.Ok && !stopped) _steady.WentThrough();
                        if (maintained.Count > 0) _agent.RaiseFolder(Folder.FolderId);
                        foreach (var (kind, outcome) in maintained)
                        {
                            var what = kind == MaintenanceKind.Prune ? "prune" : "check";
                            if (outcome.Busy) _logger.LogInformation("\"{Name}\": {What} postponed: {Message}", Folder.Name, what, outcome.Message);
                            else if (outcome.Ok) _logger.LogInformation("\"{Name}\": {What}: {Message}.", Folder.Name, what, outcome.Message);
                            else _logger.LogWarning("\"{Name}\": {What} failed: {Message}", Folder.Name, what, outcome.Message);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "\"{Name}\": unexpected error.", Folder.Name);
                    await Task.Delay(TimeSpan.FromMinutes(1), ct).ContinueWith(_ => { });
                }
            }
        }

        private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

        private FullRescanSchedule? _fullRescans;

        private void ScheduleFullRescan() =>
            (_fullRescans ??= new FullRescanSchedule(Folder.FullRescanHours, _agent.Clock, _agent.FullRescanConditions, _agent.Conditions)).Done();

        /// <summary>When the full-rescan schedule asks for a full scan now (and the device's conditions for one hold), why.</summary>
        private string? FullRescanDue()
        {
            if (_fullRescans is not { } schedule) return null; // no full scan went through yet: the first one is full anyway
            var due = schedule.Due(out var postponed);
            if (postponed is not null)
                _logger.LogInformation("\"{Name}\": the full rescan waits ({Why}); runs follow the recorded changes until then.", Folder.Name, postponed);
            return due;
        }

        public async ValueTask DisposeAsync()
        {
            lock (_requestsGate) _cts.Cancel();
            _watcher?.Dispose();
            await _debounce.DisposeAsync();
            await _settle.DisposeAsync();
            await _steadyOver.DisposeAsync();
            try { await _loop; } catch (OperationCanceledException) { }
            // Requests nobody took over (see the constructor's previous) end here.
            foreach (var r in TakeRequests().Requests) r.TrySetCanceled();
            _cts.Dispose();
            _signal.Dispose();
        }
    }
}
