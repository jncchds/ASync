using ASync.Core.Models;

namespace ASync.Api.Options;

/// <summary>
/// Periodic back-end health checks (<c>Health:*</c>).
/// <list type="bullet">
/// <item><c>Health:Enabled</c> (true).</item>
/// <item><c>Health:IntervalMinutes</c> (60): how often each back-end's connection test runs.</item>
/// <item><c>Health:RetryMinutes</c> (5): a back-end whose last test failed is tested again this soon, so a short blip
///   is over before anyone is told and a real outage is reported within minutes.</item>
/// <item><c>Health:FailuresBeforeAlert</c> (2): failed tests in a row before the owner (admins, for shared back-ends)
///   gets a StorageFailing alert.</item>
/// </list>
/// </summary>
public sealed class HealthOptions(IConfiguration configuration)
{
    public bool Enabled { get; } = configuration.GetValue("Health:Enabled", true);
    public TimeSpan Interval { get; } = TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue("Health:IntervalMinutes", 60.0)));
    public TimeSpan Retry { get; } = TimeSpan.FromMinutes(Math.Max(0.1, configuration.GetValue("Health:RetryMinutes", 5.0)));
    public int FailuresBeforeAlert { get; } = Math.Max(1, configuration.GetValue("Health:FailuresBeforeAlert", 2));
    /// <summary>How long one test may take before it counts as failed.</summary>
    public TimeSpan Timeout { get; } = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("Health:TimeoutSeconds", 60)));

    /// <summary>How often the scheduler looks for due tests.</summary>
    public TimeSpan Poll => Retry < TimeSpan.FromMinutes(1) ? Retry : TimeSpan.FromMinutes(1);

    /// <summary>A test is due when the back-end was never tested, or after the interval (the retry delay after a failure).</summary>
    public bool IsDue(StorageBackend backend, DateTime now) =>
        backend.LastCheckedAt is not { } last || now - last >= (backend.LastCheckOk == false ? Retry : Interval);
}
