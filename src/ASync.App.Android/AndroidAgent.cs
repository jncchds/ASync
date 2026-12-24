using Android.Content;
using Android.Util;
using ASync.Agent;
using ASync.Agent.Control;
using ASync.App.Services;
using Microsoft.Extensions.Logging;

namespace ASync.App.Android;

/// <summary>
/// The sync agent of this app, once per process: the same <see cref="AgentRuntime"/> as the desktop's service, without
/// a control channel (no separate process talks to it), with the Android Keystore for the device key and the store's
/// secrets and SAF trees for the folders. Process-wide on purpose: the activity, WorkManager jobs, the push receiver and
/// the documents provider all reach the one agent through <see cref="Connector"/> (or <see cref="Runtime"/>); none of
/// them owns it, and it keeps running when the activity goes away (as long as Android keeps the process).
/// </summary>
public static class AndroidAgent
{
    private static readonly Lock Gate = new();
    private static InAppAgent? _agent;

    public static AgentRuntime Runtime => _agent?.Runtime ?? throw new InvalidOperationException("The agent has not been started.");

    /// <summary>The in-process connector the shared view models use.</summary>
    public static IAgentConnector Connector { get; private set; } = null!;

    public static string ConfigDirectory(Context context) => Path.Combine(context.FilesDir!.AbsolutePath, "async");

    /// <summary>The agent's log file (Share log…), in the app's private storage and out of backups.</summary>
    internal static string LogPath(Context context) => Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "logs", "async.log");

    /// <summary>
    /// A file modified less than this long ago waits for the next run (Android touches a new file's time again a few
    /// seconds after it was closed: seen on the emulator; without this the file went up twice).
    /// </summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// <summary>The app came to the front (<see cref="InAppAgent.AppOpened"/>).</summary>
    public static void AppOpened() => _agent?.AppOpened();

    /// <summary>Starts the agent unless it runs already (idempotent; any component may call it first).</summary>
    public static void EnsureStarted(Context context)
    {
        lock (Gate)
        {
            if (_agent is not null) return;
            var app = context.ApplicationContext ?? context;
            var loggers = LoggerFactory.Create(b => b
                .AddProvider(new LineLoggerProvider(WriteLog))
                .AddProvider(AndroidLog.Host.File) // logcat forgets
                .SetMinimumLevel(LogLevel.Information));
            var runtime = new AgentRuntime(new AgentOptions
            {
                ConfigDirectory = ConfigDirectory(app),
                Mode = AgentMode.InApp,
                Version = AndroidPlatform.Version,
                LogFile = LogPath(app),
                EarlierLog = AndroidLog.Host.Earlier,
                WaitForIdentity = true,
                ControlChannel = false,
                Protector = new KeystoreSecretProtector(),
                DeviceKeys = new KeystoreDeviceKeys(),
                LocalTrees = new AndroidTreeFactory(app.ContentResolver!),
                // Background work: WorkManager schedules the runs (with the conditions as constraints), the agent
                // checks the conditions itself for runs it starts, and a just-written file waits to settle.
                Conditions = new AndroidConditions(app),
                SettleTime = SettleTime,
                RunAtStart = false,
                RunOnInterval = false,
                // A due full rescan of a watched folder (All files access) waits for Wi-Fi and the charger.
                FullRescanConditions = new ASync.Contracts.RunConditionsDto(UnmeteredOnly: true, ChargingOnly: true),
                // The web UI may browse the shared storage's real paths, with All files access only.
                Browse = new PhoneBrowseScope(AndroidStorage.Instance),
                // Photos folders back up MediaStore; its albums are listed for the web UI under the same browsing setting.
                Media = new AndroidMediaLibrary(app),
                MediaSource = AndroidMediaLibrary.Source,
                // Contacts and Calendars folders back up the providers; their lists for the web UI under the same setting.
                Contacts = new AndroidContactsSource(app),
                Calendars = new AndroidCalendarSource(app),
                ContactsSource = AndroidContactsSource.Source,
                CalendarsSource = AndroidCalendarSource.Source,
            }, loggers);
            AndroidLog.Host.Show(runtime.Activity);
            runtime.Start();
            _agent = new InAppAgent(runtime, AndroidLog.Error);
            BackgroundWork.Attach(app, runtime);
            Connector = new InProcessAgentConnector(runtime, runtime.Events, () => runtime.IsStarted);
            _agent.Run();
            ExitReports.Tell(app, runtime);
        }
    }

    /// <summary>The agent's log into logcat (tag "ASync"): <c>adb logcat -s ASync</c>.</summary>
    private static void WriteLog(LogLevel level, string line)
    {
        switch (level)
        {
            case LogLevel.Warning: Log.Warn("ASync", line); break;
            case LogLevel.Error or LogLevel.Critical: Log.Error("ASync", line); break;
            default: Log.Info("ASync", line); break;
        }
    }
}
