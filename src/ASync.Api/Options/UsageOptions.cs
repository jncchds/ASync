namespace ASync.Api.Options;

/// <summary>
/// Usage scans and quotas (<c>Usage:*</c>, <c>Quotas:*</c>).
/// <list type="bullet">
/// <item><c>Usage:Enabled</c> (true): the background scan; without it usage only grows with accepted uploads.</item>
/// <item><c>Usage:ScanIntervalHours</c> (6): how often every folder is listed; the first scan runs two minutes after start.</item>
/// <item><c>Quotas:WarnPercent</c> (90): a quota warning (alert) from this share of a quota.</item>
/// </list>
/// </summary>
public sealed class UsageOptions(IConfiguration configuration)
{
    public bool Enabled { get; } = configuration.GetValue("Usage:Enabled", true);
    public TimeSpan ScanInterval { get; } = TimeSpan.FromHours(Math.Max(0.01, configuration.GetValue("Usage:ScanIntervalHours", 6.0)));
    public TimeSpan FirstScanAfter { get; } = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("Usage:FirstScanSeconds", 120)));
    public int WarnPercent { get; } = Math.Clamp(configuration.GetValue("Quotas:WarnPercent", 90), 1, 100);
}
