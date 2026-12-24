using System.Globalization;
using ASync.Client.Core;

namespace ASync.App.iOS;

/// <summary>Sizes, times and results for the iPhone's log lines. Plain C#, tested on Linux.</summary>
public static class IosWords
{
    /// <summary>"640 KB", "1.2 GB".</summary>
    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) (value, unit) = (value / 1024, unit + 1);
        return string.Create(CultureInfo.InvariantCulture, $"{value.ToString(unit < 3 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[unit]}");
    }

    /// <summary>"12 s", "4 min 10 s", "2 h 5 min", "3 days".</summary>
    public static string Time(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        static string Two(int a, string first, int b, string second) => b == 0 ? $"{a} {first}" : $"{a} {first} {b} {second}";
        return t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds} s"
            : t.TotalHours < 1 ? Two(t.Minutes, "min", t.Seconds, "s")
            : t.TotalDays < 2 ? Two((int)t.TotalHours, "h", t.Minutes, "min")
            : $"{(int)t.TotalDays} days";
    }

    /// <summary>
    /// Which folders a wake-up ran and how it went for each: "synced: Docs; stopped: Photos". Only that: every run has a line of its own with
    /// its numbers and reasons, under its folder.
    /// </summary>
    public static string Runs(IReadOnlyCollection<FolderRunResult> results) => results.Count == 0 ? "nothing due"
        : string.Join("; ", results.GroupBy(Outcome).OrderBy(g => g.Key).Select(g => $"{Words[g.Key]}: {string.Join(", ", g.Select(r => r.Name))}"));

    private static readonly string[] Words = ["synced", "stopped", "waiting", "not run", "failed"];

    private static int Outcome(FolderRunResult r) =>
        !r.Ok ? 4 : !r.Skipped ? 0 : r.Conditions ? 2 : IosBackgroundPlan.IsStopped(r) ? 1 : r.Deferred ? 2 : 3;
}
