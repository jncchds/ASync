using ASync.Api.Auth;
using ASync.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace ASync.Api.Hubs;

/// <summary>
/// Live notifications (<c>/hubs/sync</c>): every message is a <see cref="SyncEvent"/> on the "event" method. Devices join
/// <c>device:&lt;id&gt;</c>, people join <c>user:&lt;id&gt;</c>. Send events only through <see cref="ISyncNotifier"/>, never
/// <c>IHubContext</c> directly, or the sequence numbers break. Two exceptions, both devices only: a device calls
/// <see cref="ReportBrowse"/>, and the server asks a device's connection for a directory listing with the client result
/// "browse" (<see cref="Services.HubDeviceBrowseChannel"/>).
/// </summary>
[Authorize]
public class SyncHub(DeviceConnections connections, ISyncNotifier notifier, ILogger<SyncHub> logger) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (Context.User?.DeviceId() is Guid deviceId)
        {
            connections.Add(deviceId, Context.User.UserId(), Context);
            logger.LogInformation("Device {DeviceId} connected.", deviceId);
            await Groups.AddToGroupAsync(Context.ConnectionId, SyncNotifier.DeviceGroup(deviceId));
            await notifier.ToUserAsync(Context.User.UserId(), SyncEvents.DeviceStatus, deviceId);
        }
        else if (Context.User is { } user)
            await Groups.AddToGroupAsync(Context.ConnectionId, SyncNotifier.UserGroup(user.UserId()));
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (connections.Remove(Context.ConnectionId) is { } gone)
        {
            logger.LogInformation("Device {DeviceId} disconnected.", gone.DeviceId);
            await notifier.ToUserAsync(gone.UserId, SyncEvents.DeviceStatus, gone.DeviceId);
            foreach (var folderId in connections.ClearChangesWaitingIfOffline(gone.DeviceId).Union(connections.ClearLiveIfOffline(gone.DeviceId)))
                await notifier.ToUserAsync(gone.UserId, SyncEvents.FolderStatus, folderId, gone.DeviceId);
        }
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// A device telling whether the web UI may browse its folders (its setting, and on a phone whether All files access is
    /// on): when its connection opens and whenever that changes. Devices only; kept with the connection, never stored.
    /// </summary>
    public async Task ReportBrowse(DeviceBrowseState state)
    {
        if (Context.User?.DeviceId() is not Guid deviceId) throw new HubException("Only devices report their browsing state.");
        connections.SetBrowse(Context.ConnectionId, state);
        await notifier.ToUserAsync(Context.User.UserId(), SyncEvents.DeviceStatus, deviceId);
    }

    /// <summary>
    /// A device telling that local changes of a folder wait for its quiet period and when they will run, or (null) that
    /// none wait any more. Devices only; kept in memory while the device is connected, shown on the person's Folders page.
    /// </summary>
    public async Task ReportChangesWaiting(int folderId, DateTimeOffset? until)
    {
        if (Context.User?.DeviceId() is not Guid deviceId) throw new HubException("Only devices report their folders' state.");
        connections.SetChangesWaiting(deviceId, folderId, until);
        await notifier.ToUserAsync(Context.User.UserId(), SyncEvents.FolderStatus, folderId, deviceId);
    }

    /// <summary>
    /// A device telling what a folder does now: running since when, or waiting for its run conditions (and why); an empty
    /// state when neither. Devices only; kept in memory while the device is connected, shown on the person's Folders page
    /// (with Stop while it runs).
    /// </summary>
    public async Task ReportFolderState(int folderId, FolderLiveStateDto state)
    {
        if (Context.User?.DeviceId() is not Guid deviceId) throw new HubException("Only devices report their folders' state.");
        connections.SetLive(deviceId, folderId, state);
        await notifier.ToUserAsync(Context.User.UserId(), SyncEvents.FolderStatus, folderId, deviceId);
    }
}

/// <summary>One open hub connection of a device. <see cref="Browse"/>: what it last reported (null: nothing yet).</summary>
public sealed record DeviceConnection(string ConnectionId, Guid DeviceId, int UserId, HubCallerContext? Context, DateTime OpenedAt,
    DeviceBrowseState? Browse = null);

