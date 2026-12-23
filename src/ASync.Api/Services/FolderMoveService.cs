using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Storage;

namespace ASync.Api.Services;

/// <summary>
/// Moves a folder's data on a shared back-end into the owner's directory as the back-end names it now
/// (<see cref="StorageBackend.UserFolders"/>): a conversion of the kind <see cref="ConversionKind.Location"/>, run by
/// <see cref="HostedServices.ConversionWorker"/>. Nothing is decrypted, so end-to-end folders move too.
/// <list type="number">
/// <item>The folder's devices pause it; the job waits until no device syncs it and nothing holds its repository.</item>
/// <item>The folder's storage is closed to everyone (<see cref="FolderBackendCache"/>), requests under way finish first, and
///   <see cref="FolderConversionDto.Moving"/> is saved: from here on nobody sees the half-moved tree, also after a restart. A device
///   that did would take the missing files for deleted ones.</item>
/// <item>The files are moved one by one. A job that broke off goes on with those that are left.</item>
/// <item><see cref="Folder.StorageArea"/> changes, and the folder opens again.</item>
/// </list>
/// </summary>
public class FolderMoveService(
    IFolderRepository folders, StorageBackendService storage, UserAreaService areas, FolderBackendCache cache, PurgeService purges,
    IPurgeJobRepository purgeJobs, IUploadSessionRepository uploads, SnapshotService snapshots, ISyncNotifier notifier, TimeProvider clock,
    ILogger<FolderMoveService> logger)
{
    /// <summary>How long the job waits for requests under way before it opens the folder again and tries later.</summary>
    public TimeSpan QuietWait { get; init; } = TimeSpan.FromSeconds(20);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Whether the folder's files are between two places right now.</summary>
    public static bool IsMoving(Folder folder) => FolderMapper.Conversion(folder) is { Running: true, Moving: true };

    public async Task<ServiceResult<FolderConversionDto>> StartAsync(Folder folder, CancellationToken ct)
    {
        if (FolderMapper.Conversion(folder) is { Running: true })
            return ServiceResult<FolderConversionDto>.Fail("A conversion of this folder is under way already.");
        if (folder.StorageBackend is not { IsShared: true } backend)
            return ServiceResult<FolderConversionDto>.Fail("Only folders on shared storage are kept in a directory per user.");
        var target = await areas.ForAsync(backend, folder.UserId);
        if (target == folder.StorageArea) return ServiceResult<FolderConversionDto>.Fail("The folder is there already.");

        var to = StoragePath.Combine(target, folder.RootPath);
        if (PurgeService.BeingPurged(await purgeJobs.GetUnfinishedAsync(), backend, to))
            return ServiceResult<FolderConversionDto>.Fail($"The data of a deleted folder in \"{to}\" is still being removed. Try again when that has finished.");
        // Another back-end row may point at the same place.
        var there = purges.NewJob(folder, folder.UserId, null);
        there.StorageArea = target;
        if (await purges.OverlapAsync(there) is not null)
            return ServiceResult<FolderConversionDto>.Fail($"Another folder keeps its data in or around \"{to}\".");
        try
        {
            await using var root = storage.Open(backend);
            await foreach (var e in root.ListAsync(to, recursive: true, ct))
                if (!e.IsDirectory)
                    return ServiceResult<FolderConversionDto>.Fail($"There are files in \"{to}\" already. Move or delete them on the storage first.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ServiceResult<FolderConversionDto>.Fail($"Could not read the storage: {e.Message}");
        }

        var move = new FolderConversionDto(ConversionKind.Location, folder.Encryption, null, FolderConversionDto.Server, Running: true,
            "Starting", 0, 0, null, Now, null, Target: target);
        Set(folder, move);
        folder.Revision++;
        folder.UpdatedAt = Now;
        await folders.SaveAsync();
        logger.LogInformation("Moving folder {FolderId} from {From} to {To} started.", folder.Id, FolderMapper.StorageLocation(folder), to);
        await NotifyAsync(folder, configChanged: true);
        return ServiceResult<FolderConversionDto>.Ok(move);
    }

    /// <summary>Runs (or continues) the job; the worker calls it, again every minute while it waits or after a failure.</summary>
    public async Task RunAsync(Folder folder, Func<FolderConversionDto, Task> saveProgress, CancellationToken ct)
    {
        if (FolderMapper.Conversion(folder) is not { Running: true, Kind: ConversionKind.Location, Target: { } target } move) return;
        var backend = folder.StorageBackend ?? throw new InvalidOperationException("Load the folder with its storage back-end.");
        try
        {
            if (move.Moving) cache.Hold(folder.Id); // broken off earlier: requests are refused since then
            else
            {
                if (await CloseAsync(folder, ct) is { } busy)
                {
                    cache.Release(folder.Id);
                    Set(folder, move with { Step = $"Waiting: {busy}", Error = null });
                    await folders.SaveAsync();
                    await NotifyAsync(folder, configChanged: false);
                    return;
                }
                move = move with { Moving = true, Step = "Moving files", Error = null };
                Set(folder, move);
                await folders.SaveAsync();
            }

            await using var root = storage.Open(backend);
            await using (var reporter = new ProgressReporter<StorageTree.MoveProgress>(p =>
            {
                move = move with { Step = "Moving files", Done = p.Done, Total = p.Total, Error = null };
                return saveProgress(move);
            }, logger, ct))
                await StorageTree.MoveAsync(root, StoragePath.Combine(folder.StorageArea, folder.RootPath), StoragePath.Combine(target, folder.RootPath), reporter, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Moving folder {FolderId} failed; it will be tried again.", folder.Id);
            if (!move.Moving) cache.Release(folder.Id);
            Set(folder, move with { Error = e.Message.Length > 500 ? e.Message[..500] : e.Message });
            await folders.SaveAsync();
            await NotifyAsync(folder, configChanged: false);
            return;
        }

        folder.StorageArea = target;
        Set(folder, move with { Running = false, Moving = false, Step = "Done", Done = move.Total, Error = null, Finished = Now });
        folder.Revision++;
        folder.UpdatedAt = Now;
        await folders.SaveAsync();
        snapshots.Invalidate(folder.Id);
        await cache.MovedAsync(folder.Id, target);
        logger.LogInformation("Folder {FolderId} is now in {Location}.", folder.Id, FolderMapper.StorageLocation(folder));
        await NotifyAsync(folder, configChanged: true);
    }

    /// <summary>Closes the folder's storage once nothing uses it; otherwise says what does (the caller opens it again).</summary>
    private async Task<string?> CloseAsync(Folder folder, CancellationToken ct)
    {
        var job = purges.NewJob(folder, folder.UserId, null);
        await using var raw = purges.Open(job);
        if (await purges.BusyAsync(job, raw, ct) is { } busy) return busy;
        cache.Hold(folder.Id);
        if (!await cache.QuietAsync(folder.Id, QuietWait, ct)) return "Files of this folder are being read or written.";
        // A run may have started between the first look and the closing.
        if (await purges.BusyAsync(job, raw, ct) is { } started) return started;

        // Unfinished uploads are tied to the old place; the devices start them again.
        await using var root = new PrefixedBackend(raw, folder.RootPath, ownsInner: false);
        foreach (var session in await uploads.GetForFolderAsync(folder.Id))
        {
            try { await PartUploads.For(root).AbortPartsAsync(session.Path, session.Handle, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(LogEvents.Internal, "Could not abort upload {Id} on the storage: {Message}", session.Id, e.Message);
            }
            await uploads.DeleteAsync(session.Id);
        }
        return null;
    }

    private static void Set(Folder folder, FolderConversionDto move) => folder.ConversionJson = JsonSerializer.Serialize(move, JsonSerializerOptions.Web);

    private async Task NotifyAsync(Folder folder, bool configChanged)
    {
        if (configChanged) await notifier.ToDevicesAsync(folder.Devices.Select(d => d.DeviceId), SyncEvents.ConfigChanged);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.FolderStatus, folder.Id);
    }
}
