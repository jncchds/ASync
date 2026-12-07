using ASync.Api.Options;
using ASync.Api.Services;

namespace ASync.Api.HostedServices;

/// <summary>
/// Every <c>Maintenance:PollSeconds</c> (default 15 minutes; first a minute after start): prunes and checks the
/// Transport Backup folders whose schedule is due. See <see cref="FolderMaintenanceService"/>.
/// </summary>
public class MaintenanceScheduler(IServiceScopeFactory scopes, MaintenanceOptions options, TimeProvider clock, ILogger<MaintenanceScheduler> logger)
    : ScheduledService(scopes, clock, logger)
{
    protected override bool Enabled => options.Enabled;
    protected override string Off => "Scheduled prune and check are off (Maintenance:Enabled=false).";
    protected override TimeSpan Every => options.Poll;
    protected override string Failed => "Scheduled maintenance failed; it will run again.";

    protected override Task RunAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<FolderMaintenanceService>().RunDueAsync(ct);
}