/// <summary>
/// Open hub connections of devices. Tokens are only checked when a connection opens, so revoking a device closes
/// its connections here: it stops hearing about folders, and its reconnect then fails at sign-in.
/// </summary>
public class DeviceConnections(ILogger<DeviceConnections> logger)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceConnection> _open = new();

    public void Add(Guid deviceId, int userId, HubCallerContext context) =>
        _open[context.ConnectionId] = new DeviceConnection(context.ConnectionId, deviceId, userId, context, DateTime.UtcNow);

    /// <summary>For tests: a connection whose owner does not matter.</summary>
    public void Add(Guid deviceId, HubCallerContext context) => Add(deviceId, 0, context);

    /// <summary>For tests: a connection without a SignalR context.</summary>
    public void Add(DeviceConnection connection) => _open[connection.ConnectionId] = connection;

    public DeviceConnection? Remove(string connectionId) => _open.TryRemove(connectionId, out var gone) ? gone : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Device, int Folder), DateTimeOffset> _changesWaiting = new();

    /// <summary>A device's report that a folder's local changes wait until <paramref name="until"/> (null: none wait).</summary>
    public void SetChangesWaiting(Guid deviceId, int folderId, DateTimeOffset? until)
    {
        if (until is { } at) _changesWaiting[(deviceId, folderId)] = at;
        else _changesWaiting.TryRemove((deviceId, folderId), out _);
    }

    /// <summary>When the device's local changes of the folder run, as it last reported (null: none wait, or it is offline).</summary>
    public DateTimeOffset? ChangesWaiting(Guid deviceId, int folderId) =>
        _changesWaiting.TryGetValue((deviceId, folderId), out var at) ? at : null;

    /// <summary>The device went offline (no connection left): what it reported is forgotten. Returns the folders it was about.</summary>
    public List<int> ClearChangesWaitingIfOffline(Guid deviceId)
    {
        if (IsConnected(deviceId)) return [];
        var folders = new List<int>();
        foreach (var key in _changesWaiting.Keys)
            if (key.Device == deviceId && _changesWaiting.TryRemove(key, out _)) folders.Add(key.Folder);
        return folders;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Device, int Folder), FolderLiveStateDto> _live = new();

    /// <summary>A device's report of what a folder does now (an empty state forgets it). The waiting reason is cut to 300 characters.</summary>
    public void SetLive(Guid deviceId, int folderId, FolderLiveStateDto state)
    {
        if (state.IsEmpty) _live.TryRemove((deviceId, folderId), out _);
        else _live[(deviceId, folderId)] = state with { Waiting = state.Waiting is { Length: > 300 } w ? w[..300] : state.Waiting };
    }

    /// <summary>What the device last reported doing with the folder (null: nothing, or it is offline).</summary>
    public FolderLiveStateDto? Live(Guid deviceId, int folderId) => _live.TryGetValue((deviceId, folderId), out var state) ? state : null;

    /// <summary>The device went offline (no connection left): its folders' live state is forgotten. Returns those folders.</summary>
    public List<int> ClearLiveIfOffline(Guid deviceId)
    {
        if (IsConnected(deviceId)) return [];
        var folders = new List<int>();
        foreach (var key in _live.Keys)
            if (key.Device == deviceId && _live.TryRemove(key, out _)) folders.Add(key.Folder);
        return folders;
    }

    public void SetBrowse(string connectionId, DeviceBrowseState state)
    {
        if (_open.TryGetValue(connectionId, out var c)) _open.TryUpdate(connectionId, c with { Browse = state }, c);
    }

    /// <summary>Whether the device has a live connection now (then it hears events; no wake-up is needed).</summary>
    public bool IsConnected(Guid deviceId) => _open.Values.Any(e => e.DeviceId == deviceId);

    /// <summary>The device's newest connection (the one a reconnect opened last), or null when it is offline.</summary>
    public DeviceConnection? Latest(Guid deviceId) =>
        _open.Values.Where(e => e.DeviceId == deviceId).OrderByDescending(e => e.OpenedAt).FirstOrDefault();

    /// <summary>
    /// Waits until the device has a connection that reported its browsing state (a woken phone connecting), up to
    /// <paramref name="timeout"/>; true when it has.
    /// </summary>
    public async Task<bool> WaitForReportAsync(Guid deviceId, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (Latest(deviceId) is not { Browse: not null })
        {
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        return true;
    }

    /// <summary>Closes every connection of the device; returns how many there were.</summary>
    public int Abort(Guid deviceId)
    {
        var count = 0;
        foreach (var (id, entry) in _open)
            if (entry.DeviceId == deviceId && _open.TryRemove(id, out _))
            {
                entry.Context?.Abort();
                count++;
            }
        if (count > 0) logger.LogInformation("Closed {Count} live connection(s) of revoked device {DeviceId}.", count, deviceId);
        return count;
    }
}

/// <summary>
/// Whether a device that counts as connected really hears events. A phone's app that iOS suspended answers nothing, but its connection
/// stays open here until the hub's timeout (30 s): an event sent then is lost, so senders that could push instead ask first.
/// </summary>
public interface IDeviceLiveness
{
    Task<bool> AnswersAsync(Guid deviceId, CancellationToken ct = default);
}

public sealed class HubDeviceLiveness(IHubContext<SyncHub> hub, DeviceConnections connections) : IDeviceLiveness
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    public async Task<bool> AnswersAsync(Guid deviceId, CancellationToken ct = default)
    {
        if (connections.Latest(deviceId) is not { } connection) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try { return await hub.Clients.Client(connection.ConnectionId).InvokeAsync<bool>("ping", limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        // Apps before 1.10 have no "ping", but their connection says so at once: that is an answer too. SignalR reports the time limit
        // as this exception as well.
        catch (HubException) when (!ct.IsCancellationRequested) { return !limit.IsCancellationRequested && connections.IsConnected(deviceId); }
        catch (IOException) { return false; } // the connection closed meanwhile
    }
}

public interface ISyncNotifier
{
    Task ToDevicesAsync(IEnumerable<Guid> deviceIds, string name, params object?[] args);
    Task ToUserAsync(int userId, string name, params object?[] args);
}

public class SyncNotifier(IHubContext<SyncHub> hub) : ISyncNotifier
{
    private static long _seq;

    public static string DeviceGroup(Guid id) => $"device:{id:N}";
    public static string UserGroup(int id) => $"user:{id}";

    private static SyncEvent Event(string name, object?[] args) => new(Interlocked.Increment(ref _seq), name, args);

    public Task ToDevicesAsync(IEnumerable<Guid> deviceIds, string name, params object?[] args)
    {
        var groups = deviceIds.Distinct().Select(DeviceGroup).ToList();
        return groups.Count == 0 ? Task.CompletedTask : hub.Clients.Groups(groups).SendAsync("event", Event(name, args));
    }

    public Task ToUserAsync(int userId, string name, params object?[] args) =>
        hub.Clients.Group(UserGroup(userId)).SendAsync("event", Event(name, args));
}
