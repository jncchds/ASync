using ASync.Api.Options;
using ASync.Api.Services.Alerts;

namespace ASync.Api.HostedServices;

/// <summary>
/// Every <c>Alerts:PollSeconds</c> (default 5 minutes; the first pass a minute after start at most): overdue and
/// failure detection plus alert delivery (<see cref="AlertMonitor"/>). Needs no push channel: it works from what devices report.
/// </summary>
public class AlertScheduler(IServiceScopeFactory scopes, AlertOptions options, TimeProvider clock, ILogger<AlertScheduler> logger)
    : ScheduledService(scopes, clock, logger)
{
    protected override bool Enabled => options.Enabled;
    protected override string Off => "Overdue detection and alerts are off (Alerts:Enabled=false).";
    protected override TimeSpan Every => options.Poll;
    protected override string Failed => "Overdue detection failed; it runs again on the next pass.";

    protected override Task RunAsync(IServiceProvider services, CancellationToken ct) => services.GetRequiredService<AlertMonitor>().RunAsync(ct);
}
