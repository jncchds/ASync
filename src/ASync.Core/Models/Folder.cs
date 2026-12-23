using ASync.Contracts;

namespace ASync.Core.Models;

/// <summary>
/// A synced folder. Its data lives at <see cref="RootPath"/> on <see cref="StorageBackend"/> (in the owner's area
/// when the back-end is shared), in the open layout (<see cref="Layout"/>; Backup folders made before it: the repository layout).
/// </summary>
public class Folder : IUserOwned
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = "";
    public SyncMode Mode { get; set; }
    public FolderEncryption Encryption { get; set; }
    public FolderKind Kind { get; set; }
    /// <summary>How the folder is kept on its storage: the open layout for every new folder (<c>docs/design/open-layout.md</c>).</summary>
    public FolderLayout Layout { get; set; } = FolderLayout.Open;
    /// <summary>Photos folders of the open layout: where each photo goes in the tree (<c>{yyyy}/{MM}/{name}</c> when null).</summary>
    public string? PathTemplate { get; set; }
    /// <summary>JSON of the running or last conversion job (<c>FolderConversionDto</c>); null when there was none.</summary>
    public string? ConversionJson { get; set; }
    public int StorageBackendId { get; set; }
    /// <summary>On a shared back-end: the owner's directory this folder is in (<c>alice</c>, <c>users/5</c>); else empty. <see cref="RootPath"/> is inside it.</summary>
    public string StorageArea { get; set; } = "";
    public string RootPath { get; set; } = "";
    public int IntervalMinutes { get; set; }
    public string[] Excludes { get; set; } = [];
    /// <summary>JSON of <see cref="RetentionDto"/>.</summary>
    public string RetentionJson { get; set; } = "{}";
    public int VersionsKeepDays { get; set; }
    public int TrashKeepDays { get; set; }
    /// <summary>Grows with every change to the folder or its device settings.</summary>
    public long Revision { get; set; }
    /// <summary>False until an end-to-end repository has been initialised by a device (the server cannot).</summary>
    public bool RepositoryReady { get; set; }
    /// <summary>Transport-encrypted repositories: the key that opens their server key file, protected with Data Protection.</summary>
    public string? ProtectedRepositoryKey { get; set; }
    /// <summary>
    /// Transport Backup folders: when the person's current recovery key was made (null = none yet, e.g. a folder
    /// from before recovery keys). The key itself is never stored: only its key file in the repository.
    /// </summary>
    public DateTime? RecoveryKeyCreatedAt { get; set; }
    /// <summary>Backup folders: days between prunes (forgotten snapshots free space). 0 = never.</summary>
    public int PruneIntervalDays { get; set; } = MaintenanceDefaults.PruneIntervalDays;
    /// <summary>Days between integrity checks: of a Backup folder's repository, and of every folder's stored files. 0 = never.</summary>
    public int CheckIntervalDays { get; set; } = MaintenanceDefaults.CheckIntervalDays;
    /// <summary>The share of packs, and of the stored files' bytes (0–100), a scheduled check reads and verifies.</summary>
    public int CheckReadDataPercent { get; set; } = MaintenanceDefaults.CheckReadDataPercent;
    /// <summary>
    /// Wait after local changes (TwoWay and Mirror Upload): a run starts once no file changed for this many seconds
    /// (each change restarts the wait)…
    /// </summary>
    public int ChangeDelaySeconds { get; set; } = ChangeDelayDefaults.QuietSeconds;
    /// <summary>…but no later than this many seconds after the first change that is not synced yet (≥ the quiet period).</summary>
    public int ChangeMaxDelaySeconds { get; set; } = ChangeDelayDefaults.MaxSeconds;
    /// <summary>
    /// Hours between full rescans: devices that follow recorded changes still walk the whole folder (and, with the change
    /// feed, list the whole storage) this often, with a random spread, to catch what change tracking cannot see.
    /// </summary>
    public int FullRescanHours { get; set; } = ChangeDelayDefaults.FullRescanHours;
    /// <summary>
    /// The highest change-log sequence trimmed from this folder's log (<see cref="FolderChange"/>; 0 = nothing trimmed): a device
    /// asking for changes since an older one must list the storage in full.
    /// </summary>
    public long ChangesTrimmedThrough { get; set; }
    /// <summary>The last prune: by the server (Transport) or reported by a device.</summary>
    public DateTime? LastPruneAt { get; set; }
    public bool? LastPruneOk { get; set; }
    public string? LastPruneMessage { get; set; }
    /// <summary>"server" or the device's name.</summary>
    public string? LastPruneBy { get; set; }
    public DateTime? LastCheckAt { get; set; }
    public bool? LastCheckOk { get; set; }
    public string? LastCheckMessage { get; set; }
    public string? LastCheckBy { get; set; }
    /// <summary>The server's last check of the stored files against their hashes (<see cref="FileHash"/>), for folders of every type.</summary>
    public DateTime? LastFileCheckAt { get; set; }
    public bool? LastFileCheckOk { get; set; }
    public string? LastFileCheckMessage { get; set; }
    /// <summary>Files that check did not get to, which have no hash yet: it goes on the next day.</summary>
    public int FilesWithoutHash { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public AppUser? User { get; set; }
    public StorageBackend? StorageBackend { get; set; }
    public List<FolderDevice> Devices { get; set; } = [];
}

