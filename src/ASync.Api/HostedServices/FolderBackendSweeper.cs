using ASync.Api.Services;

namespace ASync.Api.HostedServices;

/// <summary>Every minute: closes the folder back-ends nobody used for a while (<see cref="FolderBackendCache.SweepAsync"/>).</summary>
public class FolderBackendSweeper(IServiceScopeFactory scopes, FolderBackendCache cache, TimeProvider clock, ILogger<FolderBackendSweeper> logger)
    : ScheduledService(scopes, clock, logger)
{
    protected override TimeSpan Every => TimeSpan.FromMinutes(1);
    protected override string Failed => "Closing idle folder back-ends failed; it runs again in a minute.";

    protected override Task RunAsync(IServiceProvider services, CancellationToken ct) => cache.SweepAsync();
}
