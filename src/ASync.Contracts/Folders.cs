namespace ASync.Contracts;

/// <summary>Which way a Mirror folder copies, seen from the device.</summary>
public enum MirrorDirection
{
    /// <summary>The device's folder is the original; storage becomes a copy of it.</summary>
    Upload,
    /// <summary>Storage is the original; the device's folder becomes a copy of it.</summary>
    Download,
}

/// <summary>Which snapshots a Backup folder keeps (see the engine's RetentionPolicy). All zero/null = keep everything.</summary>
public record RetentionDto(int Last = 0, int Hourly = 0, int Daily = 7, int Weekly = 4, int Monthly = 12, int Yearly = 0, int? WithinHours = 24);

/// <summary>
/// A synced folder: what it is (mode, encryption, kind), where it is stored (back-end + root path) and when it
/// syncs. Devices attach to it with their own local path. <paramref name="Revision"/> grows with every change to
/// the folder or its device settings; edits send it back to detect conflicting edits.
/// <paramref name="RecoveryKeyCreatedAt"/>: Transport Backup folders, when the current recovery key was made (null =
/// none yet). <paramref name="RecoveryKey"/> is set only in the response that created the folder: it is shown once.
/// <paramref name="Location"/>: where the data is, relative to the back-end's root (with the owner's directory on a shared one).
/// <paramref name="MoveTo"/>: where it would be moved to, when the back-end names users' directories differently now (else null).
/// </summary>
public record FolderDto(
    int Id, string Name, SyncMode Mode, FolderEncryption Encryption, FolderKind Kind,
    int StorageBackendId, string StorageBackendName, string RootPath,
    int IntervalMinutes, string[] Excludes, RetentionDto Retention, int VersionsKeepDays, int TrashKeepDays,
    long Revision, bool RepositoryReady, FolderDeviceDto[] Devices, DateTime CreatedAt,
    int PruneIntervalDays = MaintenanceDefaults.PruneIntervalDays, int CheckIntervalDays = MaintenanceDefaults.CheckIntervalDays,
    int CheckReadDataPercent = MaintenanceDefaults.CheckReadDataPercent,
    MaintenanceStatusDto? LastPrune = null, MaintenanceStatusDto? LastCheck = null,
    DateTime? RecoveryKeyCreatedAt = null, string? RecoveryKey = null, FolderUsageDto? Usage = null,
    int ChangeDelaySeconds = ChangeDelayDefaults.QuietSeconds, int ChangeMaxDelaySeconds = ChangeDelayDefaults.MaxSeconds,
    int FullRescanHours = ChangeDelayDefaults.FullRescanHours, FolderLayout Layout = FolderLayout.Repository, string? PathTemplate = null,
    FolderConversionDto? Conversion = null, MaintenanceStatusDto? LastFileCheck = null,
    string Location = "", string? MoveTo = null);

/// <summary>What a conversion job changes (<c>docs/design/open-layout.md</c>, section 9).</summary>
public enum ConversionKind
{
    /// <summary>A repository-layout folder to the open layout (and, if asked, from encrypted to none).</summary>
    OpenLayout,
    /// <summary>An open-layout folder from encrypted to none, or the reverse, in place.</summary>
    Encryption,
    /// <summary>A folder on shared storage into its owner's directory as the storage names it now. Never sent to devices (older apps do not know it).</summary>
    Location,
}

/// <summary>
/// A folder's running or last conversion job. <paramref name="Encryption"/>: what the folder has afterwards.
/// <paramref name="RunBy"/>: <c>server</c>, or <c>device</c> for end-to-end folders (<c>async-cli convert</c> on one of them).
/// While it runs, the folder's devices pause it. <paramref name="Target"/> and <paramref name="Moving"/> are for
/// <see cref="ConversionKind.Location"/>: the owner's directory it moves to, and whether files are on their way (nobody can use the folder then).
/// </summary>
public record FolderConversionDto(ConversionKind Kind, FolderEncryption Encryption, string? Snapshot, string RunBy, bool Running,
    string Step, long Done, long Total, string? Error, DateTime Started, DateTime? Finished,
    string? Target = null, bool Moving = false)
{
    public const string Server = "server";
    public const string Device = "device";
}

/// <summary>
/// Convert a folder: a repository-layout one to the open layout, or an open-layout one to another encryption. A folder
/// that gets the server's key answers with its new recovery key, shown once.
/// </summary>
public record ConvertFolderRequest(FolderEncryption Encryption, string? Snapshot = null);

