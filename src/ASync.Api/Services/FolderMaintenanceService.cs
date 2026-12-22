using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Maintenance;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Api.Services;

/// <summary>
/// Prunes and checks Backup folders the server can read (unencrypted, or with its key) on the server, which holds their key: directly against the
/// back-end, not through a device. (End-to-end folders are done by their devices: <see cref="ClaimMaintenance"/>.)
/// <list type="bullet">
/// <item>A job is due per the folder's schedule (<see cref="MaintenanceSchedule"/>).</item>
/// <item>One job at a time, on a connection of its own (the gateway's cached one is closed when idle).</item>
/// <item>The repository's lock files decide: when a backup or a download holds a lock, the job is skipped, nothing
///   is recorded, and the next pass tries again.</item>
/// <item>After a prune the snapshot browser's cached index is dropped.</item>
/// <item>Then the stored files of folders of every type are checked against their hashes (<see cref="FileCheckService"/>).</item>
/// </list>
/// </summary>
public class FolderMaintenanceService(
    IFolderRepository folders, BackupRepositoryService repositories, FolderBackendCache backends, SnapshotService snapshots, MaintenanceClaims claims,
    FileCheckService files, ISyncNotifier notifier, TimeProvider clock, ILogger<FolderMaintenanceService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public const string ServerActor = "server";

    /// <summary>
    /// The prune and check a device should run now. Only end-to-end folders are handed to devices (the server
    /// maintains Transport folders itself), and each due job goes to one device at a time.
    /// </summary>
    /// <param name="manual">A job run by hand (<c>async-cli prune</c>/<c>check</c>): claimed whether due or not, for any
    /// Backup folder, unless another device holds it. The answer then says only whether that one was claimed.</param>
    public MaintenanceClaimDto ClaimMaintenance(FolderDevice membership, MaintenanceKind? manual = null)
    {
        var folder = membership.Folder!;
        if (manual is { } by)
        {
            var mine = folder.Mode == SyncMode.Backup && claims.TryClaim(folder.Id, by, membership.DeviceId);
            return new MaintenanceClaimDto(mine && by == MaintenanceKind.Prune, mine && by == MaintenanceKind.Check, folder.CheckReadDataPercent);
        }
        bool Claim(MaintenanceKind kind) =>
            MaintenanceSchedule.Applies(folder) && folder.Encryption == FolderEncryption.EndToEnd && !membership.Paused
            && MaintenanceSchedule.IsDue(folder, kind, Now) && claims.TryClaim(folder.Id, kind, membership.DeviceId);
        return new MaintenanceClaimDto(Claim(MaintenanceKind.Prune), Claim(MaintenanceKind.Check), folder.CheckReadDataPercent);
    }

    /// <summary>A device's prune or check result (scheduled, or from `async-cli prune` / `check`).</summary>
    public async Task<ServiceResult<Folder>> ReportMaintenanceAsync(FolderDevice membership, MaintenanceReportRequest report, string deviceName)
    {
        var folder = membership.Folder!;
        if (folder.Mode != SyncMode.Backup) return ServiceResult<Folder>.Fail("Only Backup folders are pruned and checked.");
        claims.Release(folder.Id, report.Kind, membership.DeviceId);
        if (!report.Skipped) await RecordMaintenanceAsync(folder, report.Kind, report.Ok, report.Message, deviceName);
        return ServiceResult<Folder>.Ok(folder);
    }

    /// <summary>Stores the folder's last prune or check and tells the owner's open pages. Not a settings change: the revision stays.</summary>
    public async Task RecordMaintenanceAsync(Folder folder, MaintenanceKind kind, bool ok, string? message, string by)
    {
        message = message is { Length: > 1000 } ? message[..1000] : message;
        by = by.Length > 100 ? by[..100] : by;
        if (kind == MaintenanceKind.Prune)
            (folder.LastPruneAt, folder.LastPruneOk, folder.LastPruneMessage, folder.LastPruneBy) = (Now, ok, message, by);
        else
            (folder.LastCheckAt, folder.LastCheckOk, folder.LastCheckMessage, folder.LastCheckBy) = (Now, ok, message, by);
        await folders.SaveAsync();
        if (!ok) logger.LogWarning("{Kind} of folder {FolderId} by {By} failed: {Message}", kind, folder.Id, by, message);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.FolderStatus, folder.Id);
    }

    /// <summary>Runs every due prune and check, one after the other. Returns how many ran (busy repositories not counted).</summary>
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        var ran = 0;
        foreach (var folder in await folders.GetServerMaintainedAsync())
        {
            if (!MaintenanceSchedule.Applies(folder) || ConversionService.Get(folder) is { Running: true }) continue; // a conversion holds the folder
            foreach (var kind in (MaintenanceKind[])[MaintenanceKind.Prune, MaintenanceKind.Check])
            {
                ct.ThrowIfCancellationRequested();
                if (!MaintenanceSchedule.IsDue(folder, kind, clock.GetUtcNow().UtcDateTime)) continue;
                if (!(await RunAsync(folder, kind, ct)).Busy) ran++;
            }
        }
        foreach (var folder in await folders.GetWithFileHashesAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (!MaintenanceSchedule.IsFileCheckDue(folder, Now) || ConversionService.Get(folder) is { Running: true }) continue;
            await CheckFilesAsync(folder, ct);
            ran++;
        }
        return ran;
    }

    /// <summary>Checks the folder's stored files against their hashes now and records the result.</summary>
    public async Task CheckFilesAsync(Folder folder, CancellationToken ct = default)
    {
        var (ok, message) = (false, "");
        try
        {
            await using var backend = await backends.OpenDedicatedAsync(folder);
            var result = await files.RunAsync(folder, backend, ct);
            (ok, message) = (result.Damaged.Count == 0, result.Summary);
        }
        catch (Exception e) when (e is not OperationCanceledException) { message = $"Could not read the stored files: {e.Message}"; }
        (folder.LastFileCheckAt, folder.LastFileCheckOk, folder.LastFileCheckMessage) = (Now, ok, message is { Length: > 1000 } ? message[..1000] : message);
        await folders.SaveAsync();
        logger.Log(ok ? LogLevel.Information : LogLevel.Warning, "Check of the stored files of folder {FolderId}: {Message}", folder.Id, message);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.FolderStatus, folder.Id);
    }

    /// <summary>Runs one prune or check now and records the result (unless the repository was busy).</summary>
    public async Task<MaintenanceOutcome> RunAsync(Folder folder, MaintenanceKind kind, CancellationToken ct = default)
    {
        MaintenanceOutcome outcome;
        try
        {
            await using var backend = await backends.OpenDedicatedAsync(folder);
            var repository = await repositories.OpenHistoryAsync(folder, backend, ct);
            outcome = kind == MaintenanceKind.Prune
                ? await MaintenanceRunner.PruneAsync(repository, ct)
                : await MaintenanceRunner.CheckAsync(repository, folder.CheckReadDataPercent, ct);
        }
        // Opening failed: the storage is unreachable, the repository is gone, the key does not fit…
        catch (Exception e) when (e is not OperationCanceledException)
        {
            outcome = new MaintenanceOutcome(false, false, $"Could not open the repository: {e.Message}");
        }

        if (outcome.Busy)
        {
            logger.LogInformation("{Kind} of folder {FolderId} postponed: {Message}", kind, folder.Id, outcome.Message);
            return outcome;
        }
        if (kind == MaintenanceKind.Prune) snapshots.Invalidate(folder.Id);
        await RecordMaintenanceAsync(folder, kind, outcome.Ok, outcome.Message, ServerActor);
        if (outcome.Ok) logger.LogInformation("{Kind} of folder {FolderId}: {Message}", kind, folder.Id, outcome.Message);
        return outcome;
    }
}
