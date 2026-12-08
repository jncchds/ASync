namespace ASync.App.Services;

/// <summary>A place the in-app folder picker offers: a volume's root, with the name people know it by.</summary>
public sealed record StorageVolumeInfo(string Label, string Path, bool Primary, bool Removable);

/// <summary>
/// Real paths on the phone's shared storage ("All files access", Android's MANAGE_EXTERNAL_STORAGE): whether the app
/// holds it, the system page that grants it, the volumes and what on them is out of reach. Null on desktops
/// (<see cref="IPlatformServices.Storage"/>), where folders are plain paths anyway. <see cref="Changed"/> fires when the
/// app comes back to the front (the person may have changed the permission in the system settings) and may fire on any thread.
/// </summary>
public interface IStorageAccess
{
    bool HasAllFilesAccess { get; }

    /// <summary>The system's All files access page for ASync (Android 11+), or the permission question (Android 8–10).</summary>
    void RequestAllFilesAccess();

    /// <summary>The mounted volumes, internal storage first.</summary>
    IReadOnlyList<StorageVolumeInfo> Volumes();

    /// <summary>A document tree's real path, null when it has none (or the location is not a document tree).</summary>
    string? RealPathOf(string location);

    /// <summary>Gives a document tree's persisted permission back (after its folder moved or left); other locations are ignored.</summary>
    void ReleaseTree(string location);

    /// <summary>Why a real path cannot be a folder here, for people; null when it can.</summary>
    string? Check(string path, IReadOnlyList<StorageVolumeInfo> volumes);

    /// <summary>Whether a path is out of reach of every app but its owner, and so never listed.</summary>
    bool IsUnreachable(string path, IReadOnlyList<StorageVolumeInfo> volumes);

    /// <summary>What the picker never offers, in words.</summary>
    string UnreachableNote { get; }

    /// <summary>Why the files of a folder location cannot be listed in the app (a document tree), or null when they can.</summary>
    string? UnlistedNote(string location);

    event Action? Changed;
}

/// <summary>Paths over a list of volumes: which volume a path is on, and how the picker names it.</summary>
public static class StorageVolumes
{
    /// <summary>A path without a trailing slash (but "/" stays), with repeated slashes collapsed.</summary>
    public static string Normalize(string path) => "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or inside it.</summary>
    public static bool IsUnder(string path, string root)
    {
        path = Normalize(path);
        root = Normalize(root);
        return root == "/" || path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// <summary>The volume a path is on (the longest matching root), or null.</summary>
    public static StorageVolumeInfo? VolumeOf(string path, IReadOnlyList<StorageVolumeInfo> volumes) =>
        volumes.Where(v => IsUnder(path, v.Path)).OrderByDescending(v => v.Path.Length).FirstOrDefault();

    /// <summary>A path relative to its volume's root ("" for the root itself), or null when it is on none.</summary>
    public static string? RelativeToVolume(string path, IReadOnlyList<StorageVolumeInfo> volumes)
    {
        if (VolumeOf(path, volumes) is not { } v) return null;
        var p = Normalize(path);
        return p.Length == v.Path.Length ? "" : p[(v.Path.Length + 1)..];
    }

    /// <summary>How the picker names a place: "Internal storage › DCIM › Camera".</summary>
    public static string Breadcrumb(string path, IReadOnlyList<StorageVolumeInfo> volumes)
    {
        if (VolumeOf(path, volumes) is not { } v) return path;
        var relative = RelativeToVolume(path, volumes)!;
        return relative.Length == 0 ? v.Label : v.Label + " › " + string.Join(" › ", relative.Split('/'));
    }
}
