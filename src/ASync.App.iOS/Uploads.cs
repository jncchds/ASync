using ASync.Agent;
using ASync.Client.Core;
using ASync.Client.Core.Sync;
using ASync.Contracts;

namespace ASync.App.iOS;

/// <summary>
/// The uploads iOS carries out while the app is suspended (AGENTS.md "iOS uploads by the system"): the background URLSession behind
/// <see cref="IosUploads"/>, which decides and cleans up. When iOS has sent everything it wakes the app
/// (<see cref="HandleEvents"/>): the folders run again, record what arrived and hand over the next files.
/// </summary>
public static class IosUploadWork
{
    public const string SessionId = "ua.pp.chds.async.uploads";

    private static readonly NSObject Main = new();
    private static UploadSession? _session;
    private static AgentRuntime? _runtime;
    private static volatile Dictionary<int, string> _names = [];
    private static bool _delivered;

    public static IosUploads Uploads { get; private set; } = null!;

    private static void Log(string message) => IosLog.Write(message);
    private static void Warn(string message) => IosLog.Warn(message);

    /// <summary>Before the agent starts. The bodies go to Library/Caches: not in backups, and iOS may empty it when it needs the space.</summary>
    public static IosUploads Create(string configDirectory, string home)
    {
        var session = new UploadSession();
        Uploads = new IosUploads(session, Path.Combine(configDirectory, "ios-uploads.json"), Path.Combine(home, "Library", "Caches", "async-uploads"),
            FreeBytes, TimeProvider.System, Log, Warn) { NameOf = id => _names.GetValueOrDefault(id) };
        _session = session;
        session.Open();
        return Uploads;
    }

    public static void Attach(AgentRuntime runtime)
    {
        _runtime = runtime;
        Uploads.FolderFinished += id => runtime.Trigger(id, "uploads by iOS finished");
        _ = Task.Run(async () =>
        {
            // What iOS finished while the app was not running is told to a new session first.
            await Task.Delay(TimeSpan.FromSeconds(10));
            try { await Uploads.SweepAsync(); }
            catch (Exception e) { Warn($"Uploads: cleaning up: {e.Message}"); }
        });
    }

    /// <summary>The folder list arrived or changed: uploads of paused and removed folders are taken back; signed out, all of them.</summary>
    public static void FoldersChanged(IReadOnlyList<DeviceFolderDto> folders, bool loaded, bool signedOut)
    {
        if (loaded) _names = folders.ToDictionary(f => f.FolderId, f => f.Name);
        if (signedOut) Uploads.Clear();
        else if (loaded) Uploads.Keep([.. folders.Where(IosUploads.MayTransfer).Select(f => f.FolderId)]);
    }

    private static long? FreeBytes()
    {
        try { return (long?)NSFileManager.DefaultManager.GetFileSystemAttributes(IosAgent.Home)?.FreeSize; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// iOS finished uploads and started or resumed the app for it (<c>handleEventsForBackgroundURLSession</c>). <paramref name="completion"/>
    /// is called once the folders ran, or the time is up: iOS then suspends the app again. Each call answers its own, also when a second one
    /// comes while the first is at work.
    /// </summary>
    public static void HandleEvents(string identifier, Action completion)
    {
        if (identifier != SessionId)
        {
            completion();
            return;
        }
        var longest = new CancellationTokenSource(IosWake.Longest); // not disposed: it only ends
        IosAgent.EnsureStarted();
        _runtime?.Resume();
        var work = Task.Run(async () =>
        {
            // The session tells its results and then "all told", before or after this call.
            for (var i = 0; i < 40 && !Volatile.Read(ref _delivered); i++) await Task.Delay(250);
            Volatile.Write(ref _delivered, false);
            try { await RunAsync(); }
            catch (Exception e) { Warn($"Uploads: {e.Message}"); }
            return true;
        });
        _ = Task.Run(async () =>
        {
            await IosDeadline.WithinAsync(work, longest.Token, TimeSpan.Zero, otherwise: false, late: () => Warn("Uploads: the wake-up is still at work; iOS got its answer."));
            Main.BeginInvokeOnMainThread(completion);
        });
    }

    private static async Task RunAsync()
    {
        if (_runtime is not { } runtime) return;
        var done = Uploads.Tell();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18)); // of iOS's 30, with the wait above
        using var stop = limit.Token.Register(() => IosBackground.StopRuns(runtime, "iOS's time after its uploads is over"));
        if (!await IosBackground.WaitForFoldersAsync(runtime, TimeSpan.FromSeconds(15), limit.Token)) return;
        var ids = Uploads.TakeFoldersToRun();
        Log($"Uploads: iOS finished; {ids.Count} folder(s) to run.");
        var told = done is null ? Task.CompletedTask : runtime.ReportWake($"Woken by iOS after its uploads: {done}", "uploads by iOS finished");
        var results = await Task.WhenAll(ids.Select(id => runtime.RunAutomaticAsync(id, TimeSpan.FromSeconds(15), limit.Token, "uploads by iOS finished")));
        IosBackground.Coordinator.Interrupted([.. results.Where(IosBackgroundPlan.IsStopped).Select(r => r.FolderId)]);
        try { await told.WaitAsync(TimeSpan.FromSeconds(3)); } // iOS suspends the app after this
        catch (TimeoutException) { } // it goes with the next one
    }

    /// <summary>For the automation: what waits and what is on disk.</summary>
    internal static (int Waiting, int Files, long Bytes) State()
    {
        var files = Directory.Exists(Uploads.SpoolDirectory) ? new DirectoryInfo(Uploads.SpoolDirectory).GetFiles() : [];
        return (Uploads.Waiting, files.Length, files.Sum(f => f.Length));
    }

