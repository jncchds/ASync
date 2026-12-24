using ASync.Agent.Control;
using ASync.Contracts;
using Microsoft.Extensions.Logging;

namespace ASync.Agent;

/// <summary>
/// The agent's recent log lines, kept in memory for the app's Log page (the <c>logs</c> operation): a ring of the last
/// <see cref="Capacity"/> lines since the agent started. The full history stays where the host logs (the journal, the Event
/// Log, the rolling file). Lines come from every logger of the agent's <see cref="ILoggerFactory"/> through
/// <see cref="ActivityLogProvider"/>, after the factory's level filters.
/// </summary>
public sealed class ActivityLog(TimeProvider? time = null)
{
    public const int Capacity = 5_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly LogLineDto?[] _ring = new LogLineDto?[Capacity];
    private readonly Lock _gate = new();
    private long _next = 1;

    public LogLineDto Write(LogSeverity level, string source, string message, string? detail = null)
    {
        lock (_gate)
        {
            var line = new LogLineDto(_next, _time.GetUtcNow(), level, source, message, detail);
            _ring[_next % Capacity] = line;
            _next++;
            return line;
        }
    }

    /// <summary>A line as the log file has it, whose folder is only in its text: <c>"Docs": …</c> goes under the folder, as when it was logged.</summary>
    public void WriteLine(LogSeverity level, string category, string message, string? detail = null, DateTimeOffset? at = null)
    {
        var name = message.StartsWith('"') && message.IndexOf('"', 1) is > 1 and var end ? message[1..end] : null;
        var (source, text) = ActivityLogProvider.Split(category, message, name is null ? null : [new("Name", name)]);
        lock (_gate)
        {
            _ring[_next % Capacity] = new LogLineDto(_next, at ?? _time.GetUtcNow(), level, source, text, detail);
            _next++;
        }
    }

    /// <summary>Every line kept, oldest first (<see cref="LogExport"/>).</summary>
    public List<LogLineDto> All()
    {
        lock (_gate)
        {
            var lines = new List<LogLineDto>();
            for (var id = Math.Max(1, _next - Capacity); id < _next; id++)
                if (_ring[id % Capacity] is { } line) lines.Add(line);
            return lines;
        }
    }

    /// <summary>
    /// The newest lines that match, newest first: older than <c>Before</c> or newer than <c>After</c>, at least <c>MinLevel</c>,
    /// from <c>Source</c> (exactly: two folders may differ only in case), with <c>Text</c> in the message (case ignored).
    /// </summary>
    public LogPageDto Query(LogQueryDto q)
    {
        var limit = Math.Clamp(q.Limit, 1, 1000);
        var lines = new List<LogLineDto>(Math.Min(limit, 300));
        var sources = new SortedSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            var newest = _next - 1;
            var oldest = Math.Max(1, _next - Capacity);
            for (var id = newest; id >= oldest; id--)
                if (_ring[id % Capacity] is { } line) sources.Add(line.Source);
            var from = Math.Min(newest, (q.Before ?? long.MaxValue) - 1);
            var to = Math.Max(oldest, (q.After ?? 0) + 1);
            for (var id = from; id >= to && lines.Count < limit; id--)
            {
                if (_ring[id % Capacity] is not { } line || line.Level < q.MinLevel) continue;
                if (!string.IsNullOrEmpty(q.Source) && !string.Equals(line.Source, q.Source, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(q.Text) && !line.Message.Contains(q.Text, StringComparison.OrdinalIgnoreCase)
                    && line.Detail?.Contains(q.Text, StringComparison.OrdinalIgnoreCase) != true) continue;
                lines.Add(line);
            }
        }
        return new LogPageDto(lines, [.. sources], Capacity);
    }
}

/// <summary>Copies the agent's log lines into an <see cref="ActivityLog"/>.</summary>
public sealed class ActivityLogProvider(ActivityLog log) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(log, categoryName);

    public void Dispose() { }

    /// <summary>
    /// Where a line comes from: the folder its <c>Name</c> argument names when the message starts with it (<c>"Docs": …</c>, the
    /// agent's way of saying which folder), else the logger's category ("agent", or the last part of a class name).
    /// </summary>
    internal static (string Source, string Message) Split(string category, string message, IReadOnlyList<KeyValuePair<string, object?>>? state)
    {
        if (state is not null)
            foreach (var (key, value) in state)
                if (key == "Name" && value is string name && message.Contains($"\"{name}\"", StringComparison.Ordinal))
                {
                    if (!message.StartsWith($"\"{name}\"", StringComparison.Ordinal)) return (name, message); // "Syncing "Docs" (TwoWay) at …"
                    var rest = message[(name.Length + 2)..].TrimStart(':', ' ');
                    return (name, rest.Length > 0 ? char.ToUpperInvariant(rest[0]) + rest[1..] : message);
                }
        var dot = category.LastIndexOf('.');
        return (dot < 0 ? category : category[(dot + 1)..], message);
    }

    private static LogSeverity Severity(LogLevel level) => level switch
    {
        LogLevel.Trace or LogLevel.Debug => LogSeverity.Debug,
        LogLevel.Information => LogSeverity.Information,
        LogLevel.Warning => LogSeverity.Warning,
        _ => LogSeverity.Error,
    };

    private sealed class Logger(ActivityLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var (source, message) = Split(category, formatter(state, exception), state as IReadOnlyList<KeyValuePair<string, object?>>);
            log.Write(Severity(logLevel), source, message, exception?.ToString());
        }
    }
}
