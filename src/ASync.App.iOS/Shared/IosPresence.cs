using System.Text.Json;

namespace ASync.App.iOS;

/// <summary>
/// Whether the app stayed on the screen: what the activity log says about a blank screen (<c>BlankScreen</c>) that did not keep a sync
/// going. While the app is in front a small file says so; an app that starts and finds it was ended in front (a crash, or iOS took its
/// memory), and the iPhone then locked by itself, which looks the same as the blank screen. Plain C#, tested on Linux.
/// </summary>
public sealed class IosPresence
{
    /// <param name="Seen">The last sign of life in front.</param>
    private sealed record Saved(DateTimeOffset Since, DateTimeOffset Seen, bool Blank, int MemoryWarnings);

    private readonly string _file;
    private readonly TimeProvider _clock;
    private readonly Action<string> _report;
    private readonly Lock _gate = new();
    private Saved? _now;

    /// <param name="report">Takes a line for the server's activity log.</param>
    public IosPresence(string file, TimeProvider clock, Action<string> report)
    {
        (_file, _clock, _report) = (file, clock, report);
        Saved? before = null;
        try { if (File.Exists(file)) before = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        if (before is null) return;
        Delete();
        report($"The app ended while it was open{(before.Blank ? " with the blank screen on" : "")}, last seen {TimeZoneInfo.ConvertTime(before.Seen, clock.LocalTimeZone):yyyy-MM-dd HH:mm}"
            + $", after {Minutes(before.Seen - before.Since)}{(before.MemoryWarnings > 0 ? $"; iOS had warned {before.MemoryWarnings} time(s) that memory was short" : "")}");
    }

    /// <summary>The app came to the front, or is still there.</summary>
    public void InFront(bool blank)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            _now = _now is { } was ? was with { Seen = now, Blank = blank } : new Saved(now, now, blank, 0);
            Save();
        }
    }

    public void MemoryWarning()
    {
        lock (_gate)
        {
            if (_now is null) return;
            _now = _now with { Seen = _clock.GetUtcNow(), MemoryWarnings = _now.MemoryWarnings + 1 };
            Save();
        }
    }

    /// <summary>The app left the screen (iOS suspends it soon): worth a line when the blank screen was to prevent that.</summary>
    public void Left()
    {
        Saved? was;
        lock (_gate)
        {
            (was, _now) = (_now, null);
            Delete();
        }
        if (was is { Blank: true })
            _report($"The app left the screen with the blank screen on, after {Minutes(_clock.GetUtcNow() - was.Since)}: the device was locked, or another app opened");
    }

    private static string Minutes(TimeSpan t) => $"{Math.Max(0, (int)t.TotalMinutes)} min";

    private void Save()
    {
        try
        {
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_now));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only for the log
    }

    private void Delete()
    {
        try { File.Delete(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
