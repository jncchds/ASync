using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.App.Views;
using ASync.Contracts;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace ASync.App.Tests;

/// <summary>
/// What this device ignores in a folder (task 27): the ignore tree's ticks and patterns, entries ignored by other patterns locked,
/// presets in the New folder form (the home folder on computers, internal storage and SD cards on phones), the patterns going to the
/// agent with a new folder, a join and from the folder card; and the dialog in a phone-sized window.
/// </summary>
public sealed class IgnoreTests
{
    private static readonly Dictionary<string, LocalEntry[]> Tree = new()
    {
        ["/home/me"] = [new("Videos", true), new("Documents", true), new(".cache", true), new("notes.tmp", false), new("link", true, IsLink: true)],
        ["/home/me/Videos"] = [new("raw", true), new("clip.mp4", false)],
        ["/home/me/Videos/raw"] = [new("take1.mov", false)],
        ["/home/me/Documents"] = [],
    };

    private static IReadOnlyList<LocalEntry> Read(string path) =>
        Tree.TryGetValue(path.Replace('\\', '/'), out var e) ? e : throw new DirectoryNotFoundException(path);

    private static IgnoreViewModel Open(string[] device, Func<string[], Task<bool>>? apply = null, Action? close = null) =>
        new("What Home ignores", "/home/me", ["*.tmp"], device, apply ?? (_ => Task.FromResult(true)), close ?? (() => { }), Read);

    private static IgnoreNode Node(IEnumerable<IgnoreNode> nodes, string name) => nodes.Single(n => n.Name == name);

    [Fact]
    public void TheTree_ShowsWhatIsIgnored_AndWhy()
    {
        var vm = Open(["/.cache"]);
        Assert.Equal([".cache", "Documents", "Videos", "link", "notes.tmp"], vm.Nodes.Select(n => n.Name)); // folders first, links with files
        Assert.True(Node(vm.Nodes, "Documents").IsSynced);
        var cache = Node(vm.Nodes, ".cache");
        Assert.Equal((false, true, null), (cache.IsSynced, cache.CanToggle, cache.Note)); // its own pattern: can be ticked again
        var tmp = Node(vm.Nodes, "notes.tmp");
        Assert.Equal((false, false, "ignored on every device by *.tmp"), (tmp.IsSynced, tmp.CanToggle, tmp.Note));
        Assert.False(Node(vm.Nodes, "link").IsDirectory); // links are not followed
        Assert.Equal("1 pattern ignored on this device.", vm.Summary);
        Assert.Contains("*.tmp", vm.FolderExcludesText);
    }

    [Fact]
    public void Unticking_IgnoresAnEntry_AFolderReplacesThePatternsInsideIt_AndTickingSyncsItAgain()
    {
        var vm = Open([]);
        var videos = Node(vm.Nodes, "Videos");
        videos.IsExpanded = true; // read when opened
        var raw = Node(videos.Children, "raw");
        raw.IsSynced = false;
        Assert.Equal(["/Videos/raw"], vm.Excludes);

        videos.IsSynced = false;
        Assert.Equal(["/Videos"], vm.Excludes);
        raw = Node(videos.Children, "raw");
        Assert.Equal((false, false, "inside an ignored folder"), (raw.IsSynced, raw.CanToggle, raw.Note));

        videos.IsSynced = true;
        Assert.Empty(vm.Excludes);
        Assert.True(Node(videos.Children, "raw").IsSynced);
        Assert.True(Node(videos.Children, "clip.mp4").IsSynced);

        // A typed pattern locks what it matches; removing it frees them.
        vm.NewPattern = "*.mp4";
        vm.AddPatternCommand.Execute(null);
        var clip = Node(videos.Children, "clip.mp4");
        Assert.Equal((false, false, "ignored by *.mp4"), (clip.IsSynced, clip.CanToggle, clip.Note));
        vm.Patterns.Single().RemoveCommand.Execute(null);
        Assert.True(Node(videos.Children, "clip.mp4").IsSynced);
    }

