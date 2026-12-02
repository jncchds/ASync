using System.Text;
using System.Text.RegularExpressions;

namespace ASync.Contracts;

// ── Folder presets and ignore rules of one device (task 27) ───────────────────
//
// A preset fills where a folder lives on a device (a starting point plus a subfolder: the person's home, a phone's internal
// storage or SD card) and what that device ignores there (its own exclude patterns, kept with its membership: see
// FolderDevice.Excludes). Presets are offered for the device's platform; for a device whose system is not known (Unknown,
// the CLI agent, which may run anywhere) all of them are. The web UI gets them from GET /api/folder-presets, the apps from
// here.

/// <summary>Where a preset's folder starts on the device: resolved from the device's browse starting points.</summary>
public enum PresetRoot
{
    /// <summary>The account's home folder (<c>C:\Users\me</c>, <c>/home/me</c>, <c>/Users/me</c>).</summary>
    Home,
    /// <summary>A phone's internal shared storage (<c>/storage/emulated/0</c>).</summary>
    InternalStorage,
    /// <summary>A phone's SD card or USB drive (<c>/storage/1234-ABCD</c>); one choice per card.</summary>
    RemovableStorage,
}

/// <summary>
/// A ready-made device folder. <paramref name="Platforms"/>: the systems it is meant for. <paramref name="SubPath"/>: below the root,
/// "/"-separated ("" = the root itself). <paramref name="Excludes"/>: the device's ignore patterns (see <see cref="ExcludeRules"/>).
/// </summary>
public sealed record FolderPresetDto(string Id, string Name, string Description, DevicePlatform[] Platforms, PresetRoot Root, string SubPath,
    string[] Excludes);

/// <summary>A preset resolved on one device: the path it fills in, and on which starting point (an SD card's label).</summary>
public sealed record ResolvedPreset(FolderPresetDto Preset, string Path, string Label);

public static class FolderPresets
{
    // Small, regenerable or locked things every computer preset leaves out.
    private static readonly string[] DesktopJunk =
    [
        "node_modules", "__pycache__", ".DS_Store", "Thumbs.db", "desktop.ini", "~$*", "*.tmp", "*.swp",
    ];

    // Package and build caches in a home folder (any system): downloaded again when needed.
    private static readonly string[] DevCaches =
    [
        "/.cache", "/.npm", "/.nuget/packages", "/.gradle/caches", "/.m2/repository", "/.cargo/registry", "/.rustup/toolchains",
        "/go/pkg/mod", "/.pub-cache", "/.android/avd", "/.vscode/extensions", "/.local/share/containers",
    ];

    private static readonly string[] WindowsSystem =
    [
        // Locked registry hives and their logs, and the old junctions (Application Data…) that deny listing.
        "/NTUSER*", "/Application Data", "/Cookies", "/Local Settings", "/My Documents", "/NetHood", "/PrintHood",
        "/Recent", "/SendTo", "/Start Menu", "/Templates",
        // Cloud drives: already stored elsewhere, and files-on-demand would be downloaded by reading them.
        "/OneDrive*", "/iCloudDrive", "/Dropbox", "/Google Drive",
        "/MicrosoftEdgeBackups", "/IntelGraphicsProfiles",
    ];

    private static readonly string[] AndroidJunk = [".thumbnails", ".trashed-*", ".pending-*", "/LOST.DIR", "/.Trash*"];

