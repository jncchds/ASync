using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ASync.Agent.Control;
using ASync.App.Android;
using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.Contracts;

namespace ASync.App.Tests;

/// <summary>
/// An agent the test drives: it answers requests from fields, records them, and streams the events the test pushes.
/// <see cref="Available"/> false makes <see cref="ConnectAsync"/> find no agent; <see cref="Stop"/> ends the stream.
/// </summary>
internal sealed class FakeAgent : IAgentConnector, IAgentSession
{
    private Channel<ControlEvent> _events = Channel.CreateUnbounded<ControlEvent>();

    public bool Available { get; set; } = true;
    public int Connects { get; private set; }
    public CallLog<string> Calls { get; } = new();
    public string? LastSecret { get; private set; }
    public Func<int?, List<FolderRunDto>> SyncResult { get; set; } = id => [new FolderRunDto(id ?? 1, "Docs", true, "2 up, 0 down, 0 deleted", false, DateTimeOffset.UtcNow)];
    public Exception? Fail { get; set; }
    public PendingEnrollmentDto Pending { get; set; } =
        new("https://sync.example.com", "laptop", "ABCD-EFGH", "https://sync.example.com/devices/approve?code=ABCD-EFGH", DateTimeOffset.UtcNow.AddMinutes(15));

    public AgentStatusDto Status { get; set; } = Statuses.Connected();

    public HelloDto Hello => new(ControlProtocol.Version, "9.9.9", 4242, AgentMode.Service, "/cfg");

    public Task<IAgentSession?> ConnectAsync(CancellationToken ct)
    {
        if (!Available) return Task.FromResult<IAgentSession?>(null);
        Connects++;
        _events = Channel.CreateUnbounded<ControlEvent>();
        _events.Writer.TryWrite(new ControlEvent { Kind = ControlEventKinds.Status, Status = Status });
        return Task.FromResult<IAgentSession?>(this);
    }

    public void Push(ControlEvent e) => _events.Writer.TryWrite(e);
    public void PushStatus(AgentStatusDto status) => Push(new ControlEvent { Kind = ControlEventKinds.Status, Status = Status = status });
    public void PushFolder(FolderStatusDto folder) => Push(new ControlEvent { Kind = ControlEventKinds.Folder, Folder = folder });
    public void PushRun(FolderStatusDto folder) => Push(new ControlEvent { Kind = ControlEventKinds.RunFinished, Folder = folder, Result = folder.LastResult });

    /// <summary>The agent stops: the event stream ends.</summary>
    public void Stop()
    {
        Available = false;
        _events.Writer.TryComplete();
    }

