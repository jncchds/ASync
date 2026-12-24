namespace ASync.App.iOS;

/// <summary>
/// How often iOS closed the app while it was in the background, by cause, from one of MetricKit's daily reports (<c>ExitReports</c>).
/// </summary>
/// <param name="ForMemory">Suspended, and iOS needed its memory for others: normal, the app starts again when there is something to do.</param>
/// <param name="MemoryLimit">It used more memory than iOS allows.</param>
/// <param name="Overran">It did not end its background time (<c>beginBackgroundTask</c>) when iOS said so.</param>
/// <param name="LockedFile">Suspended while it held a lock on a file of the app group.</param>
public sealed record IosExits(long ForMemory = 0, long MemoryLimit = 0, long Cpu = 0, long Watchdog = 0, long Overran = 0, long LockedFile = 0, long Crashes = 0)
{
    /// <summary>Something ASync did wrong, not iOS making room.</summary>
    public bool AnyWrong => MemoryLimit + Cpu + Watchdog + Overran + LockedFile + Crashes > 0;

    /// <summary>In words, the wrong ones first; null when there were none.</summary>
    public string? Describe()
    {
        (long Count, string Why)[] all =
        [
            (Crashes, "crashed"), (MemoryLimit, "used too much memory"), (Overran, "overran its background time"), (Cpu, "used too much processor time"),
            (Watchdog, "did not respond"), (LockedFile, "held a locked file while suspended"), (ForMemory, "closed to free memory for other apps, which is normal"),
        ];
        var some = all.Where(a => a.Count > 0).Select(a => $"{a.Why} ({a.Count}×)").ToList();
        return some.Count == 0 ? null : string.Join("; ", some);
    }
}