    /// <summary>The background URLSession: one task per id (its task description): an upload sent from the body's file, or a download.</summary>
    private sealed class UploadSession : NSUrlSessionDownloadDelegate, IIosUploadSession
    {
        private NSUrlSession _urls = null!;

        public void Open()
        {
            using var configuration = NSUrlSessionConfiguration.CreateBackgroundSessionConfiguration(SessionId);
            configuration.SessionSendsLaunchEvents = true;
            configuration.Discretionary = false; // as soon as the network allows, not when iOS finds it convenient
            configuration.TimeoutIntervalForResource = IosUploads.Expiry.TotalSeconds;
            configuration.HttpMaximumConnectionsPerHost = 3;
            // Nothing of the uploads stays in the app's caches.
            configuration.URLCache = null;
            configuration.HttpCookieStorage = null;
            configuration.URLCredentialStorage = null;
            _urls = NSUrlSession.FromConfiguration(configuration, (INSUrlSessionDelegate)this, null);
        }

        public bool Start(string id, SystemUpload upload, DateTimeOffset? notBefore = null)
        {
            try
            {
                using var url = new NSUrl(upload.Url.AbsoluteUri);
                using var request = new NSMutableUrlRequest(url) { HttpMethod = "PUT" };
                request[UploadTicketsDto.Header] = upload.Ticket;
                request["Content-Type"] = "application/octet-stream";
                // What the folder's "only on Wi-Fi" means everywhere (IosConditions.Map): neither mobile data and hotspots nor Low Data Mode.
                request.AllowsExpensiveNetworkAccess = !upload.UnmeteredOnly;
                request.AllowsConstrainedNetworkAccess = !upload.UnmeteredOnly;
                using var body = NSUrl.CreateFileUrl(upload.Body, false, null);
                var task = _urls.CreateUploadTask(request, body);
                task.TaskDescription = id;
                task.CountOfBytesClientExpectsToSend = upload.BodySize;
                if (notBefore is { } at) task.EarliestBeginDate = (NSDate)at.UtcDateTime;
                task.Resume();
                return true;
            }
            catch (Exception e)
            {
                Warn($"Uploads: iOS did not take a file: {e.Message}");
                return false;
            }
        }

        public bool Start(string id, SystemDownload download, DateTimeOffset? notBefore = null)
        {
            try
            {
                using var url = new NSUrl(download.Url.AbsoluteUri);
                using var request = new NSMutableUrlRequest(url) { HttpMethod = "GET" };
                request[DownloadTicketsDto.Header] = download.Ticket;
                request.AllowsExpensiveNetworkAccess = !download.UnmeteredOnly;
                request.AllowsConstrainedNetworkAccess = !download.UnmeteredOnly;
                var task = _urls.CreateDownloadTask(request);
                task.TaskDescription = id;
                task.CountOfBytesClientExpectsToReceive = download.Length;
                if (notBefore is { } at) task.EarliestBeginDate = (NSDate)at.UtcDateTime;
                task.Resume();
                return true;
            }
            catch (Exception e)
            {
                Warn($"Downloads: iOS did not take a file: {e.Message}");
                return false;
            }
        }

        /// <summary>iOS deletes its file when this returns. An error page of the server comes here too: <see cref="DidCompleteWithError"/> tells its status.</summary>
        public override void DidFinishDownloading(NSUrlSession session, NSUrlSessionDownloadTask downloadTask, NSUrl location)
        {
            try
            {
                if (downloadTask.TaskDescription is { } id && (downloadTask.Response as NSHttpUrlResponse)?.StatusCode is 200 && location.Path is { } from
                    && Uploads.FetchedTo(id) is { } to) File.Move(from, to, overwrite: true);
            }
            catch (Exception e) { Warn($"Downloads: {e.Message}"); }
        }

        public void Cancel(string id) => _ = Task.Run(async () =>
        {
            foreach (var task in await _urls.GetAllTasksAsync())
                if (task.TaskDescription == id) task.Cancel();
        });

        public async Task<IReadOnlyCollection<string>> RunningAsync() =>
            [.. (await _urls.GetAllTasksAsync()).Select(t => t.TaskDescription).OfType<string>()];

        public override void DidCompleteWithError(NSUrlSession session, NSUrlSessionTask task, NSError? error)
        {
            if (task.TaskDescription is not { } id) return;
            try { Uploads.Completed(id, error is null ? (int?)(task.Response as NSHttpUrlResponse)?.StatusCode : null, error is null ? null : Words(error)); }
            catch (Exception e) { Warn($"Uploads: {e.Message}"); }
        }

        /// <summary>iOS's words with the code to look up, and why it dropped a task if it says so.</summary>
        private static string Words(NSError error)
        {
            var domain = error.Domain == NSError.NSUrlErrorDomain ? "" : error.Domain + " ";
            var why = (error.UserInfo?["NSURLErrorBackgroundTaskCancelledReasonKey"] as NSNumber)?.Int32Value switch
            {
                0 => ", the app was force-quit",
                1 => ", Background App Refresh is off",
                2 => ", iOS was short of resources",
                _ => "",
            };
            return $"{error.LocalizedDescription.TrimEnd('.')} ({domain}{error.Code}{why})";
        }

        public override void DidFinishEventsForBackgroundSession(NSUrlSession session) => Volatile.Write(ref _delivered, true);
    }
}
