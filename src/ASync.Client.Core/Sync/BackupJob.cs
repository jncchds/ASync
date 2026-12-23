using ASync.Contracts;
using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Local;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Client.Core.Sync;

/// <summary>
/// Opens a folder's history on a device: a Backup folder's repository (repository layout) or an open-layout folder's history
/// store, with the server-held key (Transport), the keys this device unlocked with the person's passphrase (end-to-end), or no
/// secret at all (unencrypted open-layout folders).
/// </summary>
public static class RepositoryAccess
{
    /// <summary>
    /// The repository snapshots, restores and maintenance work on. For an open-layout folder: its history store, which reads
    /// content still in the live tree through the folder (see <see cref="OpenFolderAsync"/>).
    /// </summary>
    public static async Task<Repo> OpenAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder, IStorageBackend backend,
        CancellationToken ct = default) =>
        folder.Layout == FolderLayout.Open
            ? (await OpenFolderAsync(api, store, folder, backend, ct)).History
            : await OpenHistoryAsync(api, store, folder, backend, ct);

    /// <summary>An open-layout folder: its live tree (decrypted when encrypted) and its history store.</summary>
    public static Task<OpenFolder> OpenFolderAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder, IStorageBackend backend,
        CancellationToken ct = default)
    {
        RefuseNotSetUp(folder); // before looking for .async/layout.json, which an end-to-end folder gets at its set-up
        return OpenFolder.OpenAsync(backend, history => OpenHistoryAsync(api, store, folder, history, ct), ct);
    }

    private static void RefuseNotSetUp(DeviceFolderDto folder)
    {
        if (!folder.RepositoryReady)
            throw new SyncRefusedException($"The end-to-end encrypted folder \"{folder.Name}\" is not set up yet: run `async-cli init-encryption --folder {folder.FolderId}` on one device.");
    }

    private static async Task<Repo> OpenHistoryAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder, IStorageBackend backend,
        CancellationToken ct)
    {
        RefuseNotSetUp(folder);
        switch (folder.Encryption)
        {
            case FolderEncryption.None:
                return await Repo.OpenWithSecretAsync(backend, "", ct); // its key file is open
            case FolderEncryption.Transport:
                return await Repo.OpenAsync(backend, await api.GetRepositoryKeyAsync(folder.FolderId, ct), ct);
        }
        var keys = store.LoadRepositoryKeys(folder.FolderId)
                   ?? throw new SyncRefusedException($"\"{folder.Name}\" is end-to-end encrypted: unlock it on this device with `async-cli unlock --folder {folder.FolderId}`.");
        return await Repo.OpenWithKeysAsync(backend, RepositoryKeys.Deserialize(keys), ct);
    }

    /// <summary>Where the folder's history store is on its storage (the folder's root itself for the repository layout).</summary>
    private static IStorageBackend HistoryOf(DeviceFolderDto folder, IStorageBackend backend) =>
        folder.Layout == FolderLayout.Open ? OpenFolder.HistoryBackend(backend) : backend;

    /// <summary>
    /// Creates an end-to-end folder (the open layout: its encrypted tree and history store) protected by
    /// <paramref name="passphrase"/> and a new recovery key (returned: show it to the user once), and keeps the unlocked keys
    /// on this device.
    /// </summary>
    public static async Task<string> InitializeEndToEndAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder,
        IStorageBackend backend, string passphrase, CancellationToken ct = default)
    {
        if (folder.Encryption != FolderEncryption.EndToEnd) throw new InvalidOperationException("This folder is not end-to-end encrypted.");
        if (await Repo.ExistsAsync(HistoryOf(folder, backend), ct)) throw new InvalidOperationException("This folder's repository already exists: use unlock.");
        var keys = RepositoryKeys.Generate();
        var recovery = RecoveryKey.Generate();
        KeyFile[] keyFiles = [KeyFile.ForPassphrase(keys, passphrase), KeyFile.ForRecoveryKey(keys, recovery)];
        // A new folder only gets the open layout; one in the repository layout already has its repository (refused above).
        await OpenFolder.CreateAsync(backend, encrypted: true, keys, keyFiles, ct);
        store.SaveRepositoryKeys(folder.FolderId, keys.Serialize());
        await api.MarkRepositoryReadyAsync(folder.FolderId, ct);
        return recovery;
    }

    /// <summary>Unlocks an end-to-end folder on this device with the passphrase or recovery key.</summary>
    public static async Task UnlockAsync(IClientStore store, DeviceFolderDto folder, IStorageBackend backend, string secret, CancellationToken ct = default)
    {
        var repo = await Repo.OpenAsync(HistoryOf(folder, backend), secret, ct); // throws WrongKeyException
        store.SaveRepositoryKeys(folder.FolderId, repo.Keys.Serialize());
    }
}