public record ConvertFolderResultDto(FolderConversionDto Conversion, string? RecoveryKey);

/// <summary>
/// The wait after local changes (TwoWay and Mirror Upload folders): a run starts once no file changed for the quiet
/// period, but no later than the cap after the first change not synced yet. The defaults are the behaviour before the setting
/// (a 5-second debounce) plus a cap, so a folder whose files change without pause still syncs every 10 minutes.
/// </summary>
public static class ChangeDelayDefaults
{
    public const int QuietSeconds = 5;
    public const int MaxSeconds = 600;
    /// <summary>The longest quiet period and cap a folder may have (one day).</summary>
    public const int Limit = 86400;

    /// <summary>The cap the forms choose for a quiet period: four times it, at least the default 10 minutes, at most a day.</summary>
    public static int CapFor(int quietSeconds) => Math.Min(Limit, Math.Max(MaxSeconds, quietSeconds * 4));

    /// <summary>The forms' presets (seconds of quiet): "Immediately" is the default 5 seconds.</summary>
    public static readonly int[] Presets = [QuietSeconds, 60, 300, 900, 1800];

    /// <summary>
    /// Hours between full rescans of a folder that follows recorded changes: twice a day. A full walk of 100,000 files
    /// costs seconds to a few minutes, so twice a day is no wear and little battery (phones do it only on the charger and Wi-Fi),
    /// and whatever change tracking missed (a write straight to the storage, a change while the watcher was broken) is seen
    /// within half a day.
    /// </summary>
    public const int FullRescanHours = 12;

    /// <summary>The longest gap between full rescans a folder may have (30 days).</summary>
    public const int FullRescanLimitHours = 720;
}

/// <summary>Defaults of a Backup folder's housekeeping schedule (days between runs; 0 = off).</summary>
public static class MaintenanceDefaults
{
    public const int PruneIntervalDays = 7;
    public const int CheckIntervalDays = 30;
    /// <summary>The share of packs each scheduled check downloads and verifies.</summary>
    public const int CheckReadDataPercent = 10;
}

/// <summary>The last prune or check of a Backup folder. <paramref name="By"/> is "server" or a device's name.</summary>
public record MaintenanceStatusDto(DateTime At, bool Ok, string? Message, string? By);

public record FolderDeviceDto(
    Guid DeviceId, string DeviceName, DevicePlatform Platform, string LocalPath, MirrorDirection? Direction, bool Paused,
    DateTime? LastSyncAt, bool? LastSyncOk, string? LastSyncMessage, RunConditionsDto? Conditions = null,
    MediaSelectionDto? Media = null, MediaCountsDto? MediaCounts = null,
    CollectionSelectionDto? Collections = null, CollectionCountsDto? CollectionCounts = null, DateTimeOffset? ChangesWaitingUntil = null,
    string[]? Excludes = null, DateTimeOffset? RunningSince = null, string? Waiting = null);

/// <summary>
/// What a connected device tells the server about one of its folders now, for the web UI (kept in memory while it is
/// connected): <paramref name="RunningSince"/> while a sync or backup runs, <paramref name="Waiting"/> while its run
/// conditions hold runs back ("Waiting for Wi-Fi…").
/// </summary>
public record FolderLiveStateDto(DateTimeOffset? RunningSince = null, string? Waiting = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => RunningSince is null && Waiting is null;
}

/// <summary>
/// Sync now for one device of a folder. <paramref name="Ignore"/>: which of the device's run conditions this run ignores
/// (a flag set = ignored); null ignores them all, as Sync now always did. A condition that is not ignored and does not hold
/// makes the device wait (it says why, and runs once it holds).
/// </summary>
public record SyncNowRequest(RunConditionsDto? Ignore = null);

/// <summary>
/// When a device may run a folder by itself (its interval, file changes, wake-ups): only on unmetered networks, only
/// while charging, not on a low battery. All false = always. A person's "Sync now" ignores those they choose (all by
/// default; see <see cref="SyncNowRequest"/>). Platforms honour what
/// they can see (see AGENTS.md "Run conditions"): Android all three; desktops the power rules, metered networks on Linux
/// (NetworkManager).
/// </summary>
public record RunConditionsDto(bool UnmeteredOnly = false, bool ChargingOnly = false, bool BatteryNotLow = false)
{
    public static readonly RunConditionsDto None = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Any => UnmeteredOnly || ChargingOnly || BatteryNotLow;

