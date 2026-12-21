using ASync.Contracts;

namespace ASync.Client.Core;

/// <summary>
/// Watches a folder's run conditions while it runs (AGENTS.md "Run conditions") and cancels the run once one of them no longer
/// holds: the network after <see cref="NetworkRecheck"/> (a phone between two networks, or a reading iOS has not updated yet,
/// does not stop a sync; no request goes out meanwhile), the charger and the battery after <see cref="PowerGrace"/> (a loose cable
/// does not stop a sync).
/// It looks when the system reports a change (<see cref="Look"/>, from <see cref="IDeviceConditionsProbe.Watch"/>), every
/// <see cref="PollInterval"/>, and before every request to the folder's storage (<see cref="CheckNetwork"/>): the event can come
/// just after the switch, and a retry must not go out over mobile data. Unknown values never stop a run.
/// </summary>
public sealed class RunGuard : IDisposable
{
    /// <summary>How long the charger or battery condition must be lost before the run stops.</summary>
    public static readonly TimeSpan PowerGrace = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a metered network must last before a Wi-Fi-only run stops: requests wait meanwhile, and the network is read again
    /// every <see cref="RecheckStep"/>.
    /// </summary>
    public static readonly TimeSpan DefaultNetworkRecheck = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan RecheckStep = TimeSpan.FromSeconds(1);

    /// <summary>How often a run looks by itself (the only way on systems whose events are not followed).</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly RunConditionsDto _rules;
    /// <summary>The rule that stops a run at once.</summary>
    private readonly RunConditionsDto _network;
    private readonly IDeviceConditionsProbe _probe;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _run;
    private readonly Lock _gate = new();
    private readonly ITimer _timer;
    private DateTimeOffset? _powerLostAt;
    private DateTimeOffset? _meteredAt;
    /// <summary>Not set while a metered network is being checked again: requests wait for it.</summary>
    private readonly ManualResetEventSlim _settled = new(true);
    private bool _disposed;
    private volatile string? _lost;

