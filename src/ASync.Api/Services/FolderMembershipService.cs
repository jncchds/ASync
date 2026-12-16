using ASync.Api.Hubs;
using System.Text.Json;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// Which devices sync a folder, and how: a local path (a Photos, Contacts or Calendars folder: a selection instead), a
/// Mirror direction, pauses, run conditions and the device's own ignore patterns. People attach and detach devices; a
/// device whose "May add folders" is on joins and leaves folders itself, and changes its own settings.
/// </summary>
public class FolderMembershipService(IFolderRepository folders, IStorageBackendRepository backends, IDeviceRepository devices,
    FolderService folderService, ISyncNotifier notifier, TimeProvider clock, ILogger<FolderMembershipService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<ServiceResult<Folder>> AttachDeviceAsync(Folder folder, AttachDeviceRequest req)
    {
        if (req.ExpectedRevision is long expected && expected != folder.Revision) return ServiceResult<Folder>.Fail(FolderService.Conflict, ErrorKind.Conflict);
        var device = await devices.GetAsync(req.DeviceId);
        if (device is null || device.UserId != folder.UserId) return ServiceResult<Folder>.Fail("Choose one of your devices.");
        if (device.RevokedAt is not null)
            return ServiceResult<Folder>.Fail($"\"{device.Name}\" was removed from your account, so its settings cannot change. "
                + "Use Move to… to give them to another device, or remove it from this folder.");
        if (ValidateMembership(folder.Kind, folder.Mode, req.LocalPath, req.Direction) is { } invalid) return ServiceResult<Folder>.Fail(invalid);

        var membership = folder.Devices.FirstOrDefault(d => d.DeviceId == req.DeviceId);
        var isNew = membership is null;
        membership ??= new FolderDevice { FolderId = folder.Id, DeviceId = device.Id, Device = device, AttachedAt = Now };
        if (ApplyPlace(folder, membership, device, req.LocalPath, req.Media, req.Collections) is { } badPlace) return ServiceResult<Folder>.Fail(badPlace);
        if (ApplyExcludes(folder, membership, req.Excludes) is { } badExcludes) return ServiceResult<Folder>.Fail(badExcludes);
        if (isNew) folder.Devices.Add(membership);
        membership.Direction = folder.Mode == SyncMode.Mirror ? req.Direction : null;
        if (membership.Paused && !req.Paused) membership.AttachedAt = Now; // resumed: overdue detection starts afresh
        membership.Paused = req.Paused;
        Apply(membership, req.Conditions);
        await folderService.SaveAndNotifyAsync(folder);
        if (isNew) logger.LogInformation("Device {DeviceId} was added to folder {FolderId}.", device.Id, folder.Id);
        return ServiceResult<Folder>.Ok(folder);
    }

    public async Task<ServiceResult<Folder>> DetachDeviceAsync(Folder folder, Guid deviceId)
    {
        var membership = folder.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (membership is null) return ServiceResult<Folder>.Fail("That device is not part of this folder.");
        await folders.RemoveDeviceAsync(membership);
        folder.Devices.Remove(membership);
        await folderService.SaveAndNotifyAsync(folder, extraDevices: [deviceId]);
        logger.LogInformation("Device {DeviceId} was removed from folder {FolderId}.", deviceId, folder.Id);
        return ServiceResult<Folder>.Ok(folder);
    }

    /// <summary>A device changing its own settings for a folder.</summary>
    public async Task<ServiceResult<Folder>> UpdateMembershipAsync(FolderDevice membership, UpdateDeviceFolderRequest req)
    {
        var folder = membership.Folder!;
        if (req.ExpectedRevision is long expected && expected != folder.Revision) return ServiceResult<Folder>.Fail(FolderService.Conflict, ErrorKind.Conflict);
        var path = req.LocalPath?.Trim() ?? membership.LocalPath;
        var direction = req.Direction ?? membership.Direction;
        if (ValidateMembership(folder.Kind, folder.Mode, path, direction) is { } invalid) return ServiceResult<Folder>.Fail(invalid);
        var device = membership.Device ?? await devices.GetAsync(membership.DeviceId);
        if (device is null) return ServiceResult<Folder>.Fail("This device was removed from the account.");
        if (ApplyPlace(folder, membership, device, path, req.Media, req.Collections) is { } badPlace) return ServiceResult<Folder>.Fail(badPlace);
        if (ApplyExcludes(folder, membership, req.Excludes) is { } badExcludes) return ServiceResult<Folder>.Fail(badExcludes);
        membership.Direction = folder.Mode == SyncMode.Mirror ? direction : null;
        if (req.Paused is bool paused)
        {
            if (membership.Paused && !paused) membership.AttachedAt = Now; // resumed: overdue detection starts afresh
            membership.Paused = paused;
        }
        Apply(membership, req.Conditions);
        await folderService.SaveAndNotifyAsync(folder, extraDevices: [membership.DeviceId]);
        return ServiceResult<Folder>.Ok(folder);
    }

    internal static string? ValidateMembership(FolderKind kind, SyncMode mode, string? localPath, MirrorDirection? direction)
    {
        if (kind is FolderKind.Photos or FolderKind.Contacts or FolderKind.Calendars) return null; // a selection instead of a path (ApplyPlace)
        if (string.IsNullOrWhiteSpace(localPath) || localPath.Length > 1000) return "Choose the folder's location on the device.";
        if (mode == SyncMode.Mirror && direction is null) return "Choose whether this device uploads or downloads.";
        return null;
    }

    // ── Devices adding folders themselves ────────────────────────────────────

    /// <summary>What a device whose "May add folders" is off is told (403).</summary>
    public const string DeviceMayNotAddFolders =
        "Adding folders from this device is turned off. Allowed in the web UI under Devices (\"May add folders\").";

    /// <summary>Null when the device may add, join and leave folders; otherwise why not.</summary>
    public static string? DeviceMayAddFolders(Device? device) =>
        device is null || device.RevokedAt is not null ? "This device was removed from the account."
        : !device.MayAddFolders ? DeviceMayNotAddFolders
        : null;

    private const string AlreadyMember = "This device already syncs this folder.";

    /// <summary>
    /// The device joins one of its owner's folders: <see cref="AttachDeviceAsync"/> for itself only, refusing a folder it is
    /// already part of (its own settings change with <see cref="UpdateMembershipAsync"/>).
    /// </summary>
    public Task<ServiceResult<Folder>> JoinAsync(Folder folder, Device device, DeviceJoinFolderRequest req)
    {
        if (folder.UserId != device.UserId) return Task.FromResult(ServiceResult<Folder>.Fail("Choose one of your folders."));
        if (folder.Devices.Any(d => d.DeviceId == device.Id)) return Task.FromResult(ServiceResult<Folder>.Fail(AlreadyMember, ErrorKind.Conflict));
        return AttachDeviceAsync(folder, new AttachDeviceRequest(device.Id, req.LocalPath ?? "", req.Direction, ExpectedRevision: req.ExpectedRevision,
            Media: req.Media, Collections: req.Collections, Excludes: req.Excludes));
    }

    /// <summary>The owner's folders a device may join (it is not part of them yet), and the back-ends it may create folders on.</summary>
    public async Task<DeviceFolderOptionsDto> OptionsAsync(Device? maybe)
    {
        if (DeviceMayAddFolders(maybe) is { } refusal || maybe is not { } device) return new DeviceFolderOptionsDto(false, DeviceMayAddFolders(maybe), [], []);
        var storages = (await backends.GetVisibleAsync(device.UserId))
            .Where(b => StorageBackendService.CanUse(b, device.UserId))
            .OrderBy(b => b.IsShared).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(b => new DeviceStorageOptionDto(b.Id, b.Name, b.Type, b.IsShared))
            .ToList();
        var joinable = (await folders.GetForUserAsync(device.UserId))
            .Where(f => f.Devices.All(d => d.DeviceId != device.Id))
            .Select(f => new DeviceJoinableFolderDto(f.Id, f.Name, f.Mode, f.Encryption, f.Kind, f.StorageBackend?.Name ?? "", f.RootPath, f.RepositoryReady,
                [.. f.Devices.Where(d => d.Device?.RevokedAt is null).Select(d => d.Device?.Name ?? "").Order(StringComparer.CurrentCultureIgnoreCase)]))
            .ToList();
        return new DeviceFolderOptionsDto(true, null, storages, joinable);
    }

    public async Task RecordReportAsync(FolderDevice membership, SyncReportRequest report)
    {
        membership.LastSyncAt = Now;
        membership.LastSyncOk = report.Ok;
        if (report.Ok)
        {
            membership.LastSuccessAt = Now;
            membership.ConsecutiveFailures = 0;
            membership.FailingSince = null;
        }
        else
        {
            membership.ConsecutiveFailures++;
            membership.FailingSince ??= Now;
        }
        var message = report.Message ?? (report.Ok
            ? $"{report.Uploaded} up, {report.Downloaded} down, {report.Deleted} deleted{(report.Conflicts > 0 ? $", {report.Conflicts} conflicts" : "")}"
            : "Failed");
        membership.LastSyncMessage = message.Length > 1000 ? message[..1000] : message;
        if (report is { Ok: true, Media: { } media } && membership.Folder?.Kind == FolderKind.Photos)
            (membership.MediaPhotos, membership.MediaVideos, membership.MediaBytes) = (Math.Max(0, media.Photos), Math.Max(0, media.Videos), Math.Max(0, media.Bytes));
        if (report is { Ok: true, Collections: { } items } && membership.Folder?.Kind is FolderKind.Contacts or FolderKind.Calendars)
            (membership.MediaPhotos, membership.MediaVideos, membership.MediaBytes) = (Math.Max(0, items.Items), Math.Max(0, items.Collections), Math.Max(0, items.Bytes));
        await folders.SaveAsync();
        var context = DeviceActivityService.Context(report.Trigger, report.Status);
        if (report.Ok) logger.LogInformation("Device {DeviceId} finished syncing folder {FolderId}: {Message}{Context}", membership.DeviceId, membership.FolderId, membership.LastSyncMessage, context);
        else logger.LogWarning("Device {DeviceId} could not sync folder {FolderId}: {Message}{Context}", membership.DeviceId, membership.FolderId, membership.LastSyncMessage, context);
        await notifier.ToUserAsync(membership.Folder!.UserId, SyncEvents.FolderStatus, membership.FolderId, membership.DeviceId);
    }

    // ── Rules ───────────────────────────────────────────────────────────────

    /// <summary>Which devices can back up a photo library, contacts and calendars (the server decides by the platform the device enrolled with).</summary>
    public static bool HasPhotoLibrary(DevicePlatform platform) => platform is DevicePlatform.Android or DevicePlatform.IOS;

    public const string NoPhotoLibrary = "Only phones back up their photos (the ASync app on Android and iOS). Computers back up a Pictures folder as files.";

    /// <summary>What a computer is told for a Contacts or Calendars folder (400).</summary>
    public static string NoPhoneData(FolderKind kind) => kind == FolderKind.Contacts
        ? "Only phones back up their contacts (the ASync app on Android; iOS later)."
        : "Only phones back up their calendars (the ASync app on Android; iOS later).";

    /// <summary>
    /// The membership's place on the device: a local path, or for a Photos folder its media selection (the path is then empty).
    /// <paramref name="media"/> null keeps the saved selection (everything for a new one).
    /// </summary>
    internal static string? ApplyPlace(Folder folder, FolderDevice m, Device device, string? localPath, MediaSelectionDto? media,
        CollectionSelectionDto? collections = null)
    {
        if (folder.Kind is FolderKind.Contacts or FolderKind.Calendars)
        {
            if (!HasPhotoLibrary(device.Platform)) return NoPhoneData(folder.Kind);
            var chosen = collections ?? FolderMapper.Collections(folder.Kind, m) ?? CollectionSelectionDto.Everything;
            if (chosen.Problem(folder.Kind) is { } problem) return problem;
            chosen = chosen with
            {
                Collections = chosen.All ? [] : [.. chosen.Collections!.DistinctBy(c => c.Id).Select(c => new CollectionRef(c.Id.Trim(), (c.Name ?? "").Trim()))],
                PastDays = folder.Kind == FolderKind.Calendars ? chosen.PastDays : null,
            };
            m.MediaSelectionJson = JsonSerializer.Serialize(chosen, JsonSerializerOptions.Web);
            m.LocalPath = "";
            return null;
        }
        if (folder.Kind == FolderKind.Photos)
        {
            if (!HasPhotoLibrary(device.Platform)) return NoPhotoLibrary;
            var selection = media ?? FolderMapper.Media(folder.Kind, m) ?? MediaSelectionDto.Everything;
            if (selection.Problem() is { } problem) return problem;
            selection = selection with
            {
                Albums = selection.All ? [] : [.. selection.Albums!.DistinctBy(a => a.Id).Select(a => new MediaAlbumRef(a.Id.Trim(), (a.Name ?? "").Trim()))],
                Since = selection.Since is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : null,
            };
            m.MediaSelectionJson = JsonSerializer.Serialize(selection, JsonSerializerOptions.Web);
            m.LocalPath = "";
            return null;
        }
        m.MediaSelectionJson = null;
        m.LocalPath = (localPath ?? "").Trim();
        return null;
    }

    /// <summary>A device's own ignore patterns; null keeps them. Photos, Contacts and Calendars folders have none.</summary>
    internal static string? ApplyExcludes(Folder folder, FolderDevice m, string[]? excludes)
    {
        if (folder.Kind is FolderKind.Photos or FolderKind.Contacts or FolderKind.Calendars)
        {
            m.Excludes = [];
            return null;
        }
        if (excludes is null) return null;
        if (ValidateExcludes(excludes) is { } invalid) return invalid;
        m.Excludes = ExcludeRules.Clean(excludes);
        return null;
    }

    internal static string? ValidateExcludes(string[]? excludes)
    {
        var clean = ExcludeRules.Clean(excludes);
        if (clean.Length > ExcludeRules.MaxPatterns) return "At most 200 patterns ignored on a device.";
        if (clean.Any(e => e.Length > 1000)) return "An ignore pattern may have at most 1000 characters.";
        return null;
    }

    private static void Apply(FolderDevice m, RunConditionsDto? conditions)
    {
        if (conditions is null) return;
        (m.UnmeteredOnly, m.ChargingOnly, m.BatteryNotLow) = (conditions.UnmeteredOnly, conditions.ChargingOnly, conditions.BatteryNotLow);
    }
}
