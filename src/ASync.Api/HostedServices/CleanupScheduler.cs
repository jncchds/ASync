using ASync.Api.Services;
using ASync.Core.Interfaces;

namespace ASync.Api.HostedServices;

/// <summary>At start, then hourly: deletes expired sign-in sessions, enrollment codes and device-code requests, old purge records, and abandoned uploads.</summary>
public class CleanupScheduler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<CleanupScheduler> logger)
    : ScheduledService(scopes, clock, logger)
{
    /// <summary>Kept this long after expiry so recent history stays visible while debugging.</summary>
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly TimeSpan PurgeRetention = TimeSpan.FromDays(30);

    protected override TimeSpan Every => TimeSpan.FromHours(1);
    protected override TimeSpan FirstDelay => TimeSpan.Zero;
    protected override string Failed => "Cleanup failed; it will run again in an hour.";

    protected override async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var cutoff = Clock.GetUtcNow().UtcDateTime - Retention;
        var sessions = await services.GetRequiredService<IRefreshTokenRepository>().DeleteStaleAsync(cutoff);
        var codes = await services.GetRequiredService<IDeviceRepository>().DeleteStaleAsync(cutoff);
        // Finished purges stay on the Folders and Users pages for a while, then go.
        var purges = await services.GetRequiredService<IPurgeJobRepository>().DeleteFinishedAsync(Clock.GetUtcNow().UtcDateTime - PurgeRetention);
        // Resumable uploads nobody continued: aborted on the back-end, then forgotten.
        var uploads = await services.GetRequiredService<UploadService>().AbortIdleAsync(ct);
        // Plain folders' change logs: a month, at most 100,000 entries per folder.
        await services.GetRequiredService<FolderChangeLog>().TrimAsync();
        if (sessions + codes + purges + uploads > 0)
            Logger.LogInformation("Cleanup deleted {Sessions} expired sessions, {Codes} expired device codes, {Purges} finished purge records " +
                                  "and {Uploads} abandoned uploads.", sessions, codes, purges, uploads);
    }
}