/// <summary>A device's membership in a folder, with its own settings and last sync result.</summary>
public class FolderDevice
{
    public int Id { get; set; }
    public int FolderId { get; set; }
    public Guid DeviceId { get; set; }
    public string LocalPath { get; set; } = "";
    /// <summary>
    /// What this device ignores in the folder besides <see cref="Folder.Excludes"/>: the ignore tree's choices and a preset's
    /// patterns, relative to <see cref="LocalPath"/>. Excluded paths are left alone on both sides for this device only.
    /// </summary>
    public string[] Excludes { get; set; } = [];
    public MirrorDirection? Direction { get; set; }
    public bool Paused { get; set; }
    public DateTime? LastSyncAt { get; set; }
    public bool? LastSyncOk { get; set; }
    public string? LastSyncMessage { get; set; }
    /// <summary>When the device was attached or last resumed: overdue detection counts from the later of this and <see cref="LastSuccessAt"/>.</summary>
    public DateTime AttachedAt { get; set; }
    /// <summary>The last run reported as successful (<see cref="LastSyncAt"/> is the last run of any outcome).</summary>
    public DateTime? LastSuccessAt { get; set; }
    /// <summary>Failed runs in a row; 0 after a success.</summary>
    public int ConsecutiveFailures { get; set; }
    /// <summary>The first failed run of the current streak; null after a success.</summary>
    public DateTime? FailingSince { get; set; }

    // Run conditions: automatic runs on this device wait until they hold. "Sync now" ignores them.
    /// <summary>Only on unmetered networks (Wi-Fi, Ethernet): not on mobile data or a metered hotspot.</summary>
    public bool UnmeteredOnly { get; set; }
    /// <summary>Only while the device is charging.</summary>
    public bool ChargingOnly { get; set; }
    /// <summary>Not while the battery is low (Android's "battery low": about 15 %).</summary>
    public bool BatteryNotLow { get; set; }

    // Photos folders: what the device backs up instead of a local path (which is then empty).
    /// <summary>JSON of a <see cref="MediaSelectionDto"/>; null on other kinds.</summary>
    public string? MediaSelectionJson { get; set; }
    /// <summary>What the device's last successful Photos backup holds (its snapshot): photos, videos and their bytes. Null = no report yet.</summary>
    public int? MediaPhotos { get; set; }
    public int? MediaVideos { get; set; }
    public long? MediaBytes { get; set; }

    public Folder? Folder { get; set; }
    public Device? Device { get; set; }
}