    /// <summary>Every condition: as <c>Ignore</c> of a run, one that ignores them all.</summary>
    public static readonly RunConditionsDto All = new(true, true, true);

    /// <summary>These rules without the ones <paramref name="ignored"/> names (null: nothing ignored).</summary>
    public RunConditionsDto Without(RunConditionsDto? ignored) => ignored is null ? this
        : new(UnmeteredOnly && !ignored.UnmeteredOnly, ChargingOnly && !ignored.ChargingOnly, BatteryNotLow && !ignored.BatteryNotLow);

    /// <summary>The conditions either names (null counts as none).</summary>
    public static RunConditionsDto? Union(RunConditionsDto? a, RunConditionsDto? b) => a is null ? b : b is null ? a
        : new(a.UnmeteredOnly || b.UnmeteredOnly, a.ChargingOnly || b.ChargingOnly, a.BatteryNotLow || b.BatteryNotLow);
}

/// <summary>
/// Create or edit a folder. Mode, encryption, kind, back-end and root path are fixed after creation.
/// <paramref name="RecoveryKey"/> (creating a Transport Backup folder only): take over the repository already in
/// that directory (after losing the server's database, or moving servers) instead of refusing.
/// </summary>
public record SaveFolderRequest(
    string Name, SyncMode Mode, FolderEncryption Encryption, FolderKind Kind, int StorageBackendId, string RootPath,
    int IntervalMinutes = 60, string[]? Excludes = null, RetentionDto? Retention = null, int VersionsKeepDays = 30, int TrashKeepDays = 30,
    long? ExpectedRevision = null,
    int PruneIntervalDays = MaintenanceDefaults.PruneIntervalDays, int CheckIntervalDays = MaintenanceDefaults.CheckIntervalDays,
    int CheckReadDataPercent = MaintenanceDefaults.CheckReadDataPercent, string? RecoveryKey = null,
    int ChangeDelaySeconds = ChangeDelayDefaults.QuietSeconds, int ChangeMaxDelaySeconds = ChangeDelayDefaults.MaxSeconds,
    int FullRescanHours = ChangeDelayDefaults.FullRescanHours, string? PathTemplate = null);

/// <summary>
/// Make a new recovery key for a Transport Backup folder (it replaces the previous one). People with a password
/// must send it; people who only sign in with single sign-on send <paramref name="Confirm"/> instead.
/// </summary>
public record IssueRecoveryKeyRequest(string? Password = null, bool Confirm = false);

/// <summary>
/// A new recovery key, shown once. <paramref name="StoragePath"/> is where the repository is on the folder's
/// storage (inside the owner's <c>users/&lt;id&gt;/</c> area on a shared back-end): what an offline restore opens.
/// </summary>
public record RecoveryKeyDto(string RecoveryKey, DateTime CreatedAt, string StoragePath);

/// <summary>Attach a device, or change its settings. <paramref name="Conditions"/>: null keeps them (none for a new device).
/// <paramref name="Media"/>: Photos folders only, which photos and videos the device backs up (instead of a local path; null keeps it,
/// everything for a new device). <paramref name="Collections"/>: the same for Contacts and Calendars folders (accounts, calendars).
/// <paramref name="Excludes"/>: what this device ignores in the folder besides the folder's own excludes (null keeps them).</summary>
public record AttachDeviceRequest(Guid DeviceId, string LocalPath, MirrorDirection? Direction = null, bool Paused = false, long? ExpectedRevision = null,
    RunConditionsDto? Conditions = null, MediaSelectionDto? Media = null, CollectionSelectionDto? Collections = null, string[]? Excludes = null);

// ── What devices see ─────────────────────────────────────────────────────────

/// <summary>A folder as one device sees it: the folder's settings plus this device's own. <paramref name="DeviceExcludes"/>: what this
/// device ignores besides the folder's <paramref name="Excludes"/> (see <see cref="ExcludeRules.Combine"/>).</summary>
public record DeviceFolderDto(
    int FolderId, string Name, SyncMode Mode, FolderEncryption Encryption, FolderKind Kind,
    int IntervalMinutes, string[] Excludes, RetentionDto Retention, int VersionsKeepDays, int TrashKeepDays,
    long Revision, bool RepositoryReady, string LocalPath, MirrorDirection? Direction, bool Paused, RunConditionsDto? Conditions = null,
    MediaSelectionDto? Media = null, CollectionSelectionDto? Collections = null,
    int ChangeDelaySeconds = ChangeDelayDefaults.QuietSeconds, int ChangeMaxDelaySeconds = ChangeDelayDefaults.MaxSeconds,
    int FullRescanHours = ChangeDelayDefaults.FullRescanHours, string[]? DeviceExcludes = null, FolderLayout Layout = FolderLayout.Repository,
    string? PathTemplate = null, FolderConversionDto? Conversion = null)
{
    /// <summary>Every pattern the device applies to this folder: the folder's, then its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] AllExcludes => ExcludeRules.Combine(Excludes, DeviceExcludes);
}