/// <summary>
/// What a backup run did. <paramref name="Unchanged"/>: the folder was the same as its newest snapshot, so no snapshot was
/// made and nothing was forgotten (<paramref name="Snapshot"/> is that newest one; with an empty id there is none yet, the system still uploads the first files).
/// </summary>
public sealed record BackupJobResult(Snapshot Snapshot, int Forgotten, bool Unchanged)
{
    /// <summary>How the folder was walked ("full scan (why)", "N changed paths").</summary>
    public string Scan { get; init; } = "full scan";

    /// <summary>A Photos run before the whole library was read (no snapshot): how many assets were known, and how many there are.</summary>
    public (int Known, int All)? Reading { get; init; }

    public void Deconstruct(out Snapshot snapshot, out int forgotten)
    {
        snapshot = Snapshot;
        forgotten = Forgotten;
    }
}

/// <summary>
/// One backup run of a Backup folder: snapshot the local folder, then forget snapshots per the retention policy. A run that
/// finds nothing changed against the device's newest snapshot (the same root tree) writes no snapshot and runs no forget.
/// </summary>
/// <param name="deviceName">Recorded as the snapshot's host name (what `snapshots` shows); default the machine name.</param>
/// <param name="local">What is backed up: by default the folder's local path as a directory.</param>
public sealed class BackupJob(Repo repository, DeviceFolderDto folder, Guid deviceId, string? deviceName = null, ILocalTree? local = null)
{
    /// <summary>
    /// What changed in the folder since this device's last backup run (task 26, the agent's watcher): with a trustworthy set,
    /// directories without a change keep the newest snapshot's tree unread. Null or full: every directory is walked.
    /// </summary>
    public LocalChanges? Changes { get; init; }

    /// <summary>The run may be ended within seconds (a phone in the background): what is stored is put on record every few seconds.</summary>
    public bool ShortRuns { get; init; }

    /// <summary>How the last run walked the folder ("full scan (why)", "N changed paths"), for the log.</summary>
    public string Scan { get; private set; } = "full scan";

    /// <summary>How many of the history's files a device reads at a time through the gateway.</summary>
    internal const int GatewayReads = 6;

    /// <summary>One device's backups of a folder form one source (retention applies per source).</summary>
    public string Source => deviceId.ToString("N");

