using System.Text.Json;
using ASync.Contracts;
using ASync.Core.Models;
using ASync.Engine.Maintenance;

namespace ASync.Api.Services;

/// <summary>Folders and memberships as the API shows them, and the settings stored as JSON on them.</summary>
public static class FolderMapper
{
    public static RetentionDto Retention(Folder f) =>
        JsonSerializer.Deserialize<RetentionDto>(f.RetentionJson, JsonSerializerOptions.Web) ?? new RetentionDto();

    public static RetentionPolicy Policy(RetentionDto r) => new()
    {
        Last = r.Last, Hourly = r.Hourly, Daily = r.Daily, Weekly = r.Weekly, Monthly = r.Monthly, Yearly = r.Yearly,
        Within = r.WithinHours is int h and > 0 ? TimeSpan.FromHours(h) : null,
    };

    public static FolderDto ToDto(Folder f) => new(
        f.Id, f.Name, f.Mode, f.Encryption, f.Kind, f.StorageBackendId, f.StorageBackend?.Name ?? "", f.RootPath,
        f.IntervalMinutes, f.Excludes, Retention(f), f.VersionsKeepDays, f.TrashKeepDays, f.Revision, f.RepositoryReady,
        [.. f.Devices.OrderBy(d => d.Device?.Name).Select(d => new FolderDeviceDto(
            d.DeviceId, d.Device?.Name ?? "", d.Device?.Platform ?? DevicePlatform.Unknown, d.LocalPath, d.Direction, d.Paused,
            d.LastSyncAt, d.LastSyncOk, d.LastSyncMessage, Conditions(d), Media(f.Kind, d), MediaCounts(f.Kind, d),
            Collections(f.Kind, d), CollectionCounts(f.Kind, d), Excludes: d.Excludes))],
        f.CreatedAt, f.PruneIntervalDays, f.CheckIntervalDays, f.CheckReadDataPercent,
        f.LastPruneAt is { } pruned ? new MaintenanceStatusDto(pruned, f.LastPruneOk == true, f.LastPruneMessage, f.LastPruneBy) : null,
        f.LastCheckAt is { } checkedAt ? new MaintenanceStatusDto(checkedAt, f.LastCheckOk == true, f.LastCheckMessage, f.LastCheckBy) : null,
        f.RecoveryKeyCreatedAt,
        ChangeDelaySeconds: f.ChangeDelaySeconds, ChangeMaxDelaySeconds: f.ChangeMaxDelaySeconds, FullRescanHours: f.FullRescanHours, Layout: f.Layout,
        PathTemplate: f.PathTemplate, Conversion: Conversion(f),
        LastFileCheck: f.LastFileCheckAt is { } files ? new MaintenanceStatusDto(files, f.LastFileCheckOk == true, f.LastFileCheckMessage, FolderMaintenanceService.ServerActor) : null,
        Location: StorageLocation(f));

    public static DeviceFolderDto ToDeviceDto(Folder f, FolderDevice m) => new(
        f.Id, f.Name, f.Mode, f.Encryption, f.Kind, f.IntervalMinutes, f.Excludes, Retention(f), f.VersionsKeepDays, f.TrashKeepDays,
        f.Revision, f.RepositoryReady, m.LocalPath, m.Direction, m.Paused || Conversion(f) is { Running: true }, // devices pause during a conversion
        Conditions(m), Media(f.Kind, m), Collections(f.Kind, m),
        f.ChangeDelaySeconds, f.ChangeMaxDelaySeconds, f.FullRescanHours, m.Excludes, f.Layout, f.PathTemplate,
        Conversion(f) is { Kind: not ConversionKind.Location } conversion ? conversion : null); // apps before 1.11 cannot read that kind

    /// <summary>The folder's running or last conversion job, or null.</summary>
    public static FolderConversionDto? Conversion(Folder f) =>
        f.ConversionJson is { } json ? JsonSerializer.Deserialize<FolderConversionDto>(json, JsonSerializerOptions.Web) : null;

    public static RunConditionsDto Conditions(FolderDevice m) => new(m.UnmeteredOnly, m.ChargingOnly, m.BatteryNotLow);

    /// <summary>A Photos membership's selection (everything when none was saved); null for other kinds.</summary>
    public static MediaSelectionDto? Media(FolderKind kind, FolderDevice m) =>
        kind == FolderKind.Photos && m.MediaSelectionJson is { } json
            ? JsonSerializer.Deserialize<MediaSelectionDto>(json, JsonSerializerOptions.Web) ?? MediaSelectionDto.Everything : null;

    public static MediaCountsDto? MediaCounts(FolderKind kind, FolderDevice m) =>
        kind == FolderKind.Photos && m.MediaPhotos is int photos ? new MediaCountsDto(photos, m.MediaVideos ?? 0, m.MediaBytes ?? 0) : null;

    /// <summary>
    /// A Contacts or Calendars membership's selection, kept in the same column as a Photos folder's media selection
    /// (<see cref="FolderDevice.MediaSelectionJson"/>: the folder's kind says which shape it holds); null for other kinds.
    /// </summary>
    public static CollectionSelectionDto? Collections(FolderKind kind, FolderDevice m) =>
        kind is FolderKind.Contacts or FolderKind.Calendars && m.MediaSelectionJson is { } json
            ? JsonSerializer.Deserialize<CollectionSelectionDto>(json, JsonSerializerOptions.Web) ?? CollectionSelectionDto.Everything : null;

    /// <summary>A Contacts or Calendars backup's counts, in the Photos counts' columns: items (contacts, events), collections, bytes.</summary>
    public static CollectionCountsDto? CollectionCounts(FolderKind kind, FolderDevice m) =>
        kind is FolderKind.Contacts or FolderKind.Calendars && m.MediaPhotos is int items ? new CollectionCountsDto(items, m.MediaVideos ?? 0, m.MediaBytes ?? 0) : null;

    /// <summary>Where the folder's data is, relative to its back-end's root (shared back-ends keep each user in a directory of their own).</summary>
    public static string StorageLocation(Folder folder) =>
        folder.StorageArea.Length == 0 ? folder.RootPath : $"{folder.StorageArea}/{folder.RootPath}";
}