    /// <param name="rules">The conditions this run keeps (without those a person ignored in Sync now).</param>
    /// <param name="run">Cancelled when one is lost.</param>
    /// <param name="networkRecheck">Instead of <see cref="DefaultNetworkRecheck"/> (zero: a metered network stops the run at once).</param>
    public RunGuard(RunConditionsDto rules, IDeviceConditionsProbe probe, TimeProvider clock, CancellationTokenSource run, TimeSpan? networkRecheck = null)
    {
        (_rules, _probe, _clock, _run) = (rules, probe, clock, run);
        NetworkRecheck = networkRecheck ?? DefaultNetworkRecheck;
        _network = new RunConditionsDto(UnmeteredOnly: rules.UnmeteredOnly);
        // One-shot, set again by every look.
        _timer = clock.CreateTimer(_ => Look(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Look();
    }

    /// <summary>How long a metered network must last before the run stops.</summary>
    public TimeSpan NetworkRecheck { get; }

    /// <summary>The run may use Wi-Fi only (the folder's condition, not ignored by the person who started it).</summary>
    public bool KeepsUnmetered => _rules.UnmeteredOnly;

    /// <summary>Why the run was stopped (<see cref="RunConditions.Stopped"/>), or null while its conditions hold.</summary>
    public string? Lost => _lost;

    /// <summary>Reads the device's conditions and stops the run when one it keeps is lost (for long enough).</summary>
    public void Look()
    {
        var now = ReadOrUnknown(_probe);
        lock (_gate)
        {
            if (_disposed || _lost is not null) return;
            var next = PollInterval;
            if (RunConditions.Stopped(_network, now) is { } network)
            {
                var at = _clock.GetUtcNow();
                if (_meteredAt is null)
                {
                    _meteredAt = at;
                    _settled.Reset();
                }
                var left = _meteredAt.Value + NetworkRecheck - at;
                if (left <= TimeSpan.Zero)
                {
                    Stop(network); // with what the device sees now, after the wait
                    return;
                }
                next = left < RecheckStep ? left : RecheckStep;
            }
            else if (_meteredAt is not null)
            {
                _meteredAt = null; // Wi-Fi again within the wait: the run goes on
                _settled.Set();
            }
            if (RunConditions.Stopped(_rules, now) is { } power)
            {
                var at = _clock.GetUtcNow();
                _powerLostAt ??= at;
                var left = _powerLostAt.Value + PowerGrace - at;
                if (left <= TimeSpan.Zero)
                {
                    Stop(power);
                    return;
                }
                if (left < next) next = left;
            }
            else _powerLostAt = null;
            _timer.Change(next, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Before a request to the storage (each file, upload part and retry): stops the run and throws
    /// <see cref="OperationCanceledException"/> when its network condition no longer holds.
    /// </summary>
    /// <remarks>
    /// While a metered network is checked again (<see cref="NetworkRecheck"/>) it blocks until that is decided: nothing goes out over
    /// mobile data, and nothing is stopped for a moment's reading.
    /// </remarks>
    public void CheckNetwork()
    {
        if (_lost is null && _rules.UnmeteredOnly && RunConditions.Stopped(_network, ReadOrUnknown(_probe)) is { } why)
        {
            Look(); // starts the recheck, or ends it
            // The guard's timer decides; real time bounds the wait in case that clock does not move.
            if (!_settled.Wait(NetworkRecheck + TimeSpan.FromSeconds(5), _run.Token))
                lock (_gate)
                    if (!_disposed && _lost is null) Stop(why);
        }
        if (_lost is { } lost) throw new OperationCanceledException(lost, _run.Token);
    }

    private void Stop(string why)
    {
        _lost = why;
        _settled.Set();
        // Not Cancel(): its callbacks would run here, under the lock and perhaps on a phone's main thread.
        _ = _run.CancelAsync();
    }

    /// <summary>A probe that fails knows nothing, and unknown never blocks.</summary>
    internal static DeviceConditions ReadOrUnknown(IDeviceConditionsProbe probe)
    {
        try { return probe.Read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return DeviceConditions.Unknown; }
    }

    /// <summary>Stops watching; must come before the run's token source is disposed.</summary>
    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _settled.Set(); // a request still waiting goes on: the run is over
        _timer.Dispose();
    }
}

/// <summary>
/// Keeps a folder from flipping between stopping and starting on an unstable network (or a loose cable): after the first stop by
/// its conditions it starts again as soon as they hold; after each further stop without a run that went through, they must first
/// hold for a while without a break (30 seconds, doubled each time, at most <see cref="Longest"/>). Thread-safe.
/// </summary>
public sealed class SteadyWait(TimeProvider clock)
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);

    /// <summary>After this long without a stop, the next one counts as the first again.</summary>
    public static readonly TimeSpan Forget = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private int _stops;
    private DateTimeOffset _lastStop;
    private DateTimeOffset? _holdsSince;

    /// <summary>A run was stopped because a condition was lost.</summary>
    public void Stopped()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            _stops = now - _lastStop > Forget ? 1 : _stops + 1;
            _lastStop = now;
            _holdsSince = null;
        }
    }

    /// <summary>A run got through.</summary>
    public void WentThrough()
    {
        lock (_gate) _stops = 0;
    }

    /// <summary>The conditions do not hold now: the wait starts over when they do.</summary>
    public void Broken()
    {
        lock (_gate) _holdsSince = null;
    }

    /// <summary>The conditions hold now: how much longer they must before the folder starts by itself (zero: it may start).</summary>
    public TimeSpan Left()
    {
        lock (_gate)
        {
            if (_stops < 2) return TimeSpan.Zero;
            var now = clock.GetUtcNow();
            _holdsSince ??= now;
            var needed = First * Math.Pow(2, Math.Min(_stops - 2, 10));
            if (needed > Longest) needed = Longest;
            var left = _holdsSince.Value + needed - now;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }
}