    public async IAsyncEnumerable<ControlEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var e in _events.Reader.ReadAllAsync(ct)) yield return e;
    }

    private Task<T> Answer<T>(string call, T value)
    {
        Calls.Add(call);
        return Fail is { } e ? Task.FromException<T>(e) : Task.FromResult(value);
    }

    public Task<AgentStatusDto> StatusAsync(CancellationToken ct) => Answer("status", Status);
    /// <summary>What the last <c>sync</c> ignored of the run conditions (null: all).</summary>
    public RunConditionsDto? LastIgnore { get; private set; }

    public Task<List<FolderRunDto>> SyncAsync(int? folderId, CancellationToken ct, RunConditionsDto? ignore = null)
    {
        LastIgnore = ignore;
        return Answer($"sync {folderId?.ToString() ?? "all"}", SyncResult(folderId));
    }
    public Task<string> SetPausedAsync(int folderId, bool paused, CancellationToken ct) =>
        Answer($"{(paused ? "pause" : "resume")} {folderId}", $"folder {folderId} {(paused ? "paused" : "resumed")}");
    public Task<string> SetPathAsync(int folderId, string path, CancellationToken ct) => Answer($"set-path {folderId} {path}", $"now at {path}");

    public Task<string> UnlockAsync(int folderId, string secret, CancellationToken ct)
    {
        LastSecret = secret;
        return Answer($"unlock {folderId}", "unlocked");
    }

    public Task<AgentStatusDto> EnrollAsync(string server, string code, string name, DevicePlatform platform, CancellationToken ct) =>
        Answer($"enroll {server} {code} {name} {platform}", Statuses.Connected());

    public Task<PendingEnrollmentDto> StartDeviceCodeAsync(string server, string name, DevicePlatform platform, CancellationToken ct) =>
        Answer($"device-code {server} {name} {platform}", Pending);

    public Task<string> ForgetAsync(CancellationToken ct) => Answer("forget", "Signed out.");

    public RunConditionsDto? LastConditions { get; private set; }

    public Task<string> SetConditionsAsync(int folderId, RunConditionsDto conditions, CancellationToken ct)
    {
        LastConditions = conditions;
        return Answer($"set-conditions {folderId}", "conditions saved");
    }

    public Task<string> CancelAsync(int? folderId, CancellationToken ct) => Answer($"cancel {folderId?.ToString() ?? "all"}", "stopped");

    public Task<string> SetBrowsingAsync(bool enabled, CancellationToken ct) =>
        Answer($"set-browsing {(enabled ? "on" : "off")}", enabled ? "browsing allowed" : "browsing off");

    public Task<string> InitEncryptionAsync(int folderId, string passphrase, CancellationToken ct)
    {
        LastSecret = passphrase;
        return Answer($"init-encryption {folderId}", "ABCD-EFGH-JKMN-PQRS");
    }

    /// <summary>What <c>folder-options</c> answers.</summary>
    public DeviceFolderOptionsDto FolderOptions { get; set; } = new(true, null,
        [new DeviceStorageOptionDto(7, "NAS", StorageBackendType.Sftp, false), new DeviceStorageOptionDto(8, "Server disk", StorageBackendType.Local, true)],
        [new DeviceJoinableFolderDto(5, "Photos", SyncMode.TwoWay, FolderEncryption.Transport, FolderKind.Files, "NAS", "photos", true, ["laptop"]),
         new DeviceJoinableFolderDto(6, "Music", SyncMode.Mirror, FolderEncryption.Transport, FolderKind.Files, "NAS", "music", true, []),
         new DeviceJoinableFolderDto(9, "Vault", SyncMode.Backup, FolderEncryption.EndToEnd, FolderKind.Files, "NAS", "vault", true, ["laptop"])]);

    public DeviceCreateFolderRequest? LastCreate { get; private set; }
    public string? CreatedRecoveryKey { get; set; }
    /// <summary>The error create-folder and join-folder answer (null: they succeed).</summary>
    public Exception? AddFails { get; set; }

    public Task<DeviceFolderOptionsDto> FolderOptionsAsync(CancellationToken ct) => Answer("folder-options", FolderOptions);

    public Task<FolderAddedDto> CreateFolderAsync(DeviceCreateFolderRequest request, CancellationToken ct)
    {
        LastCreate = request;
        if (AddFails is { } e) { Calls.Add("create-folder"); return Task.FromException<FolderAddedDto>(e); }
        return Answer($"create-folder {request.Folder.Name} {request.Folder.Mode} {request.Folder.Encryption} {request.Folder.StorageBackendId} {request.Folder.RootPath} " +
                      $"{request.Folder.IntervalMinutes} {request.LocalPath} {request.Direction?.ToString() ?? "-"}",
            new FolderAddedDto(42, $"\"{request.Folder.Name}\" was created.", CreatedRecoveryKey));
    }

    public Task<FolderAddedDto> JoinFolderAsync(int folderId, string path, MirrorDirection? direction, string[]? excludes, CancellationToken ct)
    {
        if (AddFails is { } e) { Calls.Add("join-folder"); return Task.FromException<FolderAddedDto>(e); }
        LastJoinExcludes = excludes;
        return Answer($"join-folder {folderId} {path} {direction?.ToString() ?? "-"}", new FolderAddedDto(folderId, "joined"));
    }

    /// <summary>The excludes of the last <c>join-folder</c>.</summary>
    public string[]? LastJoinExcludes { get; private set; }

    /// <summary>The excludes of the last <c>set-excludes</c>.</summary>
    public string[]? LastExcludes { get; private set; }

    public Task<string> SetExcludesAsync(int folderId, string[] excludes, CancellationToken ct)
    {
        LastExcludes = excludes;
        return Answer($"set-excludes {folderId} {excludes.Length}", "ignored");
    }

    public Task<string> LeaveFolderAsync(int folderId, CancellationToken ct) => Answer($"leave-folder {folderId}", "left");

    /// <summary>The agent's log lines the Log page reads (the real in-memory log, so paging and filters behave).</summary>
    public ASync.Agent.ActivityLog Log { get; } = new();
    public List<LogQueryDto> LogQueries { get; } = [];

    public Task<LogPageDto> LogsAsync(LogQueryDto query, CancellationToken ct)
    {
        lock (LogQueries) LogQueries.Add(query);
        return Fail is { } e ? Task.FromException<LogPageDto>(e) : Task.FromResult(Log.Query(query));
    }

    public CallLog<LogSeverity[]> LogFiles { get; } = new();

    public Task<DeviceLogReply> LogFileAsync(DeviceLogRequest request, CancellationToken ct)
    {
        LogFiles.Add(request.Levels);
        return Fail is { } e ? Task.FromException<DeviceLogReply>(e) : Task.FromResult(new ASync.Agent.LogExport(null, Log, "1.2.3").Read(request.Levels));
    }

    // ── Photos ──────────────────────────────────────────────────────

    /// <summary>What <c>media-library</c> answers.</summary>
    public MediaLibraryDto MediaLibrary { get; set; } = new(MediaAccess.Full,
        [new MediaAlbumDto("cam", "Camera", 120, 4), new MediaAlbumDto("shots", "Screenshots", 30, 0), new MediaAlbumDto("trip", "Trip 2026", 55, 2)], 205, 6);

    public MediaSelectionDto? LastMedia { get; private set; }

    public Task<MediaLibraryDto> MediaLibraryAsync(CancellationToken ct) => Answer("media-library", MediaLibrary);

    public Task<string> SetMediaAsync(int folderId, MediaSelectionDto media, CancellationToken ct)
    {
        LastMedia = media;
        return Answer($"set-media {folderId} {media.Describe()}", $"now backs up {media.Describe()}");
    }

    public Task<FolderAddedDto> JoinPhotosAsync(int folderId, MediaSelectionDto media, CancellationToken ct)
    {
        LastMedia = media;
        return Answer($"join-photos {folderId} {media.Describe()}", new FolderAddedDto(folderId, "joined the photos"));
    }

    public List<MediaSnapshotDto> MediaSnapshots { get; set; } =
    [
        new("0190aaaa000070008000000000000003", "00000003", DateTimeOffset.UtcNow.AddHours(-1), "pixel", true, 8),
        new("0190aaaa000070008000000000000002", "00000002", DateTimeOffset.UtcNow.AddDays(-1), "tablet", false, 6),
    ];

    public Task<List<MediaSnapshotDto>> MediaSnapshotsAsync(int folderId, CancellationToken ct) => Answer($"media-snapshots {folderId}", MediaSnapshots);

    public Task<string> RestoreMediaAsync(int folderId, string? snapshot, CancellationToken ct) =>
        Answer($"restore-media {folderId} {snapshot ?? "newest"}", "Restoring…");

    // ── Contacts and calendars ──────────────────────────────────────

    public CollectionListDto Contacts { get; set; } = new(FolderKind.Contacts, MediaAccess.Full,
        [new CollectionDto("com.google:alice@gmail.com", "alice@gmail.com", 300, "Google"), new CollectionDto("local", "Phone", 12, "Phone"),
         new CollectionDto("sim", "SIM", 3, "SIM")], 315, CanWrite: false);

    public CollectionListDto Calendars { get; set; } = new(FolderKind.Calendars, MediaAccess.Full,
        [new CollectionDto("4", "Work", 120, "alice@gmail.com", "#3366cc"), new CollectionDto("5", "Family", 40, "alice@gmail.com", "#33aa55"),
         new CollectionDto("6", "Holidays in Ukraine", 30, "alice@gmail.com", "#aa3355", ReadOnly: true)], 190, CanWrite: false);

    public CollectionSelectionDto? LastCollections { get; private set; }

    public Task<CollectionListDto> CollectionListAsync(FolderKind kind, CancellationToken ct) =>
        Answer($"collection-list {kind}", kind == FolderKind.Contacts ? Contacts : Calendars);

    public Task<string> SetCollectionsAsync(int folderId, CollectionSelectionDto collections, CancellationToken ct)
    {
        LastCollections = collections;
        return Answer($"set-collections {folderId}", "saved");
    }

    public Task<FolderAddedDto> JoinCollectionsAsync(int folderId, CollectionSelectionDto collections, CancellationToken ct)
    {
        LastCollections = collections;
        return Answer($"join-collections {folderId}", new FolderAddedDto(folderId, "joined"));
    }

    public Task<List<MediaSnapshotDto>> CollectionSnapshotsAsync(int folderId, CancellationToken ct) => Answer($"collection-snapshots {folderId}", MediaSnapshots);

    public Task<string> RestoreCollectionsAsync(int folderId, string? snapshot, string? target, CancellationToken ct) =>
        Answer($"restore-collections {folderId} {snapshot ?? "newest"} {target ?? "original"}", "Restoring…");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A phone's photo permission: <see cref="Request"/> grants <see cref="Grants"/> and says so.</summary>
