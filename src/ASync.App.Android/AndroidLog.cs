using Android.App;
using Android.Util;
using ASync.Agent;
using ASync.Contracts;

namespace ASync.App.Android;

/// <summary>
/// The app's own lines (WorkManager's jobs, wake-ups, the documents provider, …): to logcat (tag "ASync"), which the smoke tests read and
/// Android soon forgets, and where the agent's go (<see cref="HostLog"/>). Use it, not <see cref="Log"/>.
/// </summary>
internal static class AndroidLog
{
    public static readonly HostLog Host = new(AndroidAgent.LogPath(Application.Context), (level, message) =>
    {
        switch (level)
        {
            case LogSeverity.Error: Log.Error("ASync", message); break;
            case LogSeverity.Warning: Log.Warn("ASync", message); break;
            case LogSeverity.Debug: Log.Debug("ASync", message); break;
            default: Log.Info("ASync", message); break;
        }
    });

    public static void Info(string message) => Host.Write(LogSeverity.Information, message);
    public static void Warn(string message) => Host.Write(LogSeverity.Warning, message);
    public static void Error(string message) => Host.Write(LogSeverity.Error, message);
}