    [Fact]
    public async Task Save_HandsOverThePatterns_AndCloses_OrStaysWhenItFailed()
    {
        string[]? saved = null;
        var closed = 0;
        var ok = false;
        var vm = Open(["/.cache"], e => { saved = e; return Task.FromResult(ok); }, () => closed++);
        Node(vm.Nodes, "Documents").IsSynced = false;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(["/.cache", "/Documents"], saved!);
        Assert.Equal(0, closed);
        Assert.Equal("Could not save.", vm.Error);
        ok = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void ADocumentTree_OrAnUnreadableFolder_LeavesThePatterns()
    {
        var tree = new IgnoreViewModel("t", "content://com.android.externalstorage.documents/tree/primary%3ADocs", [], ["*.tmp"],
            _ => Task.FromResult(true), () => { }, Read, unlisted: Android.PhoneStorage.TreeNote);
        Assert.Empty(tree.Nodes);
        Assert.Contains("real path", tree.TreeNote);
        Assert.Equal(["*.tmp"], tree.Excludes);

        var gone = new IgnoreViewModel("t", "/nowhere", [], [], _ => Task.FromResult(true), () => { }, Read);
        Assert.Empty(gone.Nodes);
        Assert.Contains("cannot be read", gone.TreeNote);
    }

    // ── Presets in the New folder form ────────────────────────────────────────

    [Fact]
    public async Task OnAComputer_APreset_FillsTheHomeFolderAndItsPatterns_WhichGoWithTheNewFolder()
    {
        await using var f = await new ShellFixture().StartAndWait(Statuses.Connected(Statuses.Folder()));
        await f.Shell.OpenAddFolderAsync(join: false);
        var page = f.Shell.Open<AddFolderViewModel>()!;
        Assert.True(page.ShowPresets);
        Assert.All(page.Presets, p => Assert.Contains(DevicePlatform.Linux, p.Resolved.Preset.Platforms)); // the fake is a Linux computer
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        page.SelectedPreset = page.Presets.Single(p => p.Resolved.Preset.Id == "linux-home");
        Assert.Equal(home, page.LocalPath);
        Assert.Equal(FolderPresets.All.Single(p => p.Id == "linux-home").Excludes, page.DeviceExcludes);
        Assert.Contains("patterns ignored on this computer", page.IgnoreSummary);
        Assert.Contains("caches", page.PresetDescription);

        page.Name = "Home";
        page.Choose(FolderKind.Files, SyncMode.Backup);
        await page.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(page.DeviceExcludes, f.Agent.LastCreate!.Excludes);
        Assert.Equal(home, f.Agent.LastCreate.LocalPath);
    }

    [Fact]
    public async Task OnAPhone_PresetsResolveToInternalStorageAndTheSdCard_AndWithoutAllFilesAccessTheExplanationComesFirst()
    {
        var f = new ShellFixture();
        await using var _ = f;
        f.Platform.Platform = DevicePlatform.Android;
        f.Platform.Phone = true;
        var storage = new FakeStorage(new StorageVolumeInfo("Internal storage", "/storage/emulated/0", true, false),
            new StorageVolumeInfo("SD card", "/storage/1234-ABCD", false, true)) { HasAllFilesAccess = false };
        f.Platform.StorageAccess = storage;
        await f.StartAndWait(Statuses.Connected(Statuses.Folder()));
        await f.Shell.OpenAddFolderAsync(join: true);
        var page = f.Shell.Open<AddFolderViewModel>()!;

        Assert.Equal(["/storage/emulated/0", "/storage/emulated/0", "/storage/1234-ABCD", "/storage/1234-ABCD/DCIM"],
            page.Presets.Select(p => p.Resolved.Path));
        page.SelectedPreset = page.Presets.Single(p => p.Resolved.Preset.Id == "android-sd");
        Assert.Equal("/storage/1234-ABCD", page.LocalPath);
        Assert.Contains("/Android", page.DeviceExcludes);
        Assert.NotNull(f.Shell.Open<LocalFolderViewModel>()); // All files access is explained first
        Assert.True(f.Shell.Open<LocalFolderViewModel>()!.IsExplaining);
    }

    [Fact]
    public async Task Joining_SendsThePatterns()
    {
        await using var f = await new ShellFixture().StartAndWait(Statuses.Connected(Statuses.Folder()));
        await f.Shell.OpenAddFolderAsync(join: true);
        var page = f.Shell.Open<AddFolderViewModel>()!;
        page.SelectedFolder = page.JoinableFolders.First();
        page.LocalPath = "/home/me/Shared";
        page.DeviceExcludes = ["*.iso"];
        await page.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(["*.iso"], f.Agent.LastJoinExcludes!);
    }

    // ── The folder card ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheCard_ShowsThePatterns_AndSavesThemThroughTheAgent()
    {
        var docs = Statuses.Folder() with { FolderExcludes = ["*.tmp"], DeviceExcludes = ["/Videos"] };
        var photos = Statuses.Folder(2, "Camera", "") with { Kind = FolderKind.Photos, DeviceExcludes = [] };
        var unplaced = Statuses.Folder(3, "Unplaced", ""); // no local path yet
        await using var f = await new ShellFixture().StartAndWait(Statuses.Connected(docs, photos, unplaced));
        var card = f.Shell.Dashboard.Folders.Single(x => x.Id == 1);
        Assert.True(card.CanIgnore);
        Assert.Equal("Ignored on this computer: /Videos", card.IgnoreText);
        Assert.False(f.Shell.Dashboard.Folders.Single(x => x.Id == 2).CanIgnore);
        Assert.False(f.Shell.Dashboard.Folders.Single(x => x.Id == 3).CanIgnore);

        card.EditIgnoredCommand.Execute(null);
        var dialog = f.Shell.Open<IgnoreViewModel>()!;
        Assert.Equal(["/Videos"], dialog.Excludes);
        Assert.True(dialog.HasFolderExcludes);
        dialog.NewPattern = "*.iso";
        dialog.AddPatternCommand.Execute(null);
        await dialog.SaveCommand.ExecuteAsync(null);
        Assert.Contains("set-excludes 1 2", f.Agent.Calls);
        Assert.Equal(["/Videos", "*.iso"], f.Agent.LastExcludes!);
        Assert.Null(f.Shell.Open<IgnoreViewModel>());
        Assert.Equal("ignored", f.Shell.Message);
    }

    [AvaloniaFact]
    public async Task TheDialog_FitsAPhone_AndTheBackGestureClosesIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "async-ignore-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(root, "Videos"));
        File.WriteAllText(Path.Combine(root, "a.txt"), "x");
        try
        {
            var f = new ShellFixture();
            await using var _ = f;
            f.Platform.Phone = true;
            f.Start(Statuses.Connected(Statuses.Folder(path: root) with { DeviceExcludes = [] }));
            var window = new Window { Width = 360, Height = 760, Content = new ShellView { DataContext = f.Shell } };
            window.Show();
            await Pump(() => f.Shell.Status is not null && Shows(window, "EditIgnored"));
            Named<Button>(window, "EditIgnored").Command!.Execute(null);
            await Pump(() => Shows(window, "IgnoreDialog") && Shows(window, "IgnoreTree"));
            Assert.True(Named<Border>(window, "IgnoreDialog").Bounds.Width <= 360);
            Assert.Equal(["Videos", "a.txt"], f.Shell.Open<IgnoreViewModel>()!.Nodes.Select(n => n.Name)); // the real file system
            Assert.True(f.Shell.GoBack());
            Assert.Null(f.Shell.Open<IgnoreViewModel>());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task Pump(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);

    private static bool Shows(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);
}