internal sealed class FakePhotos : IPhotoAccess
{
    public CallLog<string> Calls { get; } = new();
    public MediaAccess Access { get; set; } = MediaAccess.None;
    public bool HasLocation { get; set; }
    public bool OffersPartial { get; set; } = true;
    public MediaAccess Grants { get; set; } = MediaAccess.Full;
    public event Action? Changed;

    public void Request()
    {
        Calls.Add("request");
        Access = Grants;
        HasLocation = Grants == MediaAccess.Full;
        Changed?.Invoke();
    }

    public void OpenSettings() => Calls.Add("settings");

    /// <summary>iOS's words, its limited-library picker and the iCloud switch when set.</summary>
    public PhotoTexts Texts { get; set; } = AndroidTexts.Photos;
    public bool CanChooseMore { get; set; }
    public void ChooseMore() => Calls.Add("choose-more");
    public bool OffersCloudDownloads { get; set; }
    public bool CloudDownloads { get; set; }
}

/// <summary>A phone's contacts or calendar permission: <see cref="Request"/> and <see cref="RequestWrite"/> grant and say so.</summary>
internal sealed class FakeCollectionAccess(FolderKind kind) : ICollectionAccess
{
    public CallLog<string> Calls { get; } = new();
    public FolderKind Kind { get; } = kind;
    public MediaAccess Access { get; set; } = MediaAccess.None;
    public bool CanWrite { get; set; }
    /// <summary>Whether <see cref="RequestWrite"/> grants (false: the person refuses).</summary>
    public bool GrantsWrite { get; set; } = true;
    public event Action? Changed;