    public async Task<BackupJobResult> RunAsync(IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        var tree = local ?? new FileSystemTree(folder.LocalPath);
        RefuseMissing(tree, folder);

        var steps = progress as RunProgress;
        (tree as Media.MediaTree)?.ReadLibrary(steps, ct); // before anything lists it: this can be stopped, and goes on next time
        steps?.Step("Reading the snapshots");
        repository.ParallelReads = GatewayReads;
        var parent = (await repository.ListSnapshotsAsync(ct)).LastOrDefault(s => s.Source == Source);
        RefuseEmptySource(tree, parent is not null);
        var options = new BackupOptions
        {
            Source = Source,
            DeviceId = deviceId.ToString(),
            Hostname = deviceName,
            Excludes = folder.AllExcludes,
            Parent = parent,
            SkipIfUnchanged = true,
            CheckpointEvery = ShortRuns ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(2),
            CheckpointPartialPacks = ShortRuns,
            ChangedPaths = Changes is { Incremental: true } c && parent is not null && c.BaseSnapshot == parent.Id
                ? c.All.ToHashSet(StringComparer.Ordinal) : null,
        };
        Scan = options.ChangedPaths is { } paths
            ? $"{paths.Count} changed path{(paths.Count == 1 ? "" : "s")}"
            : $"full scan ({(parent is null ? "no snapshot yet"
                : Changes?.FullReason ?? (Changes is null ? "no change tracking" : "the newest snapshot is not the last run's"))})";
        steps?.Step($"Backing up ({Scan})");
        var snapshot = await new BackupRunner(repository).RunAsync(tree, options, progress, ct);
        // Nothing new: the retention would forget nothing it did not forget after the last snapshot (it counts from the
        // newest snapshot, not from now), so it is not run either.
        if (BackupRunner.IsUnchanged(snapshot, options)) return new BackupJobResult(snapshot, 0, Unchanged: true) { Scan = Scan };

        steps?.Step("Applying the retention policy");
        var forgotten = await new RepositoryMaintenance(repository).ForgetAsync(Policy(folder), ct);
        return new BackupJobResult(snapshot, forgotten.Count, Unchanged: false) { Scan = Scan };
    }

    internal static void RefuseMissing(ILocalTree tree, DeviceFolderDto folder)
    {
        if (!tree.Exists())
            throw new SyncRefusedException(tree.UnavailableReason ?? (tree.FileSystemPath is null
                ? $"The folder {tree.Location} cannot be used (was it deleted, or its permission taken back?). Choose the folder again."
                : $"The folder {folder.LocalPath} does not exist (is the disk mounted?)."));
    }

    /// <summary>The folder's retention policy.</summary>
    internal static RetentionPolicy Policy(DeviceFolderDto folder)
    {
        var r = folder.Retention;
        return new RetentionPolicy
        {
            Last = r.Last, Hourly = r.Hourly, Daily = r.Daily, Weekly = r.Weekly, Monthly = r.Monthly, Yearly = r.Yearly,
            Within = r.WithinHours is int h and > 0 ? TimeSpan.FromHours(h) : null,
        };
    }

    /// <summary>
    /// A photo library that shows nothing of the selection any more (the album emptied or moved, the access narrowed) makes no
    /// empty snapshot over the last good one: that one keeps the photos, and "restore the newest" still brings them back. The
    /// same for contacts and calendars (an account removed from the phone, a calendar wiped).
    /// </summary>
    internal static void RefuseEmptySource(ILocalTree tree, bool hasSnapshot)
    {
        if (!hasSnapshot || !ShowsNothing(tree)) return;
        if (tree is Media.MediaTree)
            throw new SyncRefusedException(
                "The photo library shows nothing of what this folder backs up now (were the photos deleted or moved, or ASync's access " +
                "narrowed?). No snapshot was made: the last one keeps them. Restore it, or choose other albums.");
        if (tree is Collections.CollectionTree collection)
            throw new SyncRefusedException(collection.Kind == FolderKind.Contacts
                ? "The phone shows none of the contacts this folder backs up now (was the account removed, or the contacts deleted?). " +
                  "No snapshot was made: the last one keeps them. Restore it, or choose other accounts."
                : "The phone shows no events in the calendars this folder backs up now (was the calendar removed or emptied?). " +
                  "No snapshot was made: the last one keeps them. Restore it, or choose other calendars.");
    }

    /// <summary>A photo library, contacts or calendars without a single item of the selection.</summary>
    internal static bool ShowsNothing(ILocalTree tree) => tree switch
    {
        Media.MediaTree photos => photos.Counts() is { Photos: 0, Videos: 0 },
        Collections.CollectionTree collection => collection.Counts() is { Items: 0 },
        _ => false,
    };
}
