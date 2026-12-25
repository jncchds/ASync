using ASync.App.iOS;
using ASync.Client.Core.Sync;
using ASync.Contracts;

namespace ASync.App.Tests;

/// <summary>
/// The uploads iOS carries out for the app (src/ASync.App.iOS/Shared/IosUploads.cs): what is queued and remembered over restarts,
/// and that the files written for them never pile up: capped, and deleted however an upload ends.
/// </summary>
public sealed class IosUploadsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "async-iosuploads-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeSession _session = new();
    private readonly Clock _clock = new();
    private long? _free = 50L << 30;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSession : IIosUploadSession
    {
        public Dictionary<string, SystemUpload> Tasks { get; } = [];
        public List<string> Cancelled { get; } = [];
        public bool Refuses { get; set; }

        public Dictionary<string, DateTimeOffset?> NotBefore { get; } = [];

        public bool Start(string id, SystemUpload upload, DateTimeOffset? notBefore = null)
        {
            if (!Refuses) (Tasks[id], NotBefore[id]) = (upload, notBefore);
            return !Refuses;
        }

        public Dictionary<string, SystemDownload> Downloads { get; } = [];

        public bool Start(string id, SystemDownload download, DateTimeOffset? notBefore = null)
        {
            if (!Refuses) (Downloads[id], NotBefore[id]) = (download, notBefore);
            return !Refuses;
        }

        public void Cancel(string id)
        {
            Tasks.Remove(id);
            Downloads.Remove(id);
            Cancelled.Add(id);
        }

        public Task<IReadOnlyCollection<string>> RunningAsync() => Task.FromResult<IReadOnlyCollection<string>>([.. Tasks.Keys, .. Downloads.Keys]);
    }

    private string Spool => Path.Combine(_dir, "spool");
    private IosUploads New() => new(_session, Path.Combine(_dir, "ios-uploads.json"), Spool, () => _free, _clock, _ => { });
    private string[] OnDisk => Directory.Exists(Spool) ? Directory.GetFiles(Spool) : [];

    private bool Queue(IosUploads uploads, string path, int folder = 1, long? claimedSize = null, int? part = null)
    {
        Directory.CreateDirectory(Spool);
        var body = Path.Combine(Spool, Guid.NewGuid().ToString("N") + ".body");
        File.WriteAllBytes(body, new byte[100]);
        return uploads.Enqueue(new SystemUpload(folder, path, 100, 1, body, claimedSize ?? 100, new Uri("https://server.example/api/ticket-uploads"), "ticket", false, part));
    }

    private string IdOf(string path) => _session.Tasks.Single(t => t.Value.Path == path).Key;

    private static SystemDownload Range(string path, long from, long length = 100, int folder = 1) =>
        new(folder, path, 1000, 1, from, length, new Uri("https://server.example/api/ticket-downloads"), "ticket", false);

    [Fact]
    public async Task ADownloadedRange_StaysUntilARunTookIt_AlsoOverARestart()
    {
        var uploads = New();
        Assert.True(uploads.Enqueue(Range("video.mov", 0)));
        Assert.True(uploads.Enqueue(Range("video.mov", 100)));
        Assert.Empty(uploads.Of(1)); // no upload of the folder
        var (first, second) = (_session.Downloads.Single(d => d.Value.From == 0).Key, _session.Downloads.Single(d => d.Value.From == 100).Key);

        // The server restarts: tried again by iOS. Then it arrives; the other one comes cut short.
        uploads.Completed(first, 503, null);
        Assert.Equal(_clock.Now + IosUploads.Retries[0], _session.NotBefore[first]);
        File.WriteAllBytes(uploads.FetchedTo(first)!, new byte[100]);
        uploads.Completed(first, 200, null);
        File.WriteAllBytes(uploads.FetchedTo(second)!, new byte[40]);
        uploads.Completed(second, 200, null);
        Assert.Null(uploads.FetchedTo(first));
        Assert.Equal([1], uploads.TakeFoldersToRun());
        Assert.Equal(IosUploads.MaxBytes - 100, uploads.Room().Bytes); // it still takes space

        _session.Downloads.Clear();
        _clock.Now += TimeSpan.FromMinutes(5);
        uploads = New();
        await uploads.SweepAsync();
        var piece = Assert.Single(uploads.PiecesOf(1));
        Assert.Equal((0, 100, "video.mov"), (piece.From, piece.Length, piece.Path));
        Assert.True(File.Exists(piece.File));
        uploads.Release([piece.Id]);
        Assert.Empty(OnDisk);
        Assert.Empty(uploads.PiecesOf(1));
        Assert.Empty(uploads.TakeFoldersToRun());
    }

    [Fact]
    public void DownloadsAreLeftToIos_OnlyWhileTheAppMayBeSuspended()
    {
        var uploads = New();
        Assert.True(uploads.Leaves);
        uploads.GoesOn = () => true; // a sync the person started, iOS 26
        Assert.False(uploads.Leaves);
        uploads.GoesOn = () => false;
        uploads.AppOpen = true;
        Assert.False(uploads.Leaves);
    }

    [Theory]
    [InlineData(SyncMode.Backup, false, true)]
    [InlineData(SyncMode.TwoWay, false, true)]
    [InlineData(SyncMode.Mirror, false, true)]
    [InlineData(SyncMode.TwoWay, true, false)]
    public void TheFolderList_LeavesTheTransfersOfEveryActiveFolder(SyncMode mode, bool paused, bool stays) =>
        Assert.Equal(stays, IosUploads.MayTransfer(new DeviceFolderDto(1, "f", mode, FolderEncryption.None, FolderKind.Files, 15, [], new RetentionDto(), 30, 30,
            1, true, "/x", null, paused, Layout: FolderLayout.Open)));

    [Fact]
    public void EveryBody_IsDeletedWhenItsUploadEnds_ArrivedOrFailedOrRefused()
    {
        var uploads = New();
        var finished = new List<int>();
        uploads.FolderFinished += finished.Add;
        Queue(uploads, "a.jpg");
        Queue(uploads, "b.jpg");
        Assert.Equal((2, 2), (uploads.Waiting, OnDisk.Length));

        uploads.Completed(IdOf("a.jpg"), 204, null);
        Assert.Single(OnDisk);
        Assert.Empty(finished);
        uploads.Completed(IdOf("b.jpg"), 400, null);
        Assert.Empty(OnDisk);
        Assert.Equal([1], finished);

        // The one that arrived waits for a run to record it; the failed one is that run's to decide about again.
        Assert.Equal([new HandedUpload("a.jpg", 100, 1, Done: true)], uploads.Of(1));
        Assert.Equal([1], New().FoldersToRecord); // also after a restart
        uploads.Recorded(1, ["a.jpg"]);
        Assert.Empty(New().Of(1));

        _session.Refuses = true;
        Assert.False(Queue(uploads, "c.jpg"));
        Assert.Empty(OnDisk);
        Assert.Empty(uploads.Of(1));
    }

    [Fact]
    public void Room_IsCapped_AndNoneIsTakenFromAnIPhoneThatIsNearlyFull()
    {
        var uploads = New();
        Assert.Equal((IosUploads.MaxFiles, IosUploads.MaxBytes), uploads.Room());
        Queue(uploads, "big.mov", claimedSize: IosUploads.MaxBytes - 10);
        Assert.Equal((IosUploads.MaxFiles - 1, 10L), uploads.Room());
        uploads.Completed(IdOf("big.mov"), 204, null);
        Assert.Equal(IosUploads.MaxBytes, uploads.Room().Bytes);
        for (var i = 0; i < IosUploads.MaxFiles; i++) Queue(uploads, $"{i}.jpg");
        Assert.Equal((0, 0L), uploads.Room());
        uploads.Cancel(null);
        _free = IosUploads.KeepFree + 5;
        Assert.Equal(5, uploads.Room().Bytes);
        _free = IosUploads.KeepFree - 5;
        Assert.Equal((0, 0L), uploads.Room());
    }

    [Fact]
    public void AServerThatIsAway_CostsNoUpload_IosTriesTheSameOnesLater()
    {
        var uploads = New();
        foreach (var path in new[] { "a.jpg", "b.jpg", "c.jpg" }) Queue(uploads, path);
        var a = IdOf("a.jpg");
        uploads.Completed(a, 502, null);
        uploads.Completed(IdOf("b.jpg"), 503, null);
        uploads.Completed(IdOf("c.jpg"), null, "The network connection was lost.");

        Assert.Equal((3, 3), (uploads.Waiting, OnDisk.Length)); // no pause, nothing to make again
        Assert.NotEqual(0, uploads.Room().Files);
        Assert.All(_session.NotBefore.Values, at => Assert.Equal(_clock.Now + IosUploads.Retries[0], at));
        Assert.Empty(uploads.TakeFoldersToRun());

        // The app was ended meanwhile: the next answer is about the same upload, with the same permission and a longer wait.
        uploads = New();
        uploads.Completed(a, null, "timed out");
        Assert.Equal(_clock.Now + IosUploads.Retries[1], _session.NotBefore[a]);
        Assert.Equal("ticket", _session.Tasks[a].Ticket);
        for (var i = 2; i < IosUploads.Retries.Count; i++) uploads.Completed(a, 500, null);
        uploads.Completed(a, 500, null);
        Assert.Equal((2, 2), (uploads.Waiting, OnDisk.Length)); // often enough: a run decides again
        Assert.Equal([1], uploads.TakeFoldersToRun());
        Assert.Empty(uploads.TakeFoldersToRun());
    }

    [Fact]
    public void ABatchThatFailedAsAWhole_StillGetsItsFolderRun_AlsoAfterARestart()
    {
        var uploads = New();
        Queue(uploads, "a.jpg", folder: 4);
        uploads.Completed(IdOf("a.jpg"), 507, null); // over the quota: not tried again
        Assert.Empty(OnDisk);
        Assert.Equal([4], New().TakeFoldersToRun());

        Queue(uploads, "purged.jpg", folder: 5);
        File.Delete(Assert.Single(OnDisk)); // iOS emptied the caches
        uploads.Completed(IdOf("purged.jpg"), null, "file not found");
        Assert.Contains(5, uploads.TakeFoldersToRun());
    }

    [Fact]
    public void AVideoInParts_IsOneUpload_DoneOnlyWhenTheServerHasTheFile()
    {
        var uploads = New();
        var finished = new List<int>();
        uploads.FolderFinished += finished.Add;
        var video = new OfferedUpload("long.mov", 100, 1);
        string Id(int part) => _session.Tasks.Single(t => t.Value.Part == part).Key;
        Queue(uploads, "long.mov", part: 0);
        Queue(uploads, "long.mov", part: 1);
        Assert.Equal([0, 1], uploads.PartsOf(1, video).Order());
        Assert.Empty(uploads.PartsOf(1, video with { Modified = 2 })); // changed on the phone: these are the old one's
        Assert.Equal([new HandedUpload("long.mov", 100, 1, Done: false, Parts: true)], uploads.Of(1));

        uploads.Completed(Id(0), 204, null);
        Assert.Equal([1], uploads.PartsOf(1, video));
        uploads.Completed(Id(1), 204, null);
        Assert.Empty(uploads.Of(1)); // the run queues the next parts
        Assert.Equal([1], finished);
        Assert.Equal([1], New().TakeFoldersToRun());

        uploads = New();
        Queue(uploads, "long.mov", part: 2);
        uploads.Completed(_session.Tasks.Last(t => t.Value.Part == 2).Key, 201, null);
        Assert.Equal([new HandedUpload("long.mov", 100, 1, Done: true, Parts: true)], New().Of(1));
        Assert.Empty(OnDisk);
    }

    [Fact]
    public void AFullQueue_CallsForMore_AsSoonAsThereIsRoom_NotOnlyWhenAllOfItIsThrough()
    {
        var uploads = New();
        var finished = new List<int>();
        uploads.FolderFinished += finished.Add;
        Queue(uploads, "a.mov", claimedSize: IosUploads.MaxBytes - 200);
        Assert.False(uploads.HasRoom);
        Assert.True(uploads.IsBusy);
        Queue(uploads, "b.jpg");
        Queue(uploads, "c.jpg");
        uploads.Completed(IdOf("b.jpg"), 204, null);
        Assert.Empty(finished); // still full
        uploads.Completed(IdOf("a.mov"), 204, null);
        Assert.True(uploads.HasRoom);
        Assert.Equal([1], finished);
        Assert.Equal(1, uploads.Waiting);
    }

    [Fact]
    public void OnANearlyFullIPhone_AQuarterOfTheLittleRoomIsEnough()
    {
        _free = IosUploads.KeepFree + (200L << 20);
        var uploads = New();
        Assert.True(uploads.HasRoom); // far less than a quarter of MaxBytes
        _free = IosUploads.KeepFree + (10L << 20);
        Assert.False(uploads.HasRoom);
    }

    [Fact]
    public void TheList_IsNotWrittenWholeForEachUpload_AndIsTheSameAfterARestart_AlsoWithAHalfWrittenLine()
    {
        var list = Path.Combine(_dir, "ios-uploads.json");
        var uploads = New();
        Queue(uploads, "first.jpg");
        var whole = File.ReadAllText(list);
        for (var i = 0; i < 20; i++) Queue(uploads, $"{i}.jpg", folder: 2);
        uploads.Completed(IdOf("3.jpg"), 204, null);
        uploads.Completed(IdOf("4.jpg"), 413, null);
        Assert.Equal(whole, File.ReadAllText(list));
        File.AppendAllText(list + ".changes", "{\"Id\":\"half");

        var again = New();
        Assert.Equal(uploads.Of(2).OrderBy(u => u.Path), again.Of(2).OrderBy(u => u.Path));
        Assert.Equal((19, 19), (again.Waiting, again.Of(2).Count));
        Assert.Equal([2], again.TakeFoldersToRun());
        Assert.False(File.Exists(list + ".changes")); // written whole with the first change after the start
        Assert.Equal(19, New().Waiting);

        for (var i = 0; i < 600; i++)
        {
            Queue(again, "x.jpg", folder: 3);
            again.Cancel(3);
        }
        Assert.InRange(new FileInfo(list + ".changes").Length, 0, 1_000_000);
        Assert.Equal(19, New().Waiting);
    }

    [Fact]
    public async Task AListThatCannotBeReadYet_IsNotAnEmptyOne_NothingIsTakenBackFromIos()
    {
        Queue(New(), "a.jpg");
        var list = Path.Combine(_dir, "ios-uploads.json");
        IosUploads uploads;
        using (new FileStream(list, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // the iPhone was not unlocked yet
        {
            uploads = New();
            await uploads.SweepAsync();
            Assert.Empty(_session.Cancelled);
            Assert.Equal((0, 0L), uploads.Room());
            Assert.False(Queue(uploads, "b.jpg"));
            Assert.Single(OnDisk);
        }
        await uploads.SweepAsync();
        Assert.Empty(_session.Cancelled);
        Assert.Equal(1, uploads.Waiting);
        Assert.True(Queue(uploads, "b.jpg"));
        Assert.Equal(2, New().Waiting);
    }

    [Fact]
    public void ALongOutage_IsNoReasonToStopIosUploads_HoweverManyFilesWaited()
    {
        var uploads = New();
        void Outage()
        {
            for (var i = 0; i < 5; i++) Queue(uploads, $"{i}.jpg");
            foreach (var id in _session.Tasks.Keys.ToList())
                for (var i = 0; i <= IosUploads.Retries.Count; i++) uploads.Completed(id, null, "The Internet connection appears to be offline.");
            _session.Tasks.Clear();
        }
        Outage();
        Assert.False(uploads.IsPaused);
        Assert.Equal(0, uploads.Waiting);
        // Again and again without a success between: iOS's uploads may not get through at all.
        for (var i = 1; i < IosUploads.FailuresBeforePause; i++)
        {
            _clock.Now += TimeSpan.FromHours(10);
            Outage();
        }
        Assert.True(uploads.IsPaused);
    }

    [Fact]
    public void WhatIosDid_IsOneLineAFolder_ProblemsNameTheFile()
    {
        List<string> log = [], warnings = [];
        var uploads = new IosUploads(_session, Path.Combine(_dir, "ios-uploads.json"), Spool, () => _free, _clock, log.Add, warnings.Add)
        {
            NameOf = id => id == 1 ? "Photos" : null,
        };
        for (var i = 0; i < 10; i++) Queue(uploads, $"{i}.jpg", claimedSize: 3L << 20);
        Queue(uploads, "long.mov", part: 2, claimedSize: 32L << 20);
        _clock.Now += TimeSpan.FromMinutes(125);
        for (var i = 0; i < 3; i++) uploads.Completed(IdOf($"{i}.jpg"), 204, null);
        for (var i = 3; i < 5; i++) uploads.Completed(IdOf($"{i}.jpg"), 503, null);
        uploads.Completed(IdOf("long.mov"), 413, null);

        Assert.Equal("\"Photos\": iOS could not upload long.mov (part 3, 32 MB): the server answered 413.", Assert.Single(warnings));
        Assert.Equal("\"Photos\": iOS uploaded 3 files, 9 MB, within 2 h 5 min; 1 failed; no answer 2 times, tried again later; 7 waiting (21 MB)", uploads.Tell());
        Assert.Contains(log, l => l.Contains("iOS tries 3.jpg (3 MB) again after 1 min: the server answered 503", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("4.jpg", StringComparison.Ordinal));
        Assert.Null(uploads.Tell());
    }

    [Fact]
    public void WhatIosHasToGoOnWith_IsInTheLog_AndWhatLimitsIt()
    {
        List<string> log = [];
        var uploads = new IosUploads(_session, Path.Combine(_dir, "ios-uploads.json"), Spool, () => _free, _clock, log.Add);
        uploads.TellQueue();
        Assert.Equal("iOS has no transfers to go on with; 50 GB free on this iPhone.", log[^1]);
        for (var i = 0; i < 2; i++) Queue(uploads, $"{i}.jpg", claimedSize: 100L << 20);
        _free = 1536L << 20; // 512 MB more than stays free
        uploads.TellQueue();
        Assert.Equal("iOS has 2 transfers (200 MB) to go on with; 1.5 GB free on this iPhone, so only 712 MB may wait.", log[^1]);
        _free = null;
        uploads.TellQueue();
        Assert.Equal("iOS has 2 transfers (200 MB) to go on with.", log[^1]);
    }

    [Fact]
    public void AfterFailuresInARow_TheAppUploadsByItselfForAWhile()
    {
        var uploads = New();
        for (var i = 0; i < IosUploads.FailuresBeforePause; i++)
        {
            Queue(uploads, "a.jpg");
            uploads.Completed(IdOf("a.jpg"), 413, null);
            _session.Tasks.Clear();
        }
        Assert.Equal(0, uploads.Room().Files);
        Assert.Equal(0, New().Room().Files);
        _clock.Now += IosUploads.Pause;
        Assert.Equal(IosUploads.MaxFiles, uploads.Room().Files);
    }

    [Fact]
    public void StoppedPausedRemovedAndSignedOut_NothingStaysQueuedOrOnDisk()
    {
        var uploads = New();
        Queue(uploads, "a.jpg", folder: 1);
        Queue(uploads, "b.jpg", folder: 2);
        Queue(uploads, "c.jpg", folder: 3);
        var first = IdOf("a.jpg");
        uploads.Cancel(1); // a person pressed Stop
        uploads.Completed(first, null, "cancelled"); // iOS's answer to that: no failure
        uploads.Keep([1, 3]); // folder 2 was paused or removed
        Assert.Equal(["c.jpg"], _session.Tasks.Values.Select(t => t.Path));
        Assert.Single(OnDisk);

        uploads.Clear();
        Assert.Empty(_session.Tasks);
        Assert.False(Directory.Exists(Spool));
        Assert.Equal(0, New().Waiting);
    }

    [Fact]
    public async Task TheSweepAtStart_DeletesWhatNothingRefersTo_LostAndExpiredUploadsIncluded()
    {
        var before = New();
        Queue(before, "running.jpg");
        Queue(before, "lost.jpg");
        _session.Tasks.Remove(IdOf("lost.jpg")); // force-quit: iOS dropped it
        var orphan = Path.Combine(Spool, "half-written.plain");
        File.WriteAllText(orphan, "the app was ended while it wrote this");
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-1));
        _session.Tasks["unknown"] = _session.Tasks.Values.First();

        _clock.Now += TimeSpan.FromMinutes(1);
        var uploads = New();
        var writing = Path.Combine(Spool, "being-written.plain");
        File.WriteAllText(writing, "a run is at it");
        File.SetLastWriteTimeUtc(writing, _clock.Now.UtcDateTime.AddSeconds(5));
        await uploads.SweepAsync();

        Assert.Equal(["running.jpg"], uploads.Of(1).Select(u => u.Path));
        Assert.Contains("unknown", _session.Cancelled);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(writing));
        Assert.Equal(2, OnDisk.Length);

        _clock.Now += IosUploads.Expiry; // its permission is over
        uploads = New();
        await uploads.SweepAsync();
        Assert.Empty(uploads.Of(1));
        Assert.Empty(_session.Tasks);
        Assert.Empty(OnDisk);
    }

    [Fact]
    public void ADamagedList_StartsAfresh()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "ios-uploads.json"), "{ not json");
        Assert.Equal(0, New().Waiting);
    }
}
