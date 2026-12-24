using ASync.Contracts;
using Microsoft.Extensions.Logging;

namespace ASync.Agent;

/// <summary>
/// The log of an app with the agent inside (the phones): the one file the agent and the app itself write, and the app's own lines (background
/// work, wake-ups, transfers by the system). Those go to the system's log or console (<c>echo</c>), into the file (<i>Share log…</i>, the web
/// UI's <i>Log…</i>) and onto the app's Log page.
/// </summary>
public sealed class HostLog
{
    /// <summary>The app's own lines are under this source, unless they start with a folder's name in quotes.</summary>
    public const string Source = "app";

    private readonly Action<LogSeverity, string> _echo;
    private readonly ILogger _file;
    private readonly Lock _gate = new();
    private ActivityLog? _activity;
    private List<(LogSeverity Level, string Message, DateTimeOffset At)> _before = [];

    public HostLog(string path, Action<LogSeverity, string> echo)
    {
        _echo = echo;
        Earlier = LogExport.Earlier(path); // before this start writes anything
        File = new RollingFileLoggerProvider(path, maxBytes: 2 * 1024 * 1024, keep: 2);
        _file = File.CreateLogger(Source);
    }

    /// <summary>What the file had when the app started (<see cref="AgentOptions.EarlierLog"/>).</summary>
    public IReadOnlyList<EarlierLine> Earlier { get; }

    /// <summary>The file's one writer, for the agent's loggers too.</summary>
    public RollingFileLoggerProvider File { get; }

    /// <summary>The agent exists: its Log page gets the app's lines, also those written before.</summary>
    public void Show(ActivityLog activity)
    {
        lock (_gate)
        {
            _activity = activity;
            foreach (var (level, message, at) in _before) activity.WriteLine(level, Source, message, at: at);
            _before = [];
        }
    }

    public void Write(LogSeverity level, string message)
    {
        _echo(level, message);
        _file.Log(level switch
        {
            LogSeverity.Debug => LogLevel.Debug, LogSeverity.Information => LogLevel.Information, LogSeverity.Warning => LogLevel.Warning, _ => LogLevel.Error,
        }, "{Message}", message);
        lock (_gate)
        {
            if (_activity is { } activity) activity.WriteLine(level, Source, message);
            else _before.Add((level, message, DateTimeOffset.UtcNow));
        }
    }
}
