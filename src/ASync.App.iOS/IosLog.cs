using ASync.Agent;
using Microsoft.Extensions.Logging;

namespace ASync.App.iOS;

/// <summary>
/// The app's own lines (background tasks, uploads, the Files app, …): to the console as <c>ASync: …</c>, which the smoke tests read, and
/// into the agent's log file, so Share log… and the web UI's Log… have them too.
/// </summary>
internal static class IosLog
{
    /// <summary>The log file's one writer, shared with the agent.</summary>
    public static readonly RollingFileLoggerProvider File = new(IosAgent.LogPath, maxBytes: 2 * 1024 * 1024, keep: 2);

    private static readonly ILogger App = File.CreateLogger("app");

    public static void Write(string message)
    {
        Console.WriteLine($"ASync: {message}");
        App.LogInformation("{Message}", message);
    }
}
