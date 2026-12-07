namespace ASync.Api.Options;

/// <summary>
/// Scheduled prune and check of Transport Backup folders (<c>Maintenance__*</c>): <c>Enabled</c> (true) turns it off for the
/// whole server; <c>PollSeconds</c> (900) is how often the server looks for folders whose schedule is due.
/// </summary>
public sealed class MaintenanceOptions(IConfiguration configuration)
{
    public bool Enabled { get; } = configuration.GetValue("Maintenance:Enabled", true);
    public TimeSpan Poll { get; } = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("Maintenance:PollSeconds", 900)));
}
