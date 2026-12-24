using ASync.Agent;
using ASync.Contracts;

namespace ASync.App.iOS;

/// <summary>
/// The app's own lines (background tasks, uploads, the Files app, …): to the console as <c>ASync: …</c>, which the smoke tests read, and
/// where the agent's go (<see cref="HostLog"/>).
/// </summary>
internal static class IosLog
{
    public static readonly HostLog Host = new(IosAgent.LogPath, (_, message) => Console.WriteLine($"ASync: {message}"));

    public static void Write(string message) => Host.Write(LogSeverity.Information, message);

    /// <summary>Something went wrong: found when only warnings and errors are looked at.</summary>
    public static void Warn(string message) => Host.Write(LogSeverity.Warning, message);
}