    public void Request()
    {
        Calls.Add("read");
        Access = MediaAccess.Full;
        Changed?.Invoke();
    }

    public void RequestWrite()
    {
        Calls.Add("write");
        CanWrite = GrantsWrite;
        Changed?.Invoke();
    }

    public void OpenSettings() => Calls.Add("settings");

    public bool AsksWriteSeparately { get; set; } = true;

    /// <summary>The permission changed in the system settings.</summary>
    public void RaiseChanged() => Changed?.Invoke();
}

/// <summary>A permission switch (notifications, the local network…): <see cref="Request"/> grants (or not: <see cref="Grants"/>) and says so.</summary>
internal sealed class FakeSwitch : IPermissionSwitch
{
    public CallLog<string> Calls { get; } = new();
    public bool Allowed { get; set; }
    public bool Grants { get; set; } = true;
    public event Action? Changed;

    public void Request()
    {
        Calls.Add("request");
        Allowed = Grants;
        Changed?.Invoke();
    }

    public void OpenSettings() => Calls.Add("settings");

    /// <summary>Changed in the system settings.</summary>
    public void RaiseChanged() => Changed?.Invoke();
}

internal sealed class FakeService : IAgentServiceManager
{
    public AgentServiceState State { get; set; } = AgentServiceState.NotInstalled;
    public CallLog<string> Calls { get; } = new();
    public Action? OnInstall { get; set; }

