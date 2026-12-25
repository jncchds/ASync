using ASync.Agent;
using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Client.Core;
using Foundation;
using Microsoft.Extensions.Logging;

namespace ASync.App.iOS;

/// <summary>
/// The sync agent of this app, once per process, as on Android (<c>AndroidAgent</c>): the same <see cref="AgentRuntime"/>
/// as the desktop's service without a control channel, with the Secure Enclave key, the Keychain-sealed store and the
/// iPhone's folder trees. Process-wide on purpose: the UI, the background tasks and pushes, and the File Provider
/// later reach the one agent through <see cref="Connector"/> or <see cref="Runtime"/>; none of them owns it.
/// As on Android, the agent does not run folders on its own interval or at start (iOS suspends the app soon after it leaves
/// the screen, so a timer would mean nothing): <see cref="IosBackground"/> schedules BGTaskScheduler tasks from the folders,
/// and folders run on requests, on the server's events while connected, on a reconnect, when the app comes to the front
/// (<see cref="AppOpened"/>) and, while it stays open, when they are due (<see cref="ForegroundCheck"/>).
/// </summary>
public static class IosAgent
{
    private static readonly Lock Gate = new();
    private static InAppAgent? _agent;
    private static Timer? _foreground;
    private static Timer? _seen;
    private static IosPresence? _presence;
    private static readonly TimeSpan ForegroundCheck = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SeenEvery = TimeSpan.FromMinutes(1);

    public static AgentRuntime Runtime => _agent?.Runtime ?? throw new InvalidOperationException("The agent has not been started.");

    /// <summary>The in-process connector the shared view models use.</summary>
    public static IAgentConnector Connector { get; private set; } = null!;

    public static IosTreeFactory Trees { get; private set; } = null!;

    /// <summary>The app's container (NSHomeDirectory): Documents, Library, tmp. It moves between installs; never store it.</summary>
    public static string Home => NSFileManager.HomeDirectory is { Length: > 0 } home ? home : Environment.GetEnvironmentVariable("HOME") ?? "/";

    /// <summary>
    /// The agent's store: Library/Application Support/async (not Documents, which the Files app shows; not .NET's
    /// ApplicationData, which on iOS is Documents/.config), in the app group's container when the build has the group (the
    /// File Provider extension reads it), in the app's own otherwise (unsigned builds). Excluded from backups: its sealing key
    /// and the device key stay on this device, so a restored copy could not be read anyway.
    /// </summary>
    public static string ConfigDirectory => FileProviderDomains.StoreDirectory;

    public static string LogPath => Path.Combine(Home, "Library", "Logs", "async.log");

    public static string DeviceNoun =>
        UIKit.UIDevice.CurrentDevice.UserInterfaceIdiom == UIKit.UIUserInterfaceIdiom.Pad ? "iPad" : "iPhone";

    /// <summary>The app came to the front, also at launch (<see cref="InAppAgent.AppOpened"/>).</summary>
    public static void AppOpened() => _agent?.AppOpened();

    /// <summary>
    /// The app is open: every few minutes the folders whose interval is over run. Background
    /// tasks do not run while the app is in the foreground, so this keeps a long-open app syncing.
    /// </summary>
    private static void OnActive()
    {
        IosUploadWork.Uploads.AppOpen = true; // before the runs
        if (_foreground is null) IosLog.Write("The app is on the screen."); // not after each glance at Control Center
        BlankScreen.StayAwake();
        StillInFront();
        _seen ??= new Timer(_ => StillInFront(), null, SeenEvery, SeenEvery);
        AppOpened();
        IosPhotos.Access.NotifyChanged(); // the permission may have changed in Settings
        IosCollections.AppActive();
        IosLocalNetwork.Instance.AppActive(); // the local network permission, once it was asked
        _foreground ??= new Timer(_ =>
        {
            if (_agent?.Runtime is not { FoldersLoaded: true } runtime) return;
            foreach (var id in IosBackground.Coordinator.FoldersFor(IosTaskKind.Charging)) runtime.Trigger(id, "due");
        }, null, ForegroundCheck, ForegroundCheck);
    }

    private static void OnBackground()
    {
        IosUploadWork.Uploads.AppOpen = false;
        IosUploadWork.Uploads.Tell(); // iOS may suspend the app now
        IosUploadWork.Uploads.TellQueue();
        IosLog.Write("The app left the screen.");
        _foreground?.Dispose();
        _foreground = null;
        _seen?.Dispose();
        _seen = null;
        _presence?.Left();
    }

    /// <summary>For the activity log, should the app end or leave the screen (<see cref="IosPresence"/>).</summary>
    internal static void StillInFront()
    {
        if (IosUploadWork.Uploads.AppOpen) _presence?.InFront(BlankScreen.IsOpen);
    }

    /// <summary>A line about the app itself, sent once the agent is signed in.</summary>
    internal static void Report(string line)
    {
        IosLog.Warn(line);
        _ = Task.Run(async () =>
        {
            if (await IosBackground.WaitForFoldersAsync(Runtime, TimeSpan.FromMinutes(1), CancellationToken.None)) await Runtime.ReportWake(line, null);
        });
    }

