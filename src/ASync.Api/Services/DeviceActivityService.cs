using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// A device's sync attempts and status. Runs that went through are reported as before (<c>…/folders/{id}/report</c>, which
/// logs them, now with what started them and the device's conditions); the others, runs that did not start or were stopped
/// and wake-ups, come here (<c>POST /api/sync/attempts</c>) and become lines in the owner's log (the web UI's <i>My log</i>,
/// under the device and the folder). The status both carry (network, battery) is kept on the device row for the Devices page. Devices send these only with something they do
/// anyway (a run, a run that did not start, a wake-up): never on a timer, so a phone spends nothing on it.
/// </summary>
public sealed class DeviceActivityService(IDeviceRepository devices, IFolderRepository folders, ISyncNotifier notifier, TimeProvider clock,
    ILogger<DeviceActivityService> logger)
{
    public static DeviceStatusDto? Status(Device device)
    {
        if (device.StatusJson is null) return null;
        try { return JsonSerializer.Deserialize<DeviceStatusDto>(device.StatusJson, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    /// <summary>Records the attempts and the newest status they carry; null when they are accepted, else why not.</summary>
    public async Task<string?> RecordAsync(Guid deviceId, RunAttemptsRequest req)
    {
        if (req.Attempts is not { Count: > 0 } attempts) return "attempts is required.";
        if (attempts.Count > RunAttemptLimits.MaxBatch) return $"At most {RunAttemptLimits.MaxBatch} attempts at once.";
        foreach (var a in attempts)
        {
            if (a is null || string.IsNullOrWhiteSpace(a.Message)) return "Every attempt needs a message.";
            if (!Enum.IsDefined(a.Outcome)) return "Unknown outcome.";
        }
        if (await devices.GetAsync(deviceId) is not { } device) return "No such device.";
        var mine = new Dictionary<int, bool>();
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var a in attempts)
        {
            // A folder it left meanwhile (an attempt that waited for the network): the line without the folder.
            var folderId = a.FolderId;
            if (folderId is { } id)
            {
                if (!mine.TryGetValue(id, out var member)) mine[id] = member = await folders.GetMembershipAsync(id, deviceId) is not null;
                if (!member) folderId = null;
            }
            Log(deviceId, a with { FolderId = folderId }, now);
        }
        if (attempts.LastOrDefault(a => a.Status is not null)?.Status is { } status) await UpdateStatusAsync(device, status);
        return null;
    }

    /// <summary>The status a finished run's report carries.</summary>
    public async Task UpdateStatusAsync(Guid deviceId, DeviceStatusDto status)
    {
        if (await devices.GetAsync(deviceId) is { } device) await UpdateStatusAsync(device, status);
    }

    private async Task UpdateStatusAsync(Device device, DeviceStatusDto status)
    {
        if (!SetStatus(device, status, clock.GetUtcNow().UtcDateTime)) return;
        await devices.UpdateAsync(device);
        await notifier.ToUserAsync(device.UserId, SyncEvents.DeviceStatus, device.Id);
    }

    /// <summary>" (started by: push test; Wi-Fi, charging, 82 %)" for a log line; empty when the device sent neither (older apps).</summary>
    public static string Context(string? trigger, DeviceStatusDto? status)
    {
        var parts = new List<string>();
        if (trigger is { Length: > 0 } t) parts.Add($"started by: {Cut(t.Trim(), RunAttemptLimits.MaxTrigger)}");
        if (status is not null) parts.Add(Describe(status));
        return parts.Count == 0 ? "" : $" ({string.Join("; ", parts)})";
    }

    private void Log(Guid deviceId, RunAttemptRequest req, DateTime now)
    {
        var message = Cut(req.Message.Trim(), RunAttemptLimits.MaxMessage);
        var context = Context(req.Trigger, req.Status);
        // Sent later (it waited for the network): when it happened, by the device's clock.
        // As a difference: the line's own time is shown in the reader's time zone, which the server does not know.
        if (req.At is { } at && now - at.ToUniversalTime() is var ago && ago > TimeSpan.FromMinutes(1))
            context += $" (happened {(ago.TotalHours < 1 ? $"{ago.Minutes} min" : $"{(int)ago.TotalHours} h {ago.Minutes} min")} earlier, sent later)";
        var level = req.Outcome == RunAttemptOutcome.Failed ? LogLevel.Warning : LogLevel.Information;
        if (req.FolderId is { } folderId)
            logger.Log(level, "Device {DeviceId}, folder {FolderId}: {Outcome}: {Message}{Context}", deviceId, folderId, Verb(req.Outcome),
                WithoutVerb(message, Verb(req.Outcome)), context);
        else
            logger.Log(level, "Device {DeviceId}: {Message}{Context}", deviceId, message, context);
    }

    private static string Verb(RunAttemptOutcome outcome) => outcome switch
    {
        RunAttemptOutcome.Ran => "synced",
        RunAttemptOutcome.Failed => "failed",
        RunAttemptOutcome.Waiting => "not started",
        RunAttemptOutcome.Skipped => "not started",
        RunAttemptOutcome.Stopped => "stopped",
        _ => "woken",
    };

    /// <summary>"Stopped: no longer charging…" after "stopped: " becomes "no longer charging…" (not "stopped: Stopped: …").</summary>
    public static string WithoutVerb(string message, string verb)
    {
        if (message.Length <= verb.Length + 1 || !message.StartsWith(verb, StringComparison.OrdinalIgnoreCase)
            || message[verb.Length] is not (':' or ';')) return message;
        var rest = message[(verb.Length + 1)..].TrimStart();
        return rest.Length == 0 ? message : rest;
    }

    /// <summary>"Wi-Fi, charging, 82 %" for the log line.</summary>
    public static string Describe(DeviceStatusDto s)
    {
        var parts = new List<string>
        {
            s.Network switch
            {
                NetworkKind.WiFi => s.Metered == true ? "Wi-Fi (metered)" : "Wi-Fi",
                NetworkKind.Cellular => "mobile data",
                NetworkKind.Ethernet => "Ethernet",
                NetworkKind.None => "no network",
                NetworkKind.Other => s.Metered == true ? "metered network" : "network",
                _ => s.Metered switch { true => "metered network", false => "unmetered network", _ => "network unknown" },
            },
        };
        if (s.Charging is { } charging) parts.Add(charging ? "charging" : "on battery");
        if (s.BatteryPercent is { } p) parts.Add($"{p} %");
        if (s.BatteryLow == true) parts.Add("battery low");
        if (s.LowPowerMode) parts.Add("Low Power Mode");
        return string.Join(", ", parts);
    }

    /// <summary>Stores the status; true when it changed in a way the page shows (network, charger, battery by 5 %) or is old.</summary>
    private static bool SetStatus(Device device, DeviceStatusDto status, DateTime now)
    {
        var clean = status with
        {
            Network = Enum.IsDefined(status.Network) ? status.Network : NetworkKind.Unknown,
            BatteryPercent = status.BatteryPercent is { } p ? Math.Clamp(p, 0, 100) : null,
            ReportedAt = now,
        };
        var before = Status(device);
        var changed = before is null || before.Network != clean.Network || before.Metered != clean.Metered || before.Charging != clean.Charging
                      || before.BatteryLow != clean.BatteryLow || before.LowPowerMode != clean.LowPowerMode
                      || before.BatteryPercent / 5 != clean.BatteryPercent / 5
                      || before.ReportedAt is not { } at || now - at > TimeSpan.FromMinutes(10);
        if (changed) device.StatusJson = JsonSerializer.Serialize(clean, JsonSerializerOptions.Web);
        return changed;
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
