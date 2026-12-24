using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ASync.Contracts;

namespace ASync.Agent;

/// <summary>
/// The agent's log as one text, for the app's <i>Share log…</i> and the web UI's <i>Log…</i>: from the log file and the ones it rolled over
/// (<see cref="RollingFileLoggerProvider"/>), which also have what came before a crash or iOS ending the app; without a file from the
/// lines in memory. Only the levels asked for, the newest <see cref="DeviceLogLimits.MaxText"/> characters.
/// </summary>
/// <param name="crashReport">A file with crash reports (the iPhone's), added when errors are asked for.</param>
public sealed class LogExport(string? logFile, ActivityLog activity, string version, string? crashReport = null)
{
    private const int StampLength = 19; // yyyy-MM-dd HH:mm:ss

    public DeviceLogReply Read(IReadOnlyCollection<LogSeverity> levels)
    {
        if (levels.Count == 0) return new DeviceLogReply(Refusal: DeviceBrowseRefusal.Invalid, Message: "Choose at least one kind of lines.");
        var entries = logFile is not null && Files(logFile) is { Count: > 0 } files ? FromFiles(files, levels) : FromMemory(levels);
        var crashes = levels.Contains(LogSeverity.Error) && crashReport is not null ? Text(crashReport) : "";
        var most = DeviceLogLimits.MaxText;
        while (true)
        {
            var (text, truncated) = Join(entries, levels, crashes, most);
            var packed = DeviceLogLimits.Pack(text);
            if (packed.Length <= DeviceLogLimits.MaxPacked) return new DeviceLogReply(packed, truncated);
            most /= 2;
        }
    }

    private (string Text, bool Truncated) Join(List<string> entries, IReadOnlyCollection<LogSeverity> levels, string crashes, int most)
    {
        if (crashes.Length > most / 4) crashes = crashes[^(most / 4)..];
        var room = most - crashes.Length;
        var first = entries.Count;
        while (first > 0 && room >= entries[first - 1].Length) room -= entries[--first].Length;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"ASync {version}, {RuntimeInformation.OSDescription}, written {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\n");
        text.Append("Lines: ").AppendJoin(", ", levels.Distinct().Order().Select(l => l switch
        {
            LogSeverity.Error => "errors", LogSeverity.Warning => "warnings", LogSeverity.Information => "regular lines", _ => "debug",
        })).Append('\n');
        if (first > 0) text.Append("Older lines are left out.\n");
        text.Append('\n');
        for (var i = first; i < entries.Count; i++) text.Append(entries[i]);
        if (crashes.Length > 0) text.Append("\nCrash reports\n\n").Append(crashes);
        return (text.ToString(), first > 0);
    }

    private static bool Wanted(LogSeverity level, IReadOnlyCollection<LogSeverity> levels) =>
        levels.Contains(level == LogSeverity.Debug ? LogSeverity.Information : level) || levels.Contains(level);

    /// <summary>The log file and its predecessors (<c>agent.log.2</c>, <c>.1</c>), oldest first.</summary>
    private static List<string> Files(string logFile)
    {
        var files = new List<string>();
        if (File.Exists(logFile)) files.Add(logFile);
        for (var i = 1; File.Exists($"{logFile}.{i}"); i++) files.Insert(0, $"{logFile}.{i}");
        return files;
    }

    /// <summary>Entries of the files: a line with a time and a level, and the lines after it without (an exception).</summary>
    private static List<string> FromFiles(List<string> files, IReadOnlyCollection<LogSeverity> levels)
    {
        var entries = new List<string>();
        var length = 0L;
        // The newest file first, and no more than can be sent: a computer keeps 60 MB.
        for (var i = files.Count - 1; i >= 0 && length < DeviceLogLimits.MaxText; i--)
        {
            var of = new List<string>();
            StringBuilder? entry = null;
            void End()
            {
                if (entry is not null) of.Add(entry.ToString());
                entry = null;
            }
            foreach (var line in Lines(files[i]))
            {
                if (LevelOf(line) is { } level)
                {
                    End();
                    if (Wanted(level, levels)) entry = new StringBuilder();
                }
                entry?.Append(line).Append('\n');
            }
            End();
            length += of.Sum(e => (long)e.Length);
            entries.InsertRange(0, of);
        }
        return entries;
    }

    /// <summary>The level of an entry's first line (<c>2026-12-24 12:00:00 warn: …</c>); null for another line.</summary>
    internal static LogSeverity? LevelOf(string line)
    {
        if (line.Length < StampLength + 6 || line[StampLength] != ' ' || line[StampLength + 5] != ':'
            || !DateTime.TryParseExact(line.AsSpan(0, StampLength), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
        return line.AsSpan(StampLength + 1, 4) switch
        {
            "trce" or "dbug" => LogSeverity.Debug,
            "info" => LogSeverity.Information,
            "warn" => LogSeverity.Warning,
            "fail" or "crit" => LogSeverity.Error,
            _ => null,
        };
    }

    private List<string> FromMemory(IReadOnlyCollection<LogSeverity> levels) =>
        [.. activity.All().Where(l => Wanted(l.Level, levels)).Select(l => string.Create(CultureInfo.InvariantCulture,
            $"{l.At.LocalDateTime:yyyy-MM-dd HH:mm:ss} {l.Level switch { LogSeverity.Debug => "dbug", LogSeverity.Information => "info", LogSeverity.Warning => "warn", _ => "fail" }}: {l.Source}: {l.Message}\n{(l.Detail is null ? "" : l.Detail + "\n")}"))];

    private static IEnumerable<string> Lines(string file)
    {
        StreamReader reader;
        // The agent writes and rolls it meanwhile.
        try { reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        using (reader)
            while (reader.ReadLine() is { } line) yield return line;
    }

    private static string Text(string file) => string.Concat(Lines(file).Select(l => l + "\n"));
}
