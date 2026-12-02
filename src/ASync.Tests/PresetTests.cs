using ASync.Contracts;
using ASync.Engine.Backup;

namespace ASync.Tests;

/// <summary>Folder presets per platform and their roots (task 27), and the apps' pattern rules matching the engine's.</summary>
public class PresetTests
{
    [Fact]
    public void Presets_FollowTheDevicesSystem_AndAllWhenItIsNotKnown()
    {
        Assert.All(FolderPresets.For(DevicePlatform.Windows), p => Assert.Contains(DevicePlatform.Windows, p.Platforms));
        Assert.All(FolderPresets.For(DevicePlatform.Android), p => Assert.Contains(DevicePlatform.Android, p.Platforms));
        Assert.Contains(FolderPresets.For(DevicePlatform.MacOS), p => p.Id == "macos-home");
        Assert.Contains(FolderPresets.For(DevicePlatform.Linux), p => p.Id == "linux-home");
        Assert.Equal(FolderPresets.All.Count, FolderPresets.For(DevicePlatform.Unknown).Count);
        Assert.Equal(FolderPresets.All.Count, FolderPresets.For(DevicePlatform.Cli).Count);
        Assert.Empty(FolderPresets.For(DevicePlatform.IOS));
        // Every system has more than one, and ids are unique.
        foreach (var platform in new[] { DevicePlatform.Windows, DevicePlatform.MacOS, DevicePlatform.Linux, DevicePlatform.Android })
            Assert.True(FolderPresets.For(platform).Count >= 2, platform.ToString());
        Assert.Equal(FolderPresets.All.Count, FolderPresets.All.Select(p => p.Id).Distinct().Count());
        // The server's limits hold for every preset.
        Assert.All(FolderPresets.All, p => Assert.InRange(p.Excludes.Length, 1, ExcludeRules.MaxPatterns));
    }

    [Fact]
    public void AndroidPresets_LeaveOutTheAndroidFolder_ButTheMediaOneKeepsAndroidMedia()
    {
        var without = FolderPresets.All.Single(p => p.Id == "android-internal");
        var rules = new ExcludeRules(without.Excludes);
        Assert.True(rules.Matches("Android"));
        Assert.True(rules.Matches("DCIM/.thumbnails"));
        Assert.False(rules.Matches("DCIM/Camera/IMG_1.jpg"));

        var media = new ExcludeRules(FolderPresets.All.Single(p => p.Id == "android-internal-media").Excludes);
        Assert.False(media.Matches("Android"));
        Assert.False(media.Matches("Android/media/com.whatsapp/WhatsApp/Media/x.jpg"));
        Assert.True(media.Matches("Android/data"));
    }

    [Fact]
    public void DesktopPresets_KeepPersonalFiles_AndLeaveOutCachesAndLockedFiles()
    {
        var windows = new ExcludeRules(FolderPresets.All.Single(p => p.Id == "windows-user").Excludes);
        Assert.True(windows.Matches("AppData/Local"));
        Assert.True(windows.Matches("NTUSER.DAT"));
        Assert.True(windows.Matches("ntuser.dat.LOG1"));
        Assert.True(windows.Matches("OneDrive - Contoso"));
        Assert.False(windows.Matches("AppData/Roaming/Code/User/settings.json"));
        Assert.False(windows.Matches("Documents/report.docx"));
        Assert.True(windows.Matches("Documents/~$report.docx"));

        var files = new ExcludeRules(FolderPresets.All.Single(p => p.Id == "linux-files").Excludes);
        Assert.True(files.Matches(".config"));
        Assert.False(files.Matches("Documents/.notes")); // only dot-entries at the top
        Assert.False(files.Matches("Pictures/holiday.jpg"));

        var home = new ExcludeRules(FolderPresets.All.Single(p => p.Id == "linux-home").Excludes);
        Assert.True(home.Matches(".cache"));
        Assert.True(home.Matches(".config/Slack/Cache"));
        Assert.False(home.Matches(".config/Slack/settings.json"));
        Assert.False(home.Matches(".bashrc"));

        var mac = new ExcludeRules(FolderPresets.All.Single(p => p.Id == "macos-home").Excludes);
        Assert.True(mac.Matches("Library/Caches"));
        Assert.True(mac.Matches("Library/Containers/com.apple.mail/Data/Library/Caches"));
        Assert.False(mac.Matches("Library/Preferences/com.apple.finder.plist"));
    }

