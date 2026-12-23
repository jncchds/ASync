using System.Security.Cryptography;
using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Crypto;
using ASync.Engine.Maintenance;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.DataProtection;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Api.Services;

/// <summary>
/// Creating, changing and deleting folders. Rules:
/// <list type="bullet">
/// <item>Mode, encryption, kind, back-end and root path are fixed once created (the data on storage depends on them).</item>
/// <item>End-to-end encryption, and the Photos/Contacts/Calendars kinds, are Backup-only.</item>
/// <item>Two folders never overlap on one back-end (neither root contains the other).</item>
/// <item>A Transport Backup folder gets its repository at creation, with a server-held key and a recovery key that is
///   shown to the person once (so the backups survive losing this server's database). An end-to-end one waits for its
///   first device to create it with the user's passphrase (<see cref="Folder.RepositoryReady"/>). See <see cref="BackupRepositoryService"/>.</item>
/// <item>A Backup folder created on a directory that already holds a repository takes it over, snapshots included:
///   a Transport one given that repository's recovery key, an end-to-end one as it is (its devices unlock it).</item>
/// <item>Every change bumps <see cref="Folder.Revision"/> and tells the folder's devices (<c>config.changed</c>).
///   Edits may send the revision they started from; a mismatch is a conflict (409).</item>
/// </list>
/// </summary>
public class FolderService(
    IFolderRepository folders, IStorageBackendRepository backends, FolderBackendCache backendCache, BackupRepositoryService repositories,
    ISyncNotifier notifier, TimeProvider clock, ILogger<FolderService> logger, UserAreaService areas, IPurgeJobRepository? purges = null, Push.PushQueue? push = null)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ── Create, update, delete ───────────────────────────────────────────────

    /// <summary>A new folder, and the recovery key of the repository made for it (shown to the person once; null when none was made).</summary>
    public record CreatedFolder(Folder Folder, string? RecoveryKey);

    /// <summary>
    /// The device that creates a folder itself: attached at once at <paramref name="LocalPath"/>, in the same
    /// save as the folder, and named as where the folder came from.
    /// </summary>
    public record FirstDevice(Device Device, string LocalPath, MirrorDirection? Direction, MediaSelectionDto? Media = null,
        CollectionSelectionDto? Collections = null, string[]? Excludes = null);

    /// <summary>
    /// Creates a folder of <paramref name="userId"/>: the web UI's, or a device's (<paramref name="firstDevice"/>, which must
    /// belong to that person and be allowed to; the caller checks <see cref="FolderMembershipService.DeviceMayAddFolders"/>). The same rules for both.
    /// </summary>
    public async Task<ServiceResult<CreatedFolder>> CreateAsync(int userId, SaveFolderRequest req, CancellationToken ct, FirstDevice? firstDevice = null)
    {
        if (firstDevice is not null)
        {
            if (firstDevice.Device.UserId != userId || firstDevice.Device.RevokedAt is not null)
                return ServiceResult<CreatedFolder>.Fail("Choose one of your devices.");
            // Before anything is made on the storage: a refused membership must not leave a repository behind.
            if (FolderMembershipService.ValidateMembership(req.Kind, req.Mode, firstDevice.LocalPath, firstDevice.Direction) is { } badMembership)
                return ServiceResult<CreatedFolder>.Fail(badMembership);
            if (req.Kind == FolderKind.Photos && (!FolderMembershipService.HasPhotoLibrary(firstDevice.Device.Platform) ? FolderMembershipService.NoPhotoLibrary : (firstDevice.Media ?? MediaSelectionDto.Everything).Problem()) is { } badMedia)
                return ServiceResult<CreatedFolder>.Fail(badMedia);
            if (req.Kind is FolderKind.Contacts or FolderKind.Calendars
                && (!FolderMembershipService.HasPhotoLibrary(firstDevice.Device.Platform) ? FolderMembershipService.NoPhoneData(req.Kind) : (firstDevice.Collections ?? CollectionSelectionDto.Everything).Problem(req.Kind)) is { } badCollections)
                return ServiceResult<CreatedFolder>.Fail(badCollections);
            if (FolderMembershipService.ValidateExcludes(firstDevice.Excludes) is { } badExcludes) return ServiceResult<CreatedFolder>.Fail(badExcludes);
        }
        var backend = await backends.GetAsync(req.StorageBackendId);
        if (backend is null || !StorageBackendService.CanUse(backend, userId))
            return ServiceResult<CreatedFolder>.Fail("Choose one of your storage back-ends.");
        string root;
        try { root = StoragePath.Normalize(req.RootPath ?? ""); }
        catch (ArgumentException e) { return ServiceResult<CreatedFolder>.Fail(e.Message); }
        if (root.Length == 0) return ServiceResult<CreatedFolder>.Fail("Choose a directory on the storage for this folder, e.g. \"photos\".");
        if (root.Split('/')[0] == ".async") return ServiceResult<CreatedFolder>.Fail("That directory name is reserved.");
        if (ValidateCommon(req) is { } invalid) return ServiceResult<CreatedFolder>.Fail(invalid);
        if (req.Kind != FolderKind.Files && req.Mode != SyncMode.Backup)
            return ServiceResult<CreatedFolder>.Fail("Photos, contacts and calendars are backed up (Backup mode).");
        var adoptWith = string.IsNullOrWhiteSpace(req.RecoveryKey) ? null : req.RecoveryKey.Trim();
        if (adoptWith is not null && req.Encryption != FolderEncryption.Transport)
            return ServiceResult<CreatedFolder>.Fail(req.Encryption == FolderEncryption.EndToEnd
                ? "An end-to-end folder needs no recovery key here: create it, and its devices unlock the existing repository with `async-cli unlock`."
                : "An unencrypted folder needs no recovery key: what is in the directory is adopted as it is.");

        var area = await areas.ForAsync(backend, userId);
        // Folders of this user on this back-end, also in an earlier directory of theirs, so each can be moved into the present one (on a shared back-end, other users have their own areas).
        foreach (var other in await folders.GetOnBackendAsync(backend.Id))
        {
            if (backend.IsShared && other.UserId != userId) continue;
            if (Overlaps(other.RootPath, root))
                return ServiceResult<CreatedFolder>.Fail($"\"{root}\" overlaps the folder \"{other.Name}\" ({other.RootPath}) on this storage.");
        }
        // A deleted folder's data still being removed there would take the new folder's data with it.
        if (purges is not null && PurgeService.BeingPurged(await purges.GetUnfinishedAsync(), backend, StoragePath.Combine(area, root)))
            return ServiceResult<CreatedFolder>.Fail($"The data of a deleted folder in \"{root}\" is still being removed. Try again when that has finished.");

        var folder = new Folder
        {
            UserId = userId,
            Name = req.Name.Trim(),
            Mode = req.Mode,
            Encryption = req.Encryption,
            Kind = req.Kind,
            Layout = FolderLayout.Open,
            StorageBackendId = backend.Id,
            StorageBackend = backend,
            StorageArea = area,
            RootPath = root,
            Revision = 1,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        Apply(folder, req);
        if (firstDevice is { } first)
        {
            var membership = new FolderDevice
            {
                DeviceId = first.Device.Id, Device = first.Device,
                Direction = folder.Mode == SyncMode.Mirror ? first.Direction : null, AttachedAt = Now,
            };
            FolderMembershipService.ApplyPlace(folder, membership, first.Device, first.LocalPath, first.Media, first.Collections); // validated above
            FolderMembershipService.ApplyExcludes(folder, membership, first.Excludes);
            folder.Devices.Add(membership);
        }

        string? recoveryKey = null;
        if (folder.Encryption != FolderEncryption.EndToEnd)
        {
            try
            {
                (folder.ProtectedRepositoryKey, recoveryKey, folder.RecoveryKeyCreatedAt) = await repositories.SetUpAsync(folder, adoptWith, ct);
            }
            catch (RepositorySetupException e)
            {
                return ServiceResult<CreatedFolder>.Fail(e.Message);
            }
            // Any storage failure (SDK exceptions such as AmazonS3Exception included) is a message for the user, not a 500.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return ServiceResult<CreatedFolder>.Fail($"Could not set the folder up on the storage: {e.Message}");
            }
            folder.RepositoryReady = true;
        }
        else
        {
            // End-to-end: a device creates the history store, unless one is already there (a folder re-created after
            // losing the server's database): then its devices unlock it with the passphrase or recovery key.
            folder.RepositoryReady = await repositories.ExistsAsync(folder, ct);
        }

        await folders.AddAsync(folder);
        if (adoptWith is not null)
            logger.LogInformation("Folder {FolderId} took over the existing repository at {Root} on back-end {BackendId}.",
                folder.Id, folder.RootPath, folder.StorageBackendId);
        if (firstDevice is not null)
            logger.LogInformation("Folder {FolderId} ({Mode}) was created by device {DeviceId} for user {UserId}.",
                folder.Id, folder.Mode, firstDevice.Device.Id, userId);
        else
            logger.LogInformation("Folder {FolderId} ({Mode}) was created by user {UserId}.", folder.Id, folder.Mode, userId);
        // The owner's other pages, and the device that made it (its agent loads the new folder).
        await notifier.ToDevicesAsync(folder.Devices.Select(d => d.DeviceId), SyncEvents.ConfigChanged);
        await notifier.ToUserAsync(userId, SyncEvents.ConfigChanged);
        return ServiceResult<CreatedFolder>.Ok(new CreatedFolder(folder, recoveryKey));
    }

    public async Task<ServiceResult<Folder>> UpdateAsync(Folder folder, SaveFolderRequest req)
    {
        if (req.ExpectedRevision is long expected && expected != folder.Revision)
            return ServiceResult<Folder>.Fail(Conflict, ErrorKind.Conflict);
        if (req.Mode != folder.Mode || req.Encryption != folder.Encryption || req.Kind != folder.Kind
            || req.StorageBackendId != folder.StorageBackendId || StoragePath.Normalize(req.RootPath ?? "") != folder.RootPath)
            return ServiceResult<Folder>.Fail("Mode, encryption, kind, storage and directory cannot change. Create a new folder instead.");
        if (ValidateCommon(req) is { } invalid) return ServiceResult<Folder>.Fail(invalid);

        folder.Name = req.Name.Trim();
        Apply(folder, req);
        await SaveAndNotifyAsync(folder);
        logger.LogInformation("The settings of folder {FolderId} were changed.", folder.Id);
        return ServiceResult<Folder>.Ok(folder);
    }

    internal const string Conflict = "Someone changed this folder in the meantime. Reload it and apply your change again.";

    /// <summary>Deletes the folder; with <paramref name="purge"/>, the job that removes its stored data is saved with it.</summary>
    public async Task DeleteAsync(Folder folder, PurgeJob? purge = null)
    {
        var deviceIds = folder.Devices.Select(d => d.DeviceId).ToList();
        await folders.DeleteAsync(folder, purge);
        await backendCache.ForgetAsync(folder.Id);
        logger.LogInformation("Folder {FolderId} ({Name}) of user {UserId} was deleted.", folder.Id, folder.Name, folder.UserId);
        await notifier.ToDevicesAsync(deviceIds, SyncEvents.ConfigChanged);
    }

    private static string? ValidateCommon(SaveFolderRequest req)
    {
        var name = req.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return "A name of 1–100 characters is required.";
        if (req.IntervalMinutes is < 1 or > 60 * 24 * 31) return "The sync interval must be between 1 minute and 31 days.";
        if (req.VersionsKeepDays is < 0 or > 3650 || req.TrashKeepDays is < 0 or > 3650) return "Keep versions and trash for 0–3650 days.";
        if (req.Excludes is { Length: > ExcludeRules.MaxPatterns }) return "At most 200 exclude patterns.";
        if (req.PruneIntervalDays is < 0 or > 3650 || req.CheckIntervalDays is < 0 or > 3650)
            return "Free space and verify every 0–3650 days (0 = never).";
        if (req.CheckReadDataPercent is < 0 or > 100) return "A check reads back 0–100% of the data.";
        if (req.ChangeDelaySeconds is < 1 or > ChangeDelayDefaults.Limit)
            return "The wait after changes must be between 1 second and 1 day.";
        if (req.ChangeMaxDelaySeconds < req.ChangeDelaySeconds || req.ChangeMaxDelaySeconds > ChangeDelayDefaults.Limit)
            return "The longest wait after changes must be at least the wait itself, and at most 1 day.";
        if (req.FullRescanHours is < 1 or > ChangeDelayDefaults.FullRescanLimitHours)
            return "A full rescan must come every 1 hour to 30 days.";
        if (req.Kind == FolderKind.Photos && PathTemplates.Problem(req.PathTemplate) is { } badTemplate) return badTemplate;
        return null;
    }

    private static void Apply(Folder folder, SaveFolderRequest req)
    {
        folder.IntervalMinutes = req.IntervalMinutes;
        folder.Excludes = ExcludeRules.Clean(req.Excludes);
        folder.RetentionJson = JsonSerializer.Serialize(req.Retention ?? new RetentionDto(), JsonSerializerOptions.Web);
        folder.VersionsKeepDays = req.VersionsKeepDays;
        folder.TrashKeepDays = req.TrashKeepDays;
        folder.PruneIntervalDays = req.PruneIntervalDays;
        folder.CheckIntervalDays = req.CheckIntervalDays;
        folder.CheckReadDataPercent = req.CheckReadDataPercent;
        folder.ChangeDelaySeconds = req.ChangeDelaySeconds;
        folder.ChangeMaxDelaySeconds = req.ChangeMaxDelaySeconds;
        folder.FullRescanHours = req.FullRescanHours;
        // Photos: where new photos go (those already stored keep their place).
        folder.PathTemplate = folder.Kind == FolderKind.Photos && !string.IsNullOrWhiteSpace(req.PathTemplate) ? req.PathTemplate.Trim() : null;
    }

    private static bool Overlaps(string a, string b) =>
        a == b || a.StartsWith(b + "/", StringComparison.Ordinal) || b.StartsWith(a + "/", StringComparison.Ordinal);

    public async Task MarkRepositoryReadyAsync(Folder folder)
    {
        folder.RepositoryReady = true;
        await SaveAndNotifyAsync(folder);
        logger.LogInformation("End-to-end repository of folder {FolderId} initialised by a device.", folder.Id);
    }

    /// <summary>
    /// Content changed on one device: tell the folder's other devices, and wake those that download changes but have no
    /// live connection (UnifiedPush; checked when the wake is sent).
    /// </summary>
    public Task NotifyChangedAsync(Folder folder, Guid originDeviceId)
    {
        push?.FolderChanged(folder, originDeviceId);
        return notifier.ToDevicesAsync(folder.Devices.Select(d => d.DeviceId).Where(id => id != originDeviceId),
            SyncEvents.FolderChanged, folder.Id, originDeviceId);
    }

    /// <summary>Saves a settings change: bumps the revision and tells the folder's devices and the owner's pages.</summary>
    public async Task SaveAndNotifyAsync(Folder folder, IEnumerable<Guid>? extraDevices = null)
    {
        folder.Revision++;
        folder.UpdatedAt = Now;
        await folders.SaveAsync();
        await notifier.ToDevicesAsync(folder.Devices.Select(d => d.DeviceId).Concat(extraDevices ?? []), SyncEvents.ConfigChanged);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.ConfigChanged);
    }
}
