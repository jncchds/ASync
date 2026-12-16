using ASync.Contracts;

namespace ASync.Client.Core;

/// <summary>
/// Sends this device's sync attempts (also those that did not start) and wake-ups to the server, each with the device's network
/// and battery: lines in the owner's log, the status on the Devices page. Only when something happens anyway, never on a timer.
/// An attempt that cannot be sent (offline) waits in memory, at most <see cref="RunAttemptLimits.MaxBatch"/>, and goes with the
/// next one; a server that does not know the endpoint (older) or refuses it gets nothing more of that batch.
/// </summary>
public sealed class AttemptReporter(Func<RunAttemptsRequest, CancellationToken, Task> send, Func<DeviceConditions?> conditions, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly List<RunAttemptRequest> _pending = [];
    private Task _sending = Task.CompletedTask;

    /// <summary>The attempts waiting to be sent (tests).</summary>
    public int Pending { get { lock (_gate) return _pending.Count; } }

    /// <summary>Queues one attempt and sends what waits, in the background, in order. Returns the sending (tests wait for it).</summary>
    public Task Report(int? folderId, RunAttemptOutcome outcome, string message, string? trigger)
    {
        DeviceStatusDto? status = null;
        try { status = conditions() is { } c ? ToStatus(c) : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { /* the probe failed: the line goes without */ }
        var attempt = new RunAttemptRequest(folderId, outcome, Cut(message, RunAttemptLimits.MaxMessage),
            trigger is null ? null : Cut(trigger, RunAttemptLimits.MaxTrigger), status, clock.GetUtcNow().UtcDateTime);
        lock (_gate)
        {
            _pending.Add(attempt);
            if (_pending.Count > RunAttemptLimits.MaxBatch) _pending.RemoveRange(0, _pending.Count - RunAttemptLimits.MaxBatch);
            return _sending = _sending.ContinueWith(_ => SendAsync(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task SendAsync()
    {
        List<RunAttemptRequest> batch;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            batch = [.. _pending];
            _pending.Clear();
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await send(new RunAttemptsRequest(batch), timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            // Offline or the server unreachable: they go with the next attempt (newer ones stay when there are too many).
            lock (_gate)
            {
                _pending.InsertRange(0, batch);
                if (_pending.Count > RunAttemptLimits.MaxBatch) _pending.RemoveRange(0, _pending.Count - RunAttemptLimits.MaxBatch);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Refused (an older server without the endpoint, a removed device): not sent again.
        }
    }

    public static DeviceStatusDto ToStatus(DeviceConditions c) =>
        new(c.Network, c.Metered, c.Charging, c.BatteryPercent, c.BatteryLow, c.LowPowerMode);

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
