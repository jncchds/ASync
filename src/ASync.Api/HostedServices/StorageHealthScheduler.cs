using ASync.Api.Options;
using ASync.Api.Services;

namespace ASync.Api.HostedServices;

/// <summary>
/// Every minute (or <c>Health:RetryMinutes</c>, if shorter; the first pass 30 seconds after start): tests the storage
/// back-ends that are due (<see cref="StorageHealthService"/>).
/// </summary>
public class StorageHealthScheduler(IServiceScopeFactory scopes, HealthOptions options, TimeProvider clock, ILogger<StorageHealthScheduler> logger)
    : ScheduledService(scopes, clock, logger)
{
    protected override bool Enabled => options.Enabled;
    protected override string Off => "Periodic storage health checks are off (Health:Enabled=false).";
    protected override TimeSpan Every => options.Poll;
    protected override TimeSpan FirstDelay => Every < TimeSpan.FromSeconds(30) ? Every : TimeSpan.FromSeconds(30);
    protected override string Failed => "Storage health checks failed; they run again shortly.";

    protected override Task RunAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<StorageHealthService>().RunDueAsync(ct);
}