    /// <summary>Starts the agent unless it runs already (idempotent).</summary>
    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_agent is not null) return;
            Directory.CreateDirectory(ConfigDirectory);
            ExcludeFromBackup(ConfigDirectory);
            Directory.CreateDirectory(Path.Combine(Home, "Documents"));
            var loggers = LoggerFactory.Create(b => b
                .AddProvider(IosLog.Host.File)
                .AddProvider(new LineLoggerProvider((level, line) => Console.WriteLine($"ASync [{level}] {line}")))
                .SetMinimumLevel(LogLevel.Information));
            // Picked folders in other providers (iCloud Drive, other apps' File Providers) are read through NSFileCoordinator.
            Trees = new IosTreeFactory(Home, new BookmarkStore(Path.Combine(ConfigDirectory, "bookmarks.json")), NSUrlBookmarks.Instance, DeviceNoun)
            {
                Coordination = NSFileCoordination.Instance,
            };
            var runtime = new AgentRuntime(new AgentOptions
            {
                ConfigDirectory = ConfigDirectory,
                Mode = AgentMode.InApp,
                Version = IosPlatform.Version,
                LogFile = LogPath,
                EarlierLog = IosLog.Host.Earlier,
                CrashReport = Path.Combine(Home, "Documents", CrashReports.FileName),
                WaitForIdentity = true,
                ControlChannel = false,
                Protector = new SealedStoreProtector(new KeychainSealingKey()),
                DeviceKeys = new SecureEnclaveDeviceKeys(),
                LocalTrees = Trees,
                // Background work: BGTaskScheduler schedules the runs (IosBackground); the agent checks the run conditions
                // (NWPathMonitor, the battery, Low Power Mode) before each automatic run.
                Conditions = IosDeviceConditions.Instance,
                RunAtStart = false,
                RunOnInterval = false,
                // A due full rescan waits for Wi-Fi and the charger (iOS has no watched folders, see AGENTS.md).
                FullRescanConditions = new ASync.Contracts.RunConditionsDto(UnmeteredOnly: true, ChargingOnly: true),
                // The web UI may browse the app's Documents; picked folders are chosen on the phone.
                Browse = new IosBrowseScope(Home, DeviceNoun),
                // Photos folders back up PhotoKit; its albums are listed for the web UI under the same browsing setting.
                Media = IosPhotos.Create(ConfigDirectory, Home),
                MediaSource = IosPhotoMapping.Source,
                // New files, and large downloads, go to iOS's own transfers, which go on while the app is suspended.
                SystemUploads = IosUploadWork.Create(ConfigDirectory, Home),
                RestAfterSystemStop = true,
                // Contacts and Calendars folders back up the Contacts framework and EventKit; their lists go to the web UI
                // like the albums.
                Contacts = CreateCollections(),
                Calendars = IosCollections.Calendars,
                ContactsSource = IosContactMapping.Source,
                CalendarsSource = IosEventMapping.Source,
            }, loggers);
            IosLog.Host.Show(runtime.Activity);
            IosDeviceConditions.Instance.Start();
            runtime.Start();
            _agent = new InAppAgent(runtime, e => Console.Error.WriteLine($"ASync: {e}"));
            IosBackground.Attach(runtime, ConfigDirectory);
            IosUploadWork.Attach(runtime);
            IosPhotos.Attach(runtime);
            IosCollections.Attach(runtime);
            // The Files app location: the domain, the account file and the change signals for the extension.
            FileProviderDomains.Attach(runtime);
            _presence = new IosPresence(Path.Combine(ConfigDirectory, "ios-in-front.json"), TimeProvider.System, Report);
            NSNotificationCenter.DefaultCenter.AddObserver(UIKit.UIApplication.DidReceiveMemoryWarningNotification, _ => _presence.MemoryWarning());
            NSNotificationCenter.DefaultCenter.AddObserver(UIKit.UIApplication.DidBecomeActiveNotification, _ => OnActive());
            NSNotificationCenter.DefaultCenter.AddObserver(UIKit.UIApplication.DidEnterBackgroundNotification, _ => OnBackground());
            // Bookmarks of folders that moved elsewhere or went away (after an hour: a form may still be using a new one).
            runtime.FoldersChanged += () =>
            {
                if (!runtime.DeviceRunning || !runtime.FoldersLoaded) return;
                try { Trees.Prune(runtime.Folders.Select(f => f.Folder.LocalPath ?? ""), TimeSpan.FromHours(1)); }
                catch (Exception e) { Console.Error.WriteLine($"ASync: bookmarks: {e.Message}"); }
            };
            Connector = new InProcessAgentConnector(runtime, runtime.Events, () => runtime.IsStarted);
            _agent.Run();
            ExitReports.Start();
        }
    }

    private static ASync.Client.Core.Collections.IContactsSource CreateCollections()
    {
        IosCollections.Create(ConfigDirectory);
        return IosCollections.Contacts;
    }

    private static void ExcludeFromBackup(string directory)
    {
        try
        {
            using var url = NSUrl.CreateFileUrl(directory, isDir: true, relativeToUrl: null);
            url.SetResource(NSUrl.IsExcludedFromBackupKey, NSNumber.FromBoolean(true), out _);
        }
        catch (Exception) { /* best effort */ }
    }
}