    [Fact]
    public void Resolve_FindsHome_InternalStorage_AndEachSdCard()
    {
        List<BrowsePlace> desktop = [new("Home", @"C:\Users\me", BrowsePlaceKind.Home), new("Documents", @"C:\Users\me\Documents", BrowsePlaceKind.Documents)];
        var user = FolderPresets.All.Single(p => p.Id == "windows-user");
        Assert.Equal([@"C:\Users\me"], FolderPresets.Resolve(user, desktop, "\\").Select(r => r.Path));

        List<BrowsePlace> phone =
        [
            new("Internal storage", "/storage/emulated/0", BrowsePlaceKind.Storage),
            new("SanDisk", "/storage/1234-ABCD", BrowsePlaceKind.Storage, Removable: true),
            new("USB drive", "/storage/9999-0000", BrowsePlaceKind.Storage), // an older device: no Removable flag
            new("DCIM", "/storage/emulated/0/DCIM", BrowsePlaceKind.Pictures),
        ];
        Assert.Equal(["/storage/emulated/0"], FolderPresets.Resolve(FolderPresets.All.Single(p => p.Id == "android-internal"), phone).Select(r => r.Path));
        Assert.Equal(["/storage/1234-ABCD/DCIM", "/storage/9999-0000/DCIM"],
            FolderPresets.Resolve(FolderPresets.All.Single(p => p.Id == "android-sd-dcim"), phone).Select(r => r.Path));
        // No SD card, no home on a phone: nothing to offer.
        Assert.Empty(FolderPresets.Resolve(FolderPresets.All.Single(p => p.Id == "android-sd"), phone.Take(1)));
        Assert.Empty(FolderPresets.Resolve(user, phone));
    }

    [Theory]
    [InlineData("*.tmp", "a/b/c.tmp")]
    [InlineData("*.tmp", "c.TMP")]
    [InlineData("node_modules", "web/node_modules")]
    [InlineData("/Android", "Android")]
    [InlineData("/Android", "x/Android")]
    [InlineData("/Library/Containers/*/Data/Library/Caches", "Library/Containers/com.x/Data/Library/Caches")]
    [InlineData("/Library/Containers/*/Data/Library/Caches", "Library/Containers/a/b/Data/Library/Caches")]
    [InlineData("**/cache", "a/b/cache")]
    [InlineData("**/cache", "cache")]
    [InlineData("docs/**", "docs/a/b")]
    [InlineData("/a?c", "abc")]
    [InlineData("/a?c", "a/c")]
    [InlineData("a.b", "aXb")]
    [InlineData("# comment", "# comment")]
    public void ExcludeRules_MatchExactlyLikeTheEngine(string pattern, string path) =>
        Assert.Equal(new Glob([pattern]).Matches(path), new ExcludeRules([pattern]).Matches(path));

    [Fact]
    public void ForPath_IgnoresExactlyThatEntry()
    {
        Assert.Equal("/Videos/raw", ExcludeRules.ForPath("Videos/raw"));
        Assert.Equal("/odd?name", ExcludeRules.ForPath("odd*name"));
        var rules = new ExcludeRules([ExcludeRules.ForPath("Videos/raw")]);
        Assert.True(rules.Matches("Videos/raw"));
        Assert.False(rules.Matches("Other/Videos/raw"));
        Assert.Equal(["a", "b"], ExcludeRules.Combine(["a"], ["b", "a"]));
        Assert.Equal(["a"], ExcludeRules.Clean([" a ", "", "a"]));
    }
}