    public static readonly IReadOnlyList<FolderPresetDto> All =
    [
        new("windows-user", "Windows: user folder",
            "Your user folder with your files and roaming app settings (AppData\\Roaming). Leaves out AppData\\Local (caches, " +
            "reinstallable apps), the locked registry files, cloud drives (OneDrive, iCloud, Dropbox) and package caches.",
            [DevicePlatform.Windows], PresetRoot.Home, "",
            [.. WindowsSystem, "/AppData/Local", "/AppData/LocalLow", "/AppData/Roaming/Microsoft/Windows/Recent", .. DevCaches, .. DesktopJunk]),
        new("windows-files", "Windows: personal files only",
            "Documents, Desktop, Pictures, Music, Videos, Downloads and your other folders: no app settings (all of AppData), " +
            "no dot-folders, no cloud drives.",
            [DevicePlatform.Windows], PresetRoot.Home, "",
            [.. WindowsSystem, "/AppData", "/.*", .. DesktopJunk]),

        new("macos-home", "macOS: home folder",
            "Your home folder with your files and app settings (Library). Leaves out caches, logs, the Trash, iCloud Drive and " +
            "cloud storage (already stored elsewhere), Xcode's build data and simulators, and package caches.",
            [DevicePlatform.MacOS], PresetRoot.Home, "",
            [
                "/Library/Caches", "/Library/Logs", "/Library/Containers/*/Data/Library/Caches", "/Library/Group Containers/*/Library/Caches",
                "/Library/Mobile Documents", "/Library/CloudStorage", "/Library/Metadata/CoreSpotlight",
                "/Library/Developer/Xcode/DerivedData", "/Library/Developer/CoreSimulator", "/Library/Developer/Xcode/iOS DeviceSupport",
                "/.Trash", .. DevCaches, .. DesktopJunk,
            ]),
        new("macos-files", "macOS: personal files only",
            "Documents, Desktop, Pictures, Music, Movies, Downloads and your other folders: no app settings (Library), no dot-folders, " +
            "no Applications.",
            [DevicePlatform.MacOS], PresetRoot.Home, "",
            ["/Library", "/Applications", "/.*", .. DesktopJunk]),

        new("linux-home", "Linux: home folder",
            "Your home folder with your files and settings (dot-files, ~/.config, ~/.local). Leaves out caches, the Trash, " +
            "thumbnails, Flatpak and Steam installs, search indexes and package caches.",
            [DevicePlatform.Linux], PresetRoot.Home, "",
            [
                "/.local/share/Trash", "/.thumbnails", "/.local/share/flatpak", "/.var/app/*/cache", "/.steam", "/.local/share/Steam",
                "/.local/share/baloo", "/.local/share/tracker", "/.local/share/tracker3", "/.config/*/Cache", "/.config/*/GPUCache",
                "/.config/*/Code Cache", "/.config/*/CachedData", "/.mozilla/firefox/*/storage/temporary", "/snap/*/*/.cache",
                "/.xsession-errors*", "/.gvfs", "/.dbus", .. DevCaches, .. DesktopJunk,
            ]),
        new("linux-files", "Linux: personal files only",
            "Documents, Desktop, Pictures, Music, Videos, Downloads and your other folders: no settings (no dot-files or " +
            "dot-folders) and no snap data.",
            [DevicePlatform.Linux], PresetRoot.Home, "",
            ["/.*", "/snap", .. DesktopJunk]),

        new("android-internal", "Android: internal storage without the Android folder",
            "Everything on internal storage (photos, downloads, documents, messengers' folders) except the Android folder " +
            "(apps' own data and media). Needs All files access.",
            [DevicePlatform.Android], PresetRoot.InternalStorage, "",
            ["/Android", .. AndroidJunk]),
        new("android-internal-media", "Android: internal storage with Android/media",
            "Everything on internal storage that ASync can read, including Android/media (where WhatsApp and other apps keep " +
            "received photos and voice notes). Android/data and Android/obb stay out: no app can read them. Needs All files access.",
            [DevicePlatform.Android], PresetRoot.InternalStorage, "",
            ["/Android/data", "/Android/obb", .. AndroidJunk]),
        new("android-sd", "Android: SD card without the Android folder",
            "Everything on the SD card or USB drive except its Android folder (apps' own data). Needs All files access.",
            [DevicePlatform.Android], PresetRoot.RemovableStorage, "",
            ["/Android", .. AndroidJunk]),
        new("android-sd-dcim", "Android: SD card camera photos",
            "Only the camera's folder on the SD card (DCIM). Needs All files access.",
            [DevicePlatform.Android], PresetRoot.RemovableStorage, "DCIM",
            [.. AndroidJunk]),
    ];

    /// <summary>
    /// The presets for a device's platform: its own, or all of them when the system is not known (Unknown, the CLI agent).
    /// None for iOS: apps there only reach their own documents.
    /// </summary>
    public static IReadOnlyList<FolderPresetDto> For(DevicePlatform platform) => platform switch
    {
        DevicePlatform.Unknown or DevicePlatform.Cli => All,
        DevicePlatform.IOS => [],
        _ => [.. All.Where(p => p.Platforms.Contains(platform))],
    };

