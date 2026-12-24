using ASync.Client.Core.Collections;
using ASync.Client.Core.Media;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using ASync.Tests.Engine;

namespace ASync.Tests.Client;

/// <summary>
/// Photos, Contacts and Calendars folders in the open layout (design section 7): photos where the folder's path template puts
/// them, clashes with a suffix, sidecars under <c>.async/media</c>, a tree already there adopted without uploads, and restores
/// into the library and the contacts from the snapshots.
/// </summary>
public sealed class OpenMediaTests : IDisposable
{
    private readonly TempDir _storage = new();
    private readonly TempDir _state = new();
    private readonly FakeMediaLibrary _lib = new();
    private static readonly Guid Phone = Guid.CreateVersion7();
    private static readonly DateTime March = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        _storage.Dispose();
        _state.Dispose();
    }

    private static DeviceFolderDto Folder(FolderKind kind = FolderKind.Photos, string? template = null, FolderEncryption encryption = FolderEncryption.None) => new(
        9, kind.ToString(), SyncMode.Backup, encryption, kind, 60, [], new RetentionDto(), 30, 30, 1, true, "", null, false,
        Media: MediaSelectionDto.Everything, Collections: CollectionSelectionDto.Everything, Layout: FolderLayout.Open, PathTemplate: template);

    private async Task<OpenFolder> CreateAsync(bool encrypted = false)
    {
        var storage = new LocalBackend(_storage.Path);
        if (!encrypted) return await OpenFolder.CreateUnencryptedAsync(storage);
        var keys = RepositoryKeys.Generate();
        return await OpenFolder.CreateAsync(storage, true, keys, [KeyFile.ForServerKey(keys, new byte[32])]);
    }

    private Task<OpenBackupJob.Result> BackUpAsync(OpenFolder open, string? template = null) =>
        new OpenBackupJob(open, Folder(template: template), Phone, "Pixel", new MediaTree(_lib, null, "test-library"), _state.Path).RunAsync();

    private async Task<List<string>> LiveFilesAsync(OpenFolder open)
    {
        var files = new List<string>();
        await foreach (var e in open.Live.ListAsync("", recursive: true))
            if (!e.IsDirectory && OpenFolder.IsSnapshotted(e.Path)) files.Add(e.Path);
        return [.. files.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task Photos_GoWhereTheTemplateSays_WithSuffixesForClashes_AndSidecarsUnderAsyncMedia()
    {
        var camera = _lib.Album("Camera");
        var a = _lib.Add("IMG_0001.JPG", TestData.Random(5_000, 1), March, [camera], extras: [("live", "IMG_0001.MOV", TestData.Random(900, 9))]);
        var b = _lib.Add("IMG_0001.JPG", TestData.Random(6_000, 2), March.AddHours(1), [camera]); // another photo with the same name
        var clip = _lib.Add("VID_7.mp4", TestData.Random(7_000, 3), new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc), [camera], MediaKind.Video);
        var open = await CreateAsync();

        var run = await BackUpAsync(open, "Camera/{type}/{yyyy}/{name}");

        Assert.Empty(run.Sync.Errors);
        Assert.Equal(
        [
            ".async/media/Camera/Photos/2026/IMG_0001 (2).JPG.json", ".async/media/Camera/Photos/2026/IMG_0001.JPG.json",
            ".async/media/Camera/Videos/2025/VID_7.mp4.json",
            "Camera/Photos/2026/IMG_0001 (2).JPG", "Camera/Photos/2026/IMG_0001.JPG", "Camera/Photos/2026/IMG_0001.live.mov",
            "Camera/Videos/2025/VID_7.mp4",
        ], await LiveFilesAsync(open));
        var sidecar = MediaSidecar.Parse(await open.Live.ReadAllBytesAsync(".async/media/Camera/Photos/2026/IMG_0001.JPG.json"));
        Assert.Equal(a.Id, sidecar.Id);
        Assert.Equal(["IMG_0001.JPG", "IMG_0001.live.mov"], sidecar.Resources.Select(r => r.File));
        Assert.Equal(b.Id, MediaSidecar.Parse(await open.Live.ReadAllBytesAsync(".async/media/Camera/Photos/2026/IMG_0001 (2).JPG.json")).Id);
        Assert.Equal(clip.Id, MediaSidecar.Parse(await open.Live.ReadAllBytesAsync(".async/media/Camera/Videos/2025/VID_7.mp4.json")).Id);

        // A new template applies to new photos only: those stored keep their place.
        _lib.Add("IMG_0002.JPG", TestData.Random(5_500, 4), March, [camera]);
        await BackUpAsync(open, "{yyyy}/{MM}/{name}");
        var files = await LiveFilesAsync(open);
        Assert.Contains("2026/03/IMG_0002.JPG", files);
        Assert.Contains("Camera/Photos/2026/IMG_0001.JPG", files);
        Assert.DoesNotContain("2026/03/IMG_0001.JPG", files);
    }

    [Fact]
    public async Task ATreeAlreadyThere_IsAdopted_TheSamePhotoIsNotUploaded_AnotherFileThereGetsASuffix()
    {
        var camera = _lib.Album("Camera");
        var bytes = TestData.Random(8_000, 5);
        _lib.Add("IMG_1.jpg", bytes, March, [camera]);
        _lib.Add("IMG_2.jpg", TestData.Random(8_000, 6), March, [camera]);
        var open = await CreateAsync();
        // What Nextcloud's instant upload put there: the same IMG_1 (another time), and a different IMG_2 of the same size.
        await open.Live.WriteAsync("InstantUpload/2026/03/IMG_1.jpg", new MemoryStream(bytes), DateTimeOffset.UnixEpoch.AddDays(9));
        await open.Live.WriteAsync("InstantUpload/2026/03/IMG_2.jpg", new MemoryStream(TestData.Random(8_000, 7)), DateTimeOffset.UnixEpoch);

        var run = await BackUpAsync(open, "InstantUpload/{yyyy}/{MM}/{name}");

        Assert.Equal(1, run.Sync.Uploaded); // IMG_2 under its suffix only
        var files = await LiveFilesAsync(open);
        Assert.Contains("InstantUpload/2026/03/IMG_1.jpg", files);
        Assert.Contains("InstantUpload/2026/03/IMG_2 (2).jpg", files);
        Assert.Equal(TestData.Random(8_000, 7), await open.Live.ReadAllBytesAsync("InstantUpload/2026/03/IMG_2.jpg")); // not overwritten
    }

    /// <summary>The system's uploads in memory: takes up to a number of files; <see cref="Arrive"/> is the system sending them.</summary>
    private sealed class FakeHandOff(IStorageBackend live, int takes) : IUploadHandOff
    {
        private readonly Dictionary<string, (HandedUpload File, byte[] Bytes)> _files = [];
        public int Offers { get; private set; }
        public bool HasRoom => false;
        public List<string> Taken { get; } = [];
        public IReadOnlyCollection<HandedUpload> Current => [.. _files.Values.Select(f => f.File)];
        public bool ArriveAtOnce { get; init; }

        public async Task<IReadOnlyCollection<string>> OfferAsync(IReadOnlyList<OfferedUpload> files, Func<string, Stream> open, CancellationToken ct)
        {
            Offers++;
            var taken = new List<string>();
            foreach (var f in files.Take(takes - _files.Count))
            {
                using var buffer = new MemoryStream();
                await using (var s = open(f.Path)) await s.CopyToAsync(buffer, ct);
                _files[f.Path] = (new HandedUpload(f.Path, f.Size, f.Modified, Done: false), buffer.ToArray());
                taken.Add(f.Path);
                Taken.Add(f.Path);
            }
            if (ArriveAtOnce) await Arrive();
            return taken;
        }

        public async Task Arrive()
        {
            foreach (var (path, (file, bytes)) in _files.ToList())
            {
                await live.WriteAsync(path, new MemoryStream(bytes), DateTimeOffset.FromUnixTimeMilliseconds(file.Modified));
                _files[path] = (file with { Done = true }, []);
            }
        }

        public void Recorded(IReadOnlyCollection<string> paths)
        {
            foreach (var p in paths) _files.Remove(p);
        }
    }

    private OpenBackupJob Job(OpenFolder open, IUploadHandOff? handOff = null) =>
        new(open, Folder(), Phone, "iPhone", new MediaTree(_lib, null, "test-library"), _state.Path) { HandOff = handOff };

    [Fact]
    public async Task APhotoLibraryThatIsStillBeingRead_IsUploadedFromTheStart_AndNothingUnknownIsDeleted()
    {
        for (var i = 1; i <= 6; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), []);
        _lib.ScanPerSlice = 2;
        var open = await CreateAsync();

        // Stopped (iOS ended the time) while the second slice is uploaded: what the first found is on the storage.
        using var stop = new CancellationTokenSource();
        var progress = new RunProgress { Log = line => { if (line.StartsWith("Reading the photo library", StringComparison.Ordinal) && _lib.Scans >= 2) stop.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job(open).RunAsync(progress, stop.Token));
        Assert.Equal(["2026/03/IMG_1.JPG", "2026/03/IMG_2.JPG"], (await LiveFilesAsync(open)).Where(f => !f.StartsWith('.')));
        Assert.Contains("2 files", progress.Reached());
        Assert.All(_lib.Reads.Values, reads => Assert.Equal(1, reads));

        // A new start: the index is gone in this fake, so the first slices know less than the sync state does. Nothing is deleted for it.
        _lib.Scanned.Clear();
        var run = await Job(open).RunAsync();
        Assert.Equal((4, 0), (run.Sync.Uploaded, run.Sync.DeletedRemote));
        Assert.Empty(run.Sync.Errors);
        Assert.Equal(6, (await LiveFilesAsync(open)).Count(f => !f.StartsWith('.')));
        Assert.Equal(6, _lib.Reads.Count);
        Assert.All(_lib.Reads.Values, reads => Assert.Equal(2, reads)); // once to send it, once for the snapshot's hash: none was sent twice
    }

    [Fact]
    public async Task WithTheLibraryReadApart_ARunUploadsWhatIsKnown_AndMakesTheSnapshotOnceAllIs()
    {
        for (var i = 1; i <= 6; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), []);
        _lib.ScanPerSlice = 2;
        var open = await CreateAsync();
        OpenBackupJob Apart() => new(open, Folder(), Phone, "iPhone", new MediaTree(_lib, null, "test-library"), _state.Path) { LibraryReadElsewhere = true };

        // The run reads one small batch itself, uploads it and stops there: no snapshot, nothing deleted.
        var first = await Apart().RunAsync();
        Assert.Equal((2, 6), first.Backup.Reading);
        Assert.Equal("", first.Backup.Snapshot.Id);
        Assert.Equal((2, 0), (first.Sync.Uploaded, first.Sync.DeletedRemote));
        Assert.Empty(await open.History.ListSnapshotsAsync());
        Assert.Equal(1, _lib.Scans);

        // The indexer reads the rest apart from any run.
        var indexer = new PhotoIndexer(_lib);
        var reads = new List<bool>();
        indexer.Read += reads.Add;
        indexer.Ensure(CancellationToken.None);
        await indexer.Reading;
        Assert.True(indexer.Complete);
        Assert.Equal((6, 6), indexer.Counts);
        Assert.Equal([false, true], reads); // a slice that read more, then all of it

        var second = await Apart().RunAsync();
        Assert.Null(second.Backup.Reading);
        Assert.Equal(4, second.Sync.Uploaded);
        Assert.NotEqual("", second.Backup.Snapshot.Id);
        Assert.Equal(6, (await open.FilesAsync(second.Backup.Snapshot)).Keys.Count(k => !k.StartsWith('.')));
        Assert.All(_lib.Reads.Values, n => Assert.Equal(2, n)); // once to send it, once for the snapshot's hash

        // A library that has nothing new: a look runs nothing.
        reads.Clear();
        indexer.Ensure(CancellationToken.None);
        await indexer.Reading;
        Assert.Empty(reads);
    }

    /// <summary>Answers no read of the history's trees and snapshots until told to; counts the listings of the whole folder.</summary>
    private sealed class SlowHistory(IStorageBackend inner) : IStorageBackend
    {
        public TaskCompletionSource Answers { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Listings { get; private set; }
        public Task<StorageEntry?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public IAsyncEnumerable<StorageEntry> ListAsync(string directory, bool recursive = false, CancellationToken ct = default)
        {
            if (directory.Length == 0 && recursive) Listings++;
            return inner.ListAsync(directory, recursive, ct);
        }
        public async Task<Stream> OpenReadAsync(string path, long offset = 0, long? length = null, CancellationToken ct = default)
        {
            if (path.Contains("/history/snapshots/")) await Answers.Task.WaitAsync(ct);
            return await inner.OpenReadAsync(path, offset, length, ct);
        }
        public Task WriteAsync(string path, Stream content, DateTimeOffset? lastModified = null, CancellationToken ct = default) => inner.WriteAsync(path, content, lastModified, ct);
        public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
        public Task MoveAsync(string from, string to, CancellationToken ct = default) => inner.MoveAsync(from, to, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task NewPhotos_AreUploadedWhileTheHistoryIsStillBeingRead_AndADeletionWaitsForIt()
    {
        for (var i = 1; i <= 3; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), [], id: $"p{i}");
        var first = (await Job(await CreateAsync()).RunAsync()).Backup.Snapshot;
        _lib.Remove("p1");
        for (var i = 4; i <= 6; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), [], id: $"p{i}");

        var slow = new SlowHistory(new LocalBackend(_storage.Path));
        var open = await OpenFolder.OpenUnencryptedAsync(slow);
        var run = Job(open).RunAsync();
        bool There(int i) => File.Exists(Path.Combine(_storage.Path, "2026", "03", $"IMG_{i}.JPG"));
        for (var n = 0; n < 500 && !(There(4) && There(5) && There(6)); n++) await Task.Delay(20);
        Assert.True(There(4) && There(5) && There(6), "the new photos wait for the history");
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        Assert.True(There(1)); // the snapshot may need it: not deleted before that is known
        Assert.Equal(1, slow.Listings); // one for the places and the sync

        slow.Answers.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(result.Sync.Errors);
        Assert.Equal((3, 1), (result.Sync.Uploaded, result.Sync.DeletedRemote));
        Assert.False(There(1));
        Assert.Equal(3, (await open.FilesAsync(first)).Keys.Count(k => !k.StartsWith('.')));
        var node = (await open.FilesAsync(first))["2026/03/IMG_1.JPG"];
        await using var kept = await open.History.OpenFileAsync(node, "2026/03/IMG_1.JPG");
        using var bytes = new MemoryStream();
        await kept.CopyToAsync(bytes);
        Assert.Equal(TestData.Random(3_000, 1), bytes.ToArray()); // moved into the history
    }

    [Fact]
    public async Task TheNextRun_HandsOverWhatWasNext_BeforeItAsksTheStorageAnything_AndNothingTwice()
    {
        for (var i = 1; i <= 9; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), [], id: $"p{i}");
        _lib.ScanPerSlice = 9; // as on the iPhone: what was read once is known at the next start
        var open = await CreateAsync();
        // The system takes two, the run is stopped after it sent one itself: six are next.
        using var stop = new CancellationTokenSource();
        var system = new FakeHandOff(open.Live, takes: 2);
        var reads = 0;
        _lib.Reading = _ => { if (++reads == 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job(open, system).RunAsync(ct: stop.Token));
        _lib.Reading = null;
        Assert.Equal(["2026/03/IMG_1.JPG", "2026/03/IMG_2.JPG"], system.Taken);
        var sent = (await LiveFilesAsync(open)).Where(f => !f.StartsWith('.')).ToList();
        var next = NextUploads.Load(_state.Path).Files.Select(f => f.Path).ToList();
        Assert.Contains("2026/03/IMG_3.JPG", sent);
        Assert.DoesNotContain(next, sent.Contains);
        Assert.DoesNotContain(next, system.Taken.Contains);
        Assert.Equal(9, sent.Count + next.Count + 2);

        // One of them is deleted on the phone. The storage does not answer its listing: the others go to the system all the same.
        var gone = next[^1];
        _lib.Remove($"p{gone[^5]}");
        await system.Arrive();
        var hangs = new HangingListing(new LocalBackend(_storage.Path));
        var later = new FakeHandOff(open.Live, takes: 3);
        using var over = new CancellationTokenSource();
        var run = Job(await OpenFolder.OpenUnencryptedAsync(hangs), later).RunAsync(ct: over.Token);
        await hangs.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(next.Take(3), later.Taken);
        Assert.Equal(next.Skip(3).Where(p => p != gone), NextUploads.Load(_state.Path).Files.Select(f => f.Path));
        over.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // A run that gets through hands over the rest, and nothing is next any more.
        await later.Arrive();
        Assert.Equal(2, (await Job(open, later).RunAsync()).Sync.HandedOff);
        Assert.Empty(NextUploads.Load(_state.Path).Files);
        await later.Arrive();
        var last = await Job(open, later).RunAsync();
        Assert.Empty(last.Sync.Errors);
        Assert.Equal(8, (await LiveFilesAsync(open)).Count(f => !f.StartsWith('.')));
        Assert.Empty(NextUploads.Load(_state.Path).Files);
        Assert.Equal(later.Taken.Count, later.Taken.Distinct().Count());
    }

    [Fact]
    public async Task AFileThatTakesLongerThanTheRunMay_DoesNotHoldUpTheOthersEveryTime()
    {
        for (var i = 1; i <= 5; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), [], id: $"p{i}");
        _lib.ScanPerSlice = 5;
        var open = await CreateAsync();
        // The second file to be read never comes before iOS ends the time, in every run.
        var system = new FakeHandOff(open.Live, takes: 5);
        var reads = 0;
        string[] Next() => [.. NextUploads.Load(_state.Path).Files.Select(f => f.Path)];

        using var stop = new CancellationTokenSource();
        _lib.Reading = _ => { if (++reads == 2) stop.Cancel(); };
        var progress = new RunProgress();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job(open, system).RunAsync(progress, stop.Token));
        Assert.Equal(["2026/03/IMG_1.JPG"], system.Taken);
        Assert.Equal(["2026/03/IMG_3.JPG", "2026/03/IMG_4.JPG", "2026/03/IMG_5.JPG", "2026/03/IMG_2.JPG"], Next());
        Assert.Contains("1 handed to the system", progress.Reached());

        // The same while the list itself is handed over.
        reads = 0;
        using var again = new CancellationTokenSource();
        _lib.Reading = _ => { if (++reads == 2) again.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job(open, system).RunAsync(ct: again.Token));
        Assert.Equal(["2026/03/IMG_1.JPG", "2026/03/IMG_3.JPG"], system.Taken);
        Assert.Equal(["2026/03/IMG_5.JPG", "2026/03/IMG_2.JPG", "2026/03/IMG_4.JPG"], Next());
    }

    /// <summary>Never answers a listing of the whole folder.</summary>
    private sealed class HangingListing(IStorageBackend inner) : IStorageBackend
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StorageEntry?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public async IAsyncEnumerable<StorageEntry> ListAsync(string directory, bool recursive = false,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (directory.Length == 0 && recursive)
            {
                Asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            await foreach (var e in inner.ListAsync(directory, recursive, ct)) yield return e;
        }
        public Task<Stream> OpenReadAsync(string path, long offset = 0, long? length = null, CancellationToken ct = default) => inner.OpenReadAsync(path, offset, length, ct);
        public Task WriteAsync(string path, Stream content, DateTimeOffset? lastModified = null, CancellationToken ct = default) => inner.WriteAsync(path, content, lastModified, ct);
        public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
        public Task MoveAsync(string from, string to, CancellationToken ct = default) => inner.MoveAsync(from, to, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task ARunStoppedWhileTheHistoryIsBeingRead_KeepsWhatItUploaded_AndEnds()
    {
        _lib.Add("IMG_1.JPG", TestData.Random(3_000, 1), March, []);
        await Job(await CreateAsync()).RunAsync();
        _lib.Add("IMG_2.JPG", TestData.Random(3_000, 2), March.AddHours(1), []);
        var slow = new SlowHistory(new LocalBackend(_storage.Path));
        using var stop = new CancellationTokenSource();
        var run = Job(await OpenFolder.OpenUnencryptedAsync(slow)).RunAsync(ct: stop.Token);
        var second = Path.Combine(_storage.Path, "2026", "03", "IMG_2.JPG");
        for (var n = 0; n < 500 && !File.Exists(second); n++) await Task.Delay(20);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(File.Exists(second));

        slow.Answers.SetResult();
        var next = await Job(await OpenFolder.OpenUnencryptedAsync(slow)).RunAsync();
        Assert.Equal(0, next.Sync.Uploaded); // not sent again
        Assert.Equal(2, (await LiveFilesAsync(await OpenFolder.OpenUnencryptedAsync(slow))).Count(f => !f.StartsWith('.')));
    }

    [Fact]
    public async Task PhotosThatArriveDuringTheRun_AreInTheNextSnapshotWithTheirSidecars_NotInThisOneWithout()
    {
        for (var i = 1; i <= 3; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), []);
        var open = await CreateAsync();
        var system = new FakeHandOff(open.Live, takes: 2) { ArriveAtOnce = true };

        var first = await Job(open, system).RunAsync();
        Assert.Equal((1, 2), (first.Sync.Uploaded, first.Sync.HandedOff));
        Assert.Equal(4, (await LiveFilesAsync(open)).Count); // all three photos are there, one sidecar
        Assert.Equal([".async/media/2026/03/IMG_3.JPG.json", "2026/03/IMG_3.JPG"], (await open.FilesAsync(first.Backup.Snapshot)).Keys.Order(StringComparer.Ordinal));

        var second = await Job(open, system).RunAsync();
        Assert.Equal((2, 0), (second.Sync.Uploaded, second.Sync.HandedOff));
        Assert.Equal(6, (await open.FilesAsync(second.Backup.Snapshot)).Count);
    }

    [Fact]
    public async Task WhileEveryPhotoIsOnItsWay_NoEmptySnapshotIsMade()
    {
        _lib.Add("IMG_1.JPG", TestData.Random(3_000, 1), March, [], id: "p1");
        var open = await CreateAsync();
        var system = new FakeHandOff(open.Live, takes: 5);

        var first = await Job(open, system).RunAsync();
        Assert.Equal((true, ""), (first.Backup.Unchanged, first.Backup.Snapshot.Id));
        Assert.Null(await open.NewestSnapshotAsync());
        await system.Arrive();
        var second = await Job(open, system).RunAsync();
        Assert.Equal(2, (await open.FilesAsync(second.Backup.Snapshot)).Count);

        // Another photo instead of it: until that one is there, the newest snapshot stays the one with the first.
        _lib.Remove("p1");
        _lib.Add("IMG_2.JPG", TestData.Random(3_000, 2), March.AddDays(1), [], id: "p2");
        var third = await Job(open, system).RunAsync();
        Assert.Equal((true, second.Backup.Snapshot.Id), (third.Backup.Unchanged, third.Backup.Snapshot.Id));
        await system.Arrive();
        var last = await Job(open, system).RunAsync();
        Assert.Equal([".async/media/2026/03/IMG_2.JPG.json", "2026/03/IMG_2.JPG"], (await open.FilesAsync(last.Backup.Snapshot)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2, (await open.FilesAsync(second.Backup.Snapshot)).Count); // and the older one still has the first
    }

    [Fact]
    public async Task NewPhotos_AreLeftToTheSystem_TheRestIsUploadedByTheRun_AndTheNextRunRecordsWhatArrived()
    {
        for (var i = 1; i <= 4; i++) _lib.Add($"IMG_{i}.JPG", TestData.Random(3_000, i), March.AddHours(i), [], id: $"p{i}");
        var open = await CreateAsync();
        var system = new FakeHandOff(open.Live, takes: 3);

        var first = await Job(open, system).RunAsync();
        Assert.Equal((1, 3), (first.Sync.Uploaded, first.Sync.HandedOff));
        Assert.Equal(["2026/03/IMG_4.JPG"], (await LiveFilesAsync(open)).Where(f => !f.StartsWith('.')));

        // Not arrived yet: they are neither sent again nor taken for done.
        var again = await Job(open, system).RunAsync();
        Assert.Equal((0, 3), (again.Sync.Uploaded, again.Sync.HandedOff));

        // Arrived, and one was deleted on the phone meanwhile: it is deleted on the storage too, as if the run had uploaded it.
        await system.Arrive();
        _lib.Remove("p2");
        var last = await Job(open, system).RunAsync();
        Assert.Equal((3, 0, 1), (last.Sync.Uploaded, last.Sync.HandedOff, last.Sync.DeletedRemote));
        Assert.Empty(system.Current);
        Assert.Equal(["2026/03/IMG_1.JPG", "2026/03/IMG_3.JPG", "2026/03/IMG_4.JPG"], (await LiveFilesAsync(open)).Where(f => !f.StartsWith('.')));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASnapshot_RestoresIntoTheLibrary_AlbumChangesRewriteSidecars_AndOldSidecarsStayInTheHistory(bool encrypted)
    {
        var camera = _lib.Album("Camera");
        var trip = _lib.Album("Trip");
        var cat = _lib.Add("cat.jpg", TestData.Random(4_000, 8), March, [camera], favourite: true);
        var open = await CreateAsync(encrypted);
        var first = (await BackUpAsync(open)).Backup.Snapshot;

        _lib.Update(cat.Id, x => x with { AlbumIds = [camera, trip] });
        var second = await BackUpAsync(open);
        Assert.False(second.Backup.Unchanged);
        var now = MediaSidecar.Parse(await open.Live.ReadAllBytesAsync(".async/media/2026/03/cat.jpg.json"));
        Assert.Equal(["Camera", "Trip"], now.Albums.Select(x => x.Name));

        _lib.Clear();
        var result = await new MediaRestorer(open.History, _lib).RunAsync(first);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Restored);
        var (insert, restored) = Assert.Single(_lib.Inserted);
        Assert.Equal(TestData.Random(4_000, 8), restored);
        Assert.Equal(["Camera"], insert.Albums!.Select(x => x.Name)); // the first snapshot's sidecar, from the history
        Assert.True(insert.Favourite);
    }

    [Fact]
    public async Task APhotoThatLeavesTheLibrary_LeavesTheTree_WithItsSidecar()
    {
        var camera = _lib.Album("Camera");
        _lib.Add("keep.jpg", TestData.Random(3_000, 10), March, [camera]);
        var gone = _lib.Add("gone.jpg", TestData.Random(3_000, 11), March, [camera]);
        var open = await CreateAsync();
        await BackUpAsync(open);

        _lib.Remove(gone.Id);
        await BackUpAsync(open);

        Assert.Equal([".async/media/2026/03/keep.jpg.json", "2026/03/keep.jpg"], await LiveFilesAsync(open));
    }

    [Fact]
    public async Task Contacts_BackUpIntoTheOpenLayout_AndRestoreFromItsSnapshot()
    {
        var contacts = new FakeContactsSource();
        var google = contacts.Account("me@gmail.com");
        contacts.Add(google, FakeContactsSource.New("Bob Smith", "+1 555"));
        var open = await CreateAsync();
        var run = await new OpenBackupJob(open, Folder(FolderKind.Contacts), Phone, "Pixel",
            CollectionTree.Contacts(contacts, null, "test-contacts"), _state.Path).RunAsync();
        Assert.Empty(run.Sync.Errors);
        Assert.Contains(await LiveFilesAsync(open), f => f.EndsWith(".vcf", StringComparison.Ordinal));

        contacts.DeleteAccountContacts(google.Id);
        var result = await new CollectionRestorer(open.History).RestoreContactsAsync(run.Backup.Snapshot, contacts, null);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Restored);
    }
}