    public Task<AgentServiceState> GetStateAsync(CancellationToken ct) => Task.FromResult(State);

    public Task<string> InstallAndStartAsync(CancellationToken ct)
    {
        Calls.Add("install");
        OnInstall?.Invoke();
        return Task.FromResult("installed");
    }

    public Task<string> StartAsync(CancellationToken ct)
    {
        Calls.Add("start");
        OnInstall?.Invoke();
        return Task.FromResult("started");
    }

    public Task<string> StopAsync(CancellationToken ct)
    {
        Calls.Add("stop");
        return Task.FromResult("stopped");
    }
}

internal sealed class FakePlatform : IPlatformServices
{
    public string MachineName => "test-host";
    public DevicePlatform Platform { get; set; } = DevicePlatform.Linux;
    public string AppVersion => "1.2.3";
    public CallLog<string> Opened { get; } = new();
    public CallLog<(string Title, string Message)> Notifications { get; } = new();
    public CallLog<ThemeChoice> Themes { get; } = new();
    public string? NextPick { get; set; }
    public bool StartAtLogin { get; set; }

    public Task OpenUrlAsync(string url)
    {
        Opened.Add(url);
        return Task.CompletedTask;
    }

    public Task OpenFolderAsync(string path)
    {
        Opened.Add("folder " + path);
        return Task.CompletedTask;
    }

    public CallLog<(string Name, string Text)> Shared { get; } = new();
    public bool ShareCancelled { get; set; }

    public Task<bool> ShareTextAsync(string fileName, string text)
    {
        Shared.Add((fileName, text));
        return Task.FromResult(!ShareCancelled);
    }

    public Task<string?> PickFolderAsync(string title, string? startAt) => Task.FromResult(NextPick);
    public void Notify(string title, string message) => Notifications.Add((title, message));
    public void ApplyTheme(ThemeChoice theme) => Themes.Add(theme);
    public bool SupportsStartAtLogin => true;
    public bool IsStartAtLoginEnabled() => StartAtLogin;
    public void SetStartAtLogin(bool enabled) => StartAtLogin = enabled;

    /// <summary>A phone-like platform: a camera to scan with, and content URIs shown by name.</summary>
    public bool Phone { get; set; }
    public string? NextScan { get; set; }
    public bool SupportsBlankScreen => Phone;
    public CallLog<string> BlankScreens { get; } = new();
    public void ShowBlankScreen(string hint) => BlankScreens.Add(hint);
    public bool CanScanQrCode => Phone;
    public Task<string?> ScanQrCodeAsync() => Task.FromResult(NextScan);
    public string DisplayPath(string location) => Phone && location.StartsWith("content://", StringComparison.Ordinal) ? "Internal storage › " + location.Split("%3A")[^1] : location;
    public string DeviceNoun => Phone ? "phone" : "computer";
    public bool OffersWebUi => !Phone;

    /// <summary>Set for a phone with background services (the battery prompt, wake-ups, the reminder).</summary>
    public FakeBackground? BackgroundServices { get; set; }
    public IBackgroundServices? Background => BackgroundServices;
    public string? ConditionsNote => Phone ? null : "This computer cannot tell metered networks apart.";
    public string? FilesLocationNote { get; set; }

    /// <summary>Set for a phone with All files access (real paths in a temporary directory standing for the volumes).</summary>
    public FakeStorage? StorageAccess { get; set; }
    public IStorageAccess? Storage => StorageAccess;