/// <summary>
/// An open problem the server sees with one of this device's folders (<c>GET /api/sync/folders/alerts</c>): this device
/// is Overdue or Failing there, or the folder's last check or prune failed. Shown by the apps next to the folder.
/// </summary>
public record DeviceFolderAlertDto(int FolderId, AlertKind Kind, string Detail, DateTime OpenedAt);

/// <summary>A device changing its own settings for a folder (from the device's UI or CLI). Null = unchanged.</summary>
public record UpdateDeviceFolderRequest(string? LocalPath = null, MirrorDirection? Direction = null, bool? Paused = null, long? ExpectedRevision = null,
    RunConditionsDto? Conditions = null, MediaSelectionDto? Media = null, CollectionSelectionDto? Collections = null, string[]? Excludes = null);

/// <summary>A run's result. <paramref name="Media"/>: a Photos folder's backup, what its snapshot holds; <paramref name="Collections"/>: a
/// Contacts or Calendars folder's. <paramref name="Trigger"/>: what started the run; <paramref name="Status"/>: the device's network and battery
/// (the log line, the Devices page).</summary>
public record SyncReportRequest(bool Ok, string? Message, int Uploaded = 0, int Downloaded = 0, int Deleted = 0, int Conflicts = 0, long Bytes = 0,
    MediaCountsDto? Media = null, CollectionCountsDto? Collections = null, string? Trigger = null, DeviceStatusDto? Status = null);

/// <summary>
/// Which housekeeping this device should do now for an end-to-end Backup folder (the server cannot: it has no key).
/// A job is handed to one device at a time; the device answers with a <see cref="MaintenanceReportRequest"/>.
/// </summary>
public record MaintenanceClaimDto(bool Prune, bool Check, int CheckReadDataPercent);

/// <summary>
/// A device's prune or check result. <paramref name="Skipped"/>: it did not run (the repository was busy), so
/// nothing is recorded and the job is free for the next device that asks.
/// </summary>
public record MaintenanceReportRequest(MaintenanceKind Kind, bool Ok, string? Message, bool Skipped = false);

/// <summary>Exclusive right to sync a folder for a short time, so two devices never reconcile the same folder at once.</summary>
public record LeaseDto(string LeaseId, DateTime ExpiresAt);

/// <summary>For Transport-encrypted repositories: the key that opens the server key file (base64, 32 bytes).</summary>
public record RepositoryKeyDto(string ServerKey);

// ── Folders a device adds itself (the device's "May add folders") ────────────

/// <summary>A storage back-end the device's owner may put folders on: what the device may know of it (no settings, no secrets).</summary>
public record DeviceStorageOptionDto(int Id, string Name, StorageBackendType Type, bool Shared);

/// <summary>One of the owner's folders this device is not part of, which it could join. <paramref name="Devices"/>: the names of the devices in it.</summary>
public record DeviceJoinableFolderDto(
    int FolderId, string Name, SyncMode Mode, FolderEncryption Encryption, FolderKind Kind, string StorageBackendName, string RootPath,
    bool RepositoryReady, string[] Devices);

/// <summary>
/// What a device may do about folders (<c>GET /api/sync/folders/options</c>). With <paramref name="MayAddFolders"/> false the
/// lists are empty and <paramref name="Refusal"/> says where it is allowed.
/// </summary>
public record DeviceFolderOptionsDto(bool MayAddFolders, string? Refusal, List<DeviceStorageOptionDto> Storages, List<DeviceJoinableFolderDto> Folders);

/// <summary>
/// A device creating a folder of its owner (<c>POST /api/sync/folders</c>), with itself attached at <paramref name="LocalPath"/>
/// (<paramref name="Direction"/> for Mirror). The folder follows exactly the rules of the web UI's.
/// <paramref name="Media"/>: a Photos folder's selection (its local path is then empty).
/// </summary>
public record DeviceCreateFolderRequest(SaveFolderRequest Folder, string LocalPath, MirrorDirection? Direction = null, MediaSelectionDto? Media = null,
    CollectionSelectionDto? Collections = null, string[]? Excludes = null);

