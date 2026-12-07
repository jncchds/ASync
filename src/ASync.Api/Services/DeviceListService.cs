using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// A phone's photo albums, contact accounts or calendars for the web UI's selections (<c>GET /api/devices/{id}/albums</c> and
/// <c>…/collections?kind=…</c>). The owner's online device is asked over its hub connection (the client results <c>albums</c> and
/// <c>collections</c>, under "Allow browsing folders from the web"); an asleep phone is woken first. What it answers is kept on
/// the device row (names and counts only), and when it cannot be asked the last list is returned with why it is not live.
/// Devices also report their lists after each backup (<see cref="ReportAlbumsAsync"/>, <see cref="ReportCollectionsAsync"/>).
/// </summary>
public sealed class DeviceListService(IDeviceRepository devices, DeviceConnections connections, IDeviceBrowseChannel channel,
    IDeviceWaker waker, TimeProvider clock, ILogger<DeviceListService> logger)
{
    public TimeSpan Timeout { get; init; } = BrowseLimits.Timeout;
    public TimeSpan WakeWait { get; init; } = BrowseLimits.WakeWait;

    /// <summary>What one kind of list differs in: its noun in messages, and why a device cannot list it.</summary>
    private sealed record ListKind(string Noun, string NotAPhone, string NoAccess, string All, Func<DeviceBrowseState, MediaAccess> Access);

    private static readonly ListKind Albums = new("albums", $"has no photo library: {FolderMembershipService.NoPhotoLibrary}",
        "has no photo library ASync can read", "all photos", s => s.Media);

    private static ListKind Collections(FolderKind kind) => kind == FolderKind.Contacts
        ? new("contact accounts", $"is not a phone: {FolderMembershipService.NoPhoneData(kind)}", "has no contacts ASync can read", "all contacts", s => s.Contacts)
        : new("calendars", $"is not a phone: {FolderMembershipService.NoPhoneData(kind)}", "has no calendars ASync can read", "all calendars", s => s.Calendars);

    // ── Albums ────────────────────────────────────────────────────────────────

    public static List<MediaAlbumDto> StoredAlbums(Device device) =>
        device.MediaAlbumsJson is { } json ? JsonSerializer.Deserialize<List<MediaAlbumDto>>(json, JsonSerializerOptions.Web) ?? [] : [];

    private static DeviceAlbumsDto LastAlbums(Device device, string message) =>
        new(false, StoredAlbums(device), device.MediaAccess, device.MediaAlbumsAt, message);

    /// <summary>Null when the device is someone else's or does not exist; the albums, live or as last reported.</summary>
    public Task<DeviceAlbumsDto?> AlbumsAsync(int userId, Guid deviceId, CancellationToken ct) =>
        AskAsync(userId, deviceId, Albums, LastAlbums,
            (connection, t) => channel.AlbumsAsync(connection, new MediaAlbumsRequest(), t),
            async (device, reply) =>
            {
                if (reply.Albums is not { } albums) return LastAlbums(device, reply.Message ?? $"\"{device.Name}\" did not list its albums.");
                await SaveAlbumsAsync(device, albums, reply.Access);
                return new DeviceAlbumsDto(true, ClampAlbums(albums), reply.Access, device.MediaAlbumsAt, reply.Access == MediaAccess.Partial
                    ? $"\"{device.Name}\" lets ASync see only the photos chosen for it (\"Select photos\"): albums and counts cover those only. Allow all photos on the phone to back up everything."
                    : null, reply.Photos, reply.Videos);
            }, ct);

    /// <summary>The device's own report (after a backup).</summary>
    public Task ReportAlbumsAsync(Device device, ReportAlbumsRequest report) => SaveAlbumsAsync(device, report.Albums ?? [], report.Access);

    private static List<MediaAlbumDto> ClampAlbums(List<MediaAlbumDto> albums) =>
        [.. albums.Take(MediaLimits.MaxAlbums).Select(a => a with
        {
            Id = Cut(a.Id, 200), Name = Cut(a.Name, 200), Path = a.Path is { } p ? Cut(p, 500) : null,
            Photos = Math.Max(0, a.Photos), Videos = Math.Max(0, a.Videos),
        })];

    private async Task SaveAlbumsAsync(Device device, List<MediaAlbumDto> albums, MediaAccess access)
    {
        device.MediaAlbumsJson = JsonSerializer.Serialize(ClampAlbums(albums), JsonSerializerOptions.Web);
        device.MediaAlbumsAt = clock.GetUtcNow().UtcDateTime;
        device.MediaAccess = access;
        await devices.UpdateAsync(device);
    }

    // ── Contact accounts and calendars ────────────────────────────────────────

    /// <summary>One kind's stored list.</summary>
    public sealed record StoredCollections(List<CollectionDto> Collections, MediaAccess Access, int Items, DateTime At);

    public static Dictionary<string, StoredCollections> StoredLists(Device device)
    {
        if (device.CollectionListsJson is not { } json) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, StoredCollections>>(json, JsonSerializerOptions.Web) ?? []; }
        catch (JsonException) { return []; }
    }

    private static DeviceCollectionsDto LastCollections(Device device, FolderKind kind, string message) =>
        StoredLists(device).TryGetValue(kind.ToString(), out var s)
            ? new DeviceCollectionsDto(false, s.Collections, s.Access, s.At, message, s.Items)
            : new DeviceCollectionsDto(false, [], null, null, message);

    /// <summary>Null when the device is someone else's or does not exist; the list, live or as last reported.</summary>
    public Task<DeviceCollectionsDto?> CollectionsAsync(int userId, Guid deviceId, FolderKind kind, CancellationToken ct) =>
        AskAsync(userId, deviceId, Collections(kind), (device, message) => LastCollections(device, kind, message),
            (connection, t) => channel.CollectionsAsync(connection, new CollectionsRequest(kind), t),
            async (device, reply) =>
            {
                if (reply.Collections is not { } list)
                    return LastCollections(device, kind, reply.Message ?? $"\"{device.Name}\" did not list its {Collections(kind).Noun}.");
                var saved = await SaveCollectionsAsync(device, kind, list, reply.Access, reply.Items);
                return new DeviceCollectionsDto(true, saved.Collections, reply.Access, saved.At, null, saved.Items);
            }, ct);

    /// <summary>The device's own report (after a backup).</summary>
    public Task ReportCollectionsAsync(Device device, ReportCollectionsRequest report) =>
        SaveCollectionsAsync(device, report.Kind, report.Collections ?? [], report.Access, report.Items);

    private static List<CollectionDto> ClampCollections(List<CollectionDto> list) =>
        [.. list.Take(CollectionLimits.MaxCollections).Select(c => c with
        {
            Id = Cut(c.Id, 300), Name = Cut(c.Name, 200), Account = c.Account is { } a ? Cut(a, 200) : null,
            Color = c.Color is { Length: 7 } color && color[0] == '#' && color[1..].All(char.IsAsciiHexDigit) ? color.ToLowerInvariant() : null,
            Count = Math.Max(0, c.Count),
        })];

    private async Task<StoredCollections> SaveCollectionsAsync(Device device, FolderKind kind, List<CollectionDto> list, MediaAccess access, int items)
    {
        var lists = StoredLists(device);
        var stored = new StoredCollections(ClampCollections(list), access, Math.Max(0, items), clock.GetUtcNow().UtcDateTime);
        lists[kind.ToString()] = stored;
        device.CollectionListsJson = JsonSerializer.Serialize(lists, JsonSerializerOptions.Web);
        await devices.UpdateAsync(device);
        return stored;
    }

    // ── Asking the device ─────────────────────────────────────────────────────

    private static string Cut(string? s, int max) => s is null ? "" : s.Length > max ? s[..max] : s;

    /// <summary>
    /// Wakes an asleep phone, asks it over its connection within <see cref="Timeout"/>, and hands the reply to
    /// <paramref name="use"/>; whenever it cannot be asked, <paramref name="last"/> gives the stored list with why.
    /// </summary>
    private async Task<T?> AskAsync<TReply, T>(int userId, Guid deviceId, ListKind kind, Func<Device, string, T> last,
        Func<string, CancellationToken, Task<TReply>> ask, Func<Device, TReply, Task<T>> use, CancellationToken ct) where T : class
    {
        var device = await devices.GetAsync(deviceId);
        if (device is null || device.UserId != userId) return null;
        var noun = kind.Noun;
        if (device.RevokedAt is not null) return last(device, $"\"{device.Name}\" was removed from your account.");
        if (!FolderMembershipService.HasPhotoLibrary(device.Platform)) return last(device, $"\"{device.Name}\" {kind.NotAPhone}");

        if (connections.Latest(deviceId) is null && waker.CanWake(device))
        {
            var wake = await waker.WakeAsync(deviceId, ct);
            if (wake is { Sent: true, Ok: false })
                return last(device, $"\"{device.Name}\" is offline and could not be woken ({wake.Message}). These are the {noun} it reported last.");
            logger.LogInformation("Device {DeviceId} is asleep: woken for its {Noun} ({Outcome}).", deviceId, noun, wake.Message);
            await connections.WaitForReportAsync(deviceId, WakeWait, ct);
        }
        if (connections.Latest(deviceId) is not { Browse: { } state } connection)
            return last(device, $"\"{device.Name}\" is offline: these are the {noun} it reported last. Open ASync on it to see the current list.");
        if (!state.Allowed)
            return last(device, $"Browsing from the web is turned off on \"{device.Name}\" (in its settings), so it does not list its {noun}. " +
                                $"Turn it on there, or back up {kind.All}.");
        if (kind.Access(state) == MediaAccess.Unsupported) return last(device, $"\"{device.Name}\" {kind.NoAccess}.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        TReply reply;
        try
        {
            reply = await ask(connection.ConnectionId, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return last(device, $"\"{device.Name}\" did not answer within {Timeout.TotalSeconds:0} seconds: these are the {noun} it reported last.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogInformation("Asking device {DeviceId} for its {Noun} failed: {Message}", deviceId, noun, e.Message);
            return last(device, $"\"{device.Name}\" could not answer ({e.Message}): these are the {noun} it reported last.");
        }
        return await use(device, reply);
    }
}