    /// <summary>Set for a phone with a photo library.</summary>
    public FakePhotos? PhotoAccess { get; set; }
    public IPhotoAccess? Photos => PhotoAccess;

    /// <summary>Set for a phone with contacts and calendars.</summary>
    public FakeCollectionAccess? ContactsAccess { get; set; }
    public FakeCollectionAccess? CalendarsAccess { get; set; }
    public ICollectionAccess? Contacts => ContactsAccess;
    public ICollectionAccess? Calendars => CalendarsAccess;

    /// <summary>The phone's other permission switches (Android's notifications, iOS's local network…).</summary>
    public List<SystemPermission> Switches { get; } = [];
    public IReadOnlyList<SystemPermission> SystemPermissions => Switches;
}

/// <summary>A phone's shared storage: volumes are directories of a test's temporary directory.</summary>
internal sealed class FakeStorage(params StorageVolumeInfo[] volumes) : IStorageAccess
{
    public CallLog<string> Calls { get; } = new();
    public bool HasAllFilesAccess { get; set; }
    public List<RawVolume> Raw { get; } = [];
    public event Action? Changed;

    public void RequestAllFilesAccess() => Calls.Add("request");
    public IReadOnlyList<StorageVolumeInfo> Volumes() => volumes;
    public string? RealPathOf(string location) => PhoneStorage.RealPathOf(location, volumes, Raw);
    public void ReleaseTree(string location)
    {
        if (location.StartsWith("content://", StringComparison.Ordinal)) Calls.Add("release " + location);
    }

    public string? Check(string path, IReadOnlyList<StorageVolumeInfo> volumes) => PhoneStorage.Check(path, volumes);
    public bool IsUnreachable(string path, IReadOnlyList<StorageVolumeInfo> volumes) => PhoneStorage.IsUnreachable(path, volumes);
    public string UnreachableNote => PhoneStorage.UnreachableNote;
    public string? UnlistedNote(string location) => location.StartsWith("content://", StringComparison.Ordinal) ? PhoneStorage.TreeNote : null;
    public void RaiseChanged() => Changed?.Invoke();
}

/// <summary>A phone's background side the test drives (Android's battery exemption, UnifiedPush, the reminder).</summary>
internal sealed class FakeBackground : IBackgroundServices
{
    public CallLog<string> Calls { get; } = new();
    public bool IsIgnoringBatteryOptimizations { get; set; }
    public string? VendorHint { get; set; } = "Xiaomi: also allow Autostart.";
    public List<PushDistributor> Installed { get; set; } = [new("io.heckel.ntfy", "ntfy")];
    public PushState Push { get; set; } = PushState.None;
    public int ReminderDays { get; set; } = 3;
    public event Action? Changed;
    /// <summary>iOS's words and its system push instead of Android's.</summary>
    public BackgroundTexts Texts { get; set; } = AndroidTexts.Background;
    public string? RestrictionText { get; set; }
    public bool UsesDistributors { get; set; } = true;
    public string? PushStatusText { get; set; }
    public bool? WakeOnMove { get; set; }
    public string? WakeOnMoveProblem { get; set; }

    public void SetWakeOnMove(bool on)
    {
        Calls.Add("move " + on);
        WakeOnMove = on;
    }

    public void RequestIgnoreBatteryOptimizations() => Calls.Add("battery");
    public void OpenBatterySettings() => Calls.Add("battery-settings");
    public IReadOnlyList<PushDistributor> Distributors() => Installed;

    public void RegisterPush(string distributorId)
    {
        Calls.Add("register " + distributorId);
        Push = new PushState(distributorId, "ntfy", false, false, null);
    }

    public void UnregisterPush()
    {
        Calls.Add("unregister");
        Push = PushState.None;
    }

    public void RaiseChanged() => Changed?.Invoke();
}

internal sealed class MemorySettings : ISettingsStore
{
    public AppSettings Settings { get; set; } = new();
    public AppSettings Load() => Settings;
    public void Save(AppSettings settings) => Settings = settings;
}