/// <summary>The folder a device created, as it sees it; <paramref name="RecoveryKey"/> (Transport Backup) is shown once.</summary>
public record DeviceFolderCreatedDto(DeviceFolderDto Folder, string? RecoveryKey = null);

/// <summary>A device joining one of its owner's folders (<c>POST /api/sync/folders/{id}/join</c>).</summary>
public record DeviceJoinFolderRequest(string LocalPath, MirrorDirection? Direction = null, long? ExpectedRevision = null, MediaSelectionDto? Media = null,
    CollectionSelectionDto? Collections = null, string[]? Excludes = null);

// ── Change feed of plain folders (GET /api/sync/folders/{id}/changes?since=N) ───

/// <summary>One path the storage gateway changed. <paramref name="DeviceId"/>: whose request it was (null: the server, e.g. a web restore).</summary>
public record FolderChangeDto(long Seq, string Path, Guid? DeviceId);

/// <summary>
/// A page of a plain folder's change log. <paramref name="Next"/>: where the next page starts (ask again with it while
/// <paramref name="Complete"/> is false). <paramref name="Cursor"/>: what the device keeps once it has handled every page (it may
/// be a little behind <paramref name="Next"/>: recent entries are read again next time). <paramref name="Trimmed"/>: the log no
/// longer reaches back to the cursor asked for: list the storage in full.
/// </summary>
public record FolderChangesDto(long Next, long Cursor, bool Complete, bool Trimmed, List<FolderChangeDto> Changes);

// ── Storage gateway ──────────────────────────────────────────────────────────

/// <summary>An entry of a folder's storage, as the gateway returns it.</summary>
public record StorageEntryDto(string Path, bool IsDirectory, long Size, DateTimeOffset? LastModified);

/// <summary>A storage file's SHA-256 as lowercase hex, which the gateway reads on the server's side (adopting a tree).</summary>
public record StorageHashDto(string Sha256);

public record StorageMoveRequest(string From, string To);

// ── Resumable uploads through the gateway (/api/sync/folders/{id}/storage/uploads) ───
// POST uploads {path, size, mtime} starts one, or continues the device's upload of the same path, size and mtime.
// PUT uploads/{id}/parts/{n} (body = exactly that part, X-Content-SHA256 = its hex SHA-256) stores a part;
// POST uploads/{id}/complete puts the file in place atomically; DELETE uploads/{id} abandons it. An unknown or
// expired upload answers 404 with X-Upload-Error: gone (start again).

public record StartUploadRequest(string Path, long Size, long? Mtime);

/// <summary>Parts are numbered from 0; all are <paramref name="PartSize"/> bytes but the last. <paramref name="ReceivedParts"/> need not be sent again.</summary>
public record UploadSessionDto(Guid Id, int PartSize, int PartCount, IReadOnlyList<int> ReceivedParts);

// ── Uploads the phone's system carries out while the app is suspended (/api/sync/folders/{id}/storage/upload-tickets) ───
// Folders of the open layout only. The device asks for a ticket per file, then the system sends
// PUT /api/ticket-uploads with the header X-Upload-Ticket and the file as the body, with no other authorization. A ticket stores
// exactly that content at exactly that path, only where no other file is, while the device still belongs to the folder.

/// <summary>A file to be uploaded with a ticket: its path, size and SHA-256 as stored (an encrypted folder's: of the ciphertext).</summary>
public record UploadTicketFile(string Path, long Size, long Mtime, string Sha256);

public record UploadTicketsRequest(List<UploadTicketFile> Files)
{
    public const int MaxFiles = 100;
}

/// <summary>One ticket per file asked for, in the same order.</summary>
public record UploadTicketsDto(List<string> Tickets, DateTimeOffset ExpiresAt)
{
    public const string Header = "X-Upload-Ticket";
    public const string Path = "api/ticket-uploads";
}

// Large files go in parts with a ticket each, so that a phone needs temporary space for the queued parts only, never for the file, and
// a broken-off transfer loses one part. POST storage/ticket-uploads {path, size, mtime, partSize} starts the upload, or continues the
// device's upload of the same file (UploadSessionDto; 409: a file is at the path); POST storage/ticket-uploads/{id}/tickets gives
// tickets for parts; the same PUT api/ticket-uploads stores one: 204, or 201 when it was the last and the file is in place. With every
// part there but no file (the server stopped in between), POST storage/ticket-uploads/{id}/complete does that. Since server 1.10.

