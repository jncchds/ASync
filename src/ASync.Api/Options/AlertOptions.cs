using ASync.Contracts;

namespace ASync.Api.Options;

/// <summary>The server's alert defaults (<c>Alerts__*</c>); people override them on the Alerts page.</summary>
public sealed record AlertOptions(
    bool Enabled, TimeSpan Poll, double GraceFactor, TimeSpan MinimumGrace, int FailureThreshold, int ReminderHours, TimeSpan RetryAfter,
    int KeepResolvedDays)
{
    public static AlertOptions FromConfiguration(IConfiguration c) => new(
        c.GetValue("Alerts:Enabled", true),
        TimeSpan.FromSeconds(Math.Max(1, c.GetValue("Alerts:PollSeconds", 300))),
        Math.Max(0, c.GetValue("Alerts:GraceFactor", 3.0)),
        TimeSpan.FromMinutes(Math.Max(0, c.GetValue("Alerts:MinimumGraceMinutes", 240.0))),
        Math.Max(1, c.GetValue("Alerts:FailureThreshold", 3)),
        Math.Max(0, c.GetValue("Alerts:ReminderHours", 24)),
        TimeSpan.FromMinutes(Math.Max(0, c.GetValue("Alerts:RetryMinutes", 15.0))),
        Math.Max(1, c.GetValue("Alerts:KeepResolvedDays", 30)));

    public AlertDefaultsDto ToDto() => new(GraceFactor, MinimumGrace.TotalHours, FailureThreshold, ReminderHours);
}
