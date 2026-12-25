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

    /// <summary>
    /// The newest entries of the log file and the one before it, oldest first, for an app's Activity log: a phone's system ends the app all the
    /// time, and what happened in the background is what one wants to see after opening it. Reads at most <paramref name="bytes"/>.
    /// </summary>
    public static IReadOnlyList<EarlierLine> Earlier(string logFile, int most = 2000, int bytes = 512 * 1024)
    {
        var found = new List<EarlierLine>();
        foreach (var file in new[] { logFile, logFile + ".1" })
        {
            if (found.Count >= most || bytes <= 0) break;
            var (text, read) = End(file, bytes);
            bytes -= read;
            var of = new List<EarlierLine>();
            foreach (var line in text.ReplaceLineEndings("\n").Split('\n')) // Windows: \r\n
            {
                if (LevelOf(line) is not { } level)
                {
                    // An exception's lines belong to the entry before them; the first line may be half of one.
                    if (of.Count > 0 && line.Length > 0) of[^1] = of[^1] with { Detail = of[^1].Detail is { } d ? $"{d}\n{line}" : line };
                    continue;
                }
                var at = DateTime.ParseExact(line.AsSpan(0, StampLength), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
                var rest = line[(StampLength + 6)..].TrimStart();
                var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                of.Add(new EarlierLine(at, level, colon < 0 ? "agent" : rest[..colon], colon < 0 ? rest : rest[(colon + 2)..]));
            }
            found.InsertRange(0, of);
        }
        return found.Count <= most ? found : found.GetRange(found.Count - most, most);
    }

    private static (string Text, int Read) End(string file, int bytes)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = Math.Max(0, stream.Length - bytes);
            var buffer = new byte[Math.Min(stream.Length, bytes)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return (Encoding.UTF8.GetString(buffer, 0, read), read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ("", 0); }
    }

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

/// <summary>An entry of the log file from before the app started (<see cref="LogExport.Earlier"/>).</summary>
public sealed record EarlierLine(DateTimeOffset At, LogSeverity Level, string Category, string Message, string? Detail = null);
