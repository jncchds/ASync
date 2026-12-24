using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>The log, or an HTTP status with a message for people.</summary>
public sealed record DeviceLogOutcome(int Status, DeviceLogDto? Log = null, string? Message = null);

/// <summary>
/// A device's own log for its owner (<c>GET /api/devices/{id}/log</c>): asked over its hub connection (the client result <c>log</c>), an
/// asleep phone is woken first. Under the device's "Allow browsing folders from the web"; All files access does not matter. Nothing is
/// stored, and the server's log says only that it was asked.
/// </summary>
public sealed class DeviceLogService(IDeviceRepository devices, DeviceConnections connections, IDeviceBrowseChannel channel,
    IDeviceWaker waker, ILogger<DeviceLogService> logger)
{
    public TimeSpan Timeout { get; init; } = DeviceLogLimits.Timeout;
    public TimeSpan WakeWait { get; init; } = BrowseLimits.WakeWait;

    public async Task<DeviceLogOutcome> ReadAsync(int userId, Guid deviceId, LogSeverity[] levels, CancellationToken ct)
    {
        var device = await devices.GetAsync(deviceId);
        if (device is null || device.UserId != userId) return new(StatusCodes.Status404NotFound, Message: "No such device.");
        if (levels.Length == 0) return new(StatusCodes.Status400BadRequest, Message: "Choose at least one kind of lines.");
        if (device.RevokedAt is not null) return Conflict($"\"{device.Name}\" was removed from your account.");

        if (connections.Latest(deviceId) is not { Browse: not null } && waker.CanWake(device))
        {
            var wake = await waker.WakeAsync(deviceId, ct);
            if (wake is { Sent: true, Ok: false }) return Conflict($"\"{device.Name}\" is offline and could not be woken: {wake.Message}");
            logger.LogInformation("Device {DeviceId} is asleep: woken for its log ({Outcome}).", deviceId, wake.Message);
            if (!await connections.WaitForReportAsync(deviceId, WakeWait, ct))
                return Conflict($"\"{device.Name}\" did not wake up within {WakeWait.TotalSeconds:0} seconds. Open ASync on it and try again, or use Share log… in the app.");
        }
        if (connections.Latest(deviceId) is not { Browse: { } state } connection)
            return Conflict($"\"{device.Name}\" is offline: its log is on the device. Open ASync on it and try again, or use Share log… in the app.");
        if (!state.Log) return Conflict($"The app on \"{device.Name}\" cannot send its log yet: update it to 1.12 or newer.");
        if (!state.Allowed) return Conflict($"Browsing from the web is turned off on \"{device.Name}\" (in its settings), and its log goes with it. Use Share log… in the app, or turn it on there.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var reply = await channel.LogAsync(connection.ConnectionId, new DeviceLogRequest(levels), timeout.Token);
            if (reply.Packed is { } packed) return new(StatusCodes.Status200OK, new DeviceLogDto(DeviceLogLimits.Unpack(packed), reply.Truncated));
            return new(reply.Refusal switch
            {
                DeviceBrowseRefusal.TurnedOff => StatusCodes.Status409Conflict,
                DeviceBrowseRefusal.Invalid => StatusCodes.Status400BadRequest,
                DeviceBrowseRefusal.Unreadable => StatusCodes.Status422UnprocessableEntity,
                _ => StatusCodes.Status502BadGateway,
            }, Message: reply.Message ?? $"\"{device.Name}\" did not send its log.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(StatusCodes.Status504GatewayTimeout, Message: $"\"{device.Name}\" did not answer within {Timeout.TotalSeconds:0} seconds. Try again.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogInformation("Asking device {DeviceId} for its log failed: {Message}", deviceId, e.Message);
            return new(StatusCodes.Status502BadGateway, Message: $"\"{device.Name}\" could not send its log: {e.Message}");
        }
    }

    private static DeviceLogOutcome Conflict(string message) => new(StatusCodes.Status409Conflict, Message: message);
}
