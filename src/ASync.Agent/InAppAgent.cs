using Microsoft.Extensions.Logging;

namespace ASync.Agent;

/// <summary>
/// The agent inside a phone app (Android, iOS), once per process: it runs until the process ends, and every folder runs
/// when the app comes to the front (at most once a minute; at a cold start as soon as the folder list is loaded). The
/// heads build the <see cref="AgentRuntime"/> with their platform's parts and start it; this runs it.
/// </summary>
public sealed class InAppAgent
{
    /// <summary>Coming to the front more often than this runs the folders only the first time.</summary>
    public static readonly TimeSpan OpenedInterval = TimeSpan.FromMinutes(1);

    private readonly Action<string> _error;
    private readonly CancellationTokenSource _stop = new();
    private long _lastOpened;
    private volatile bool _openPending;

    /// <param name="runtime">The agent, started (<see cref="AgentRuntime.Start"/>).</param>
    /// <param name="error">Where an error that stops the agent is written (logcat, the console).</param>
    public InAppAgent(AgentRuntime runtime, Action<string> error)
    {
        Runtime = runtime;
        _error = error;
        runtime.FoldersChanged += () =>
        {
            if (!_openPending || !runtime.FoldersLoaded) return;
            _openPending = false;
            AppOpened();
        };
    }

    public AgentRuntime Runtime { get; }

    /// <summary>Runs the agent in the background until the process ends.</summary>
    public void Run() => _ = Task.Run(async () =>
    {
        try { await Runtime.RunAsync(_stop.Token); }
        catch (Exception e) { _error($"The agent stopped: {e}"); }
    });

    /// <summary>The app came to the front (also at launch): run every folder, as a desktop agent does at start.</summary>
    public void AppOpened()
    {
        Runtime.Resume();
        if (!Runtime.FoldersLoaded)
        {
            _openPending = true;
            return;
        }
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastOpened);
        if (last != 0 && now - last < (long)OpenedInterval.TotalMilliseconds) return;
        Interlocked.Exchange(ref _lastOpened, now);
        Runtime.TriggerAll("app opened");
    }
}

/// <summary>Log lines (Information and up) handed to a platform's log: "Category: message ExceptionType: its message".</summary>
public sealed class LineLoggerProvider(Action<LogLevel, string> write) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new LineLogger(categoryName, write);
    public void Dispose() { }

    private sealed class LineLogger(string category, Action<LogLevel, string> write) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            write(logLevel, $"{category}: {formatter(state, exception)}{(exception is null ? "" : $" {exception.GetType().Name}: {exception.Message}")}");
        }
    }
}