    /// <summary>Whether a starting point is a phone's removable volume (older devices do not say: any volume not under /storage/emulated).</summary>
    public static bool IsRemovable(BrowsePlace place) =>
        place.Kind == BrowsePlaceKind.Storage && (place.Removable || !place.Path.StartsWith("/storage/emulated", StringComparison.Ordinal));

    /// <summary>
    /// Where a preset's folder is on a device with these starting points: none when the device has no such root (no SD card),
    /// one per SD card for <see cref="PresetRoot.RemovableStorage"/>.
    /// </summary>
    public static List<ResolvedPreset> Resolve(FolderPresetDto preset, IEnumerable<BrowsePlace> places, string separator = "/")
    {
        var roots = preset.Root switch
        {
            PresetRoot.Home => places.Where(p => p.Kind == BrowsePlaceKind.Home).Take(1),
            PresetRoot.InternalStorage => places.Where(p => p.Kind == BrowsePlaceKind.Storage && !IsRemovable(p)).Take(1),
            _ => places.Where(IsRemovable),
        };
        return [.. roots.Select(r => new ResolvedPreset(preset, Join(r.Path, preset.SubPath, separator), r.Label))];
    }

    /// <summary>A root path with a "/"-separated subfolder below it, in the device's own separator.</summary>
    public static string Join(string root, string subPath, string separator = "/")
    {
        var parts = subPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return root;
        return root.TrimEnd('/', '\\') + separator + string.Join(separator, parts);
    }
}

/// <summary>
/// Exclude patterns as devices apply them (the same rules as the engine's <c>Glob</c>): matched against "/"-separated paths relative to
/// the folder root, ignoring case. No slash: that name at any depth (<c>*.tmp</c>, <c>node_modules</c>); with a slash: from the folder
/// root (<c>/Android</c>, <c>build/out</c>); <c>*</c> and <c>?</c> stay within one segment, <c>**</c> spans segments; lines starting
/// with # are comments. A directory that matches is skipped with everything inside it. Used by the apps' ignore tree, and to write
/// the pattern for one entry.
/// </summary>
public sealed class ExcludeRules
{
    /// <summary>At most this many patterns per folder, and per device.</summary>
    public const int MaxPatterns = 200;

    private readonly List<(string Pattern, Regex Regex)> _patterns;

    public ExcludeRules(IEnumerable<string> patterns) =>
        _patterns = [.. patterns.Select(p => p.Trim()).Where(p => p.Length > 0 && !p.StartsWith('#')).Select(p => (p, Compile(p)))];

    public bool Matches(string relativePath) => MatchedBy(relativePath) is not null;

    /// <summary>The first pattern that matches the path, or null.</summary>
    public string? MatchedBy(string relativePath) => _patterns.FirstOrDefault(p => p.Regex.IsMatch(relativePath)).Pattern;

    /// <summary>
    /// The pattern that ignores exactly one entry, from the folder root: "/" + its relative path. Wildcards in names (allowed on
    /// Unix) become "?", which matches them too.
    /// </summary>
    public static string ForPath(string relativePath) =>
        "/" + string.Join('/', relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)).Replace('*', '?');

    /// <summary>The patterns cleaned as the server keeps them: trimmed, no empty lines, no duplicates, in order.</summary>
    public static string[] Clean(IEnumerable<string>? patterns) =>
        [.. (patterns ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Distinct()];

    /// <summary>The patterns a device applies to one folder: the folder's, then its own.</summary>
    public static string[] Combine(IEnumerable<string> folder, IEnumerable<string>? device) => [.. folder.Concat(device ?? []).Distinct()];

    private static Regex Compile(string pattern)
    {
        var anchored = pattern.Contains('/');
        pattern = pattern.Trim('/');
        var sb = new StringBuilder(anchored ? "^" : "(^|/)");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                sb.Append(".*");
                i++;
                if (i + 1 < pattern.Length && pattern[i + 1] == '/') i++;
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