// Downloads the same way: POST storage/download-tickets gives a ticket per range of a stored file, then GET /api/ticket-downloads with the
// header X-Download-Ticket answers that range (200, always whole), only while the file is still this version and the device still belongs
// to the folder. Since server 1.10.

/// <summary>Bytes [<paramref name="Offset"/>, +<paramref name="Length"/>) of the stored file of this size and time.</summary>
public record DownloadTicketFile(string Path, long Size, long Mtime, long Offset, long Length);

public record DownloadTicketsRequest(List<DownloadTicketFile> Files)
{
    public const int MaxFiles = 100;
}

/// <summary>One ticket per range asked for, in the same order.</summary>
public record DownloadTicketsDto(List<string> Tickets, DateTimeOffset ExpiresAt)
{
    public const string Header = "X-Download-Ticket";
    public const string Path = "api/ticket-downloads";
}

/// <param name="PartSize">What the device would like (5–64 MB; the server's own size without it).</param>
public record StartTicketUploadRequest(string Path, long Size, long Mtime, int? PartSize = null);

public record UploadPartTicket(int Number, long Size, string Sha256);

/// <summary>Answered with an <see cref="UploadTicketsDto"/>: a ticket per part, in the same order.</summary>
public record UploadPartTicketsRequest(List<UploadPartTicket> Parts);

// ── Live events (SignalR /hubs/sync, method "event") ─────────────────────────

/// <summary>Every hub message: a per-process sequence number, an event name and its arguments.</summary>
public record SyncEvent(long Seq, string Name, object?[] Args);

public static class SyncEvents
{
    /// <summary>Folder settings or device assignments changed: fetch <c>GET /api/sync/folders</c> again.</summary>
    public const string ConfigChanged = "config.changed";
    /// <summary>Args: folderId, originDeviceId. Another device changed the folder's content.</summary>
    public const string FolderChanged = "folder.changed";
    /// <summary>Args: folderId, deviceId (absent for server maintenance). A sync, prune or check finished (for web UIs).</summary>
    public const string FolderStatus = "folder.status";
    /// <summary>
    /// Args: folderId, and (newer servers) the <see cref="RunConditionsDto"/> of conditions the run ignores. Sent to one
    /// device: its owner pressed Sync now for it in the web UI. It runs the folder as its own Sync now does; without the
    /// second argument every condition is ignored. Agents that do not know it ignore it.
    /// </summary>
    public const string SyncNow = "folder.sync";
    /// <summary>Args: folderId. Sent to one device: its owner pressed Stop in the web UI. It stops that folder's run, if one runs.</summary>
    public const string CancelRun = "folder.cancel";
    /// <summary>No args. Sent to a device as it is removed from the account: it should check its sign-in and stop.</summary>
    public const string DeviceRevoked = "device.revoked";
    /// <summary>No args. Alert incidents of the person opened, changed or closed: fetch <c>GET /api/alerts/incidents</c> again.</summary>
    public const string AlertsChanged = "alerts.changed";
    /// <summary>Args: purge job id. A purge of deleted folder data started, progressed or finished (for web UIs).</summary>
    public const string PurgeChanged = "purge.changed";
    /// <summary>No args. A usage scan of the person's folders finished: fetch <c>GET /api/usage</c> (and folders) again.</summary>
    public const string UsageChanged = "usage.changed";
    /// <summary>Args: deviceId. A device came online, went offline or changed its browsing state: fetch <c>GET /api/devices</c> again.</summary>
    public const string DeviceStatus = "device.status";
}

// ── Purging a deleted folder's stored data ───────────────────────────────────

public enum PurgeStatus
{
    /// <summary>Queued: the worker picks it up within seconds.</summary>
    Pending,
    /// <summary>A device still holds the folder's lease or a live repository lock: tried again every 30 seconds.</summary>
    Waiting,
    Running,
    Done,
    Failed,
}

/// <summary>
/// Removing a deleted folder's data from its storage (its root directory, nothing else), as a background job.
/// <paramref name="FilesLeft"/>: files still there after the last pass (written while it ran, or not deletable).
/// </summary>
public record PurgeJobDto(
    Guid Id, int FolderId, string FolderName, string? OwnerName, PurgeStatus Status, long FilesDeleted, long BytesDeleted,
    long FilesLeft, string? Message, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt);
