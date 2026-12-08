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
