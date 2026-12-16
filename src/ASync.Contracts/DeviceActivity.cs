namespace ASync.Contracts;

// What a device tells the server with each attempt to sync a folder, also those that did not start, and each wake-up
// (RunAttemptRequest): a line in the owner's log, and its network and battery as last seen for the Devices page (DeviceStatusDto).
// Sent only with something the device does anyway, never on a timer.
// See AGENTS.md "Device status and sync attempts".

/// <summary>The kind of network the device is on; <c>Unknown</c> when it cannot tell.</summary>
public enum NetworkKind { Unknown, None, WiFi, Cellular, Ethernet, Other }

/// <summary>
/// The device's conditions as it last reported them (with an attempt, <see cref="RunAttemptRequest"/>). Null values are
/// unknown on that platform (a desktop without a battery reports charging and no percentage; Windows cannot see metered
/// networks). <paramref name="ReportedAt"/> is the server's time of the report.
/// </summary>
public record DeviceStatusDto(NetworkKind Network = NetworkKind.Unknown, bool? Metered = null, bool? Charging = null,
    int? BatteryPercent = null, bool? BatteryLow = null, bool LowPowerMode = false, DateTime? ReportedAt = null);

/// <summary>How one attempt to sync a folder ended, or a wake-up the device received.</summary>
public enum RunAttemptOutcome
{
    /// <summary>It ran and went through.</summary>
    Ran,
    /// <summary>It ran and failed.</summary>
    Failed,
    /// <summary>It did not start: the folder's conditions (Wi-Fi only, while charging, battery not low) did not hold.</summary>
    Waiting,
    /// <summary>It did not start for another reason: another device held the folder, the repository was busy.</summary>
    Skipped,
    /// <summary>It started and was stopped (the person, or the system ending background time); it continues next time.</summary>
    Stopped,
    /// <summary>Not a folder's run: the app was woken (a push, a background slot) and says what it did.</summary>
    Woken,
}

/// <summary>
/// <c>POST /api/sync/attempts</c>: one attempt. <paramref name="FolderId"/> is null for a wake-up line. <paramref name="Trigger"/>
/// says what started it ("interval", "push test", "app opened", "background refresh" …). <paramref name="At"/>: when it happened
/// on the device, for an attempt that could not be sent at once (offline) and goes with the next one.
/// </summary>
public record RunAttemptRequest(int? FolderId, RunAttemptOutcome Outcome, string Message, string? Trigger = null, DeviceStatusDto? Status = null,
    DateTime? At = null);

/// <summary><c>POST /api/sync/attempts</c>: the attempts in the order they happened (several when some waited for the network).</summary>
public record RunAttemptsRequest(List<RunAttemptRequest> Attempts);

public static class RunAttemptLimits
{
    public const int MaxMessage = 500;
    /// <summary>Attempts per request, and kept on the device while they cannot be sent (the oldest go first).</summary>
    public const int MaxBatch = 50;
    public const int MaxTrigger = 60;
}