internal static class Fakes
{
    /// <summary>Picks an entry of a folder card's ⋯ menu, as a click on it does.</summary>
    public static void More(FolderViewModel folder, string label)
    {
        var action = folder.MoreActions.Single(a => a.Label == label);
        Assert.True(action.Command.CanExecute(null), $"{label} is disabled");
        action.Command.Execute(null);
    }
}

internal static class Statuses
{
    public static FolderStatusDto Photos(int id = 3, string name = "Photos", MediaSelectionDto? media = null, MediaCountsDto? counts = null) => new()
    {
        FolderId = id, Name = name, Mode = SyncMode.Backup, Encryption = FolderEncryption.Transport, Kind = FolderKind.Photos, LocalPath = "",
        Media = media ?? MediaSelectionDto.Everything, MediaCounts = counts, IntervalMinutes = 60, Activity = FolderActivity.Idle,
        NextRunAt = DateTimeOffset.UtcNow.AddMinutes(30),
    };

    public static FolderStatusDto Collection(FolderKind kind, int id = 5, string? name = null, CollectionSelectionDto? selection = null,
        CollectionCountsDto? counts = null) => new()
    {
        FolderId = id, Name = name ?? kind.ToString(), Mode = SyncMode.Backup, Encryption = FolderEncryption.Transport, Kind = kind, LocalPath = "",
        Collections = selection ?? CollectionSelectionDto.Everything, CollectionCounts = counts, IntervalMinutes = 60, Activity = FolderActivity.Idle,
        NextRunAt = DateTimeOffset.UtcNow.AddMinutes(30),
    };

    public static FolderStatusDto Folder(int id = 1, string name = "Docs", string path = "/home/alice/Docs") => new()
    {
        FolderId = id, Name = name, Mode = SyncMode.TwoWay, Encryption = FolderEncryption.Transport, LocalPath = path, IntervalMinutes = 15,
        Activity = FolderActivity.Idle, NextRunAt = DateTimeOffset.UtcNow.AddMinutes(10),
    };

    public static AgentStatusDto Connected(params FolderStatusDto[] folders) => new()
    {
        State = AgentState.Connected, AgentVersion = "9.9.9", Mode = AgentMode.Service, ProcessId = 4242, StartedAt = DateTimeOffset.UtcNow,
        Device = new DeviceInfoDto(Guid.NewGuid(), "laptop", "alice", "https://sync.example.com"),
        Folders = [.. folders],
    };

    public static AgentStatusDto NotEnrolled() => new() { State = AgentState.NotEnrolled, AgentVersion = "9.9.9", Mode = AgentMode.Service };
}

/// <summary>A shell on fakes, started, plus a way to wait for what its loop does.</summary>
internal sealed class ShellFixture : IAsyncDisposable
{
    public FakeAgent Agent { get; } = new();
    public FakeService Service { get; } = new();
    public FakePlatform Platform { get; } = new();
    public MemorySettings Settings { get; } = new();
    /// <summary>The release feed; null: the app does not update itself.</summary>
    public IUpdateService? Updates { get; set; }
    public ShellViewModel Shell { get; private set; } = null!;

    public ShellFixture Start(AgentStatusDto? status = null)
    {
        if (status is not null) Agent.Status = status;
        Shell = new ShellViewModel(Agent, Service, Platform, Settings, updates: Updates) { RetryInterval = TimeSpan.FromMilliseconds(50) };
        Shell.Updates.InitialDelay = TimeSpan.Zero;
        Shell.Start();
        return this;
    }

    /// <summary>Starts the shell and waits for its first status.</summary>
    public async Task<ShellFixture> StartAndWait(AgentStatusDto status)
    {
        Start(status);
        await Until(() => Shell.Status is not null, "the first status");
        return this;
    }

    public static async Task Until(Func<bool> condition, string what = "condition")
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(10);
        }
    }

    public ValueTask DisposeAsync() => Shell.DisposeAsync();
}
