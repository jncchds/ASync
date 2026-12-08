using System.Security.Cryptography;
using ASync.Engine;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Client.Core.Media;

public sealed record MediaRestoreProgress(int Done, int Total, int Restored, int Skipped, string? Current);

public sealed record MediaRestoreResult(int Restored, int Skipped, int Total, List<string> Errors)
{
    public string Message => $"{Restored} restored, {Skipped} already in the library" + (Errors.Count > 0 ? $", {Errors.Count} failed: {Errors[0]}" : "");
}

/// <summary>
/// Puts a Photos snapshot back into the device's library (<see cref="IMediaLibrary.InsertAsync"/>: Android inserts each into MediaStore
/// at the relative path it came from). Assets that are already there are skipped: the same id with the same size, or an asset of the
/// same size in the same place (relative path, where the library has one) whose bytes hash the same (a photo restored before, or one
/// that got a new id). A copy in another album does not count, or the album would stay without its photo. Only originals go
/// back, with the further resources the library takes (<see cref="IMediaLibrary.RestoredRoles"/>: iOS pairs a Live Photo's "live"
/// video again); the others (edits, RAW on Android) stay in the snapshot and come out with <c>async-cli restore</c>. An asset found
/// already there is put back into the sidecar's albums (<see cref="IMediaLibrary.AddToAlbumsAsync"/>, iOS).
/// </summary>
public sealed class MediaRestorer(Repo repository, IMediaLibrary library)
{
    private sealed record Found(string Path, MediaSidecar Sidecar, string Directory);

    public async Task<MediaRestoreResult> RunAsync(Snapshot snapshot, IProgress<MediaRestoreProgress>? progress = null, CancellationToken ct = default)
    {
        await using var repoLock = await repository.LockAsync(exclusive: false, "restore into the photo library", ct);
        await repository.LoadIndexAsync(ct);

        // Every file of the snapshot by path. Sidecars: beside their assets (repository layout), or under .async/media (open layout).
        var files = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        async Task WalkAsync(BlobId treeId, string path)
        {
            foreach (var node in (await repository.LoadTreeAsync(treeId, ct)).Nodes)
            {
                ct.ThrowIfCancellationRequested();
                var full = path.Length == 0 ? node.Name : $"{path}/{node.Name}";
                if (node is { Type: NodeType.Directory, Subtree: { } sub }) await WalkAsync(sub, full);
                else if (node.Type == NodeType.File) files[full] = node;
            }
        }
        await WalkAsync(snapshot.Tree, "");

        var open = snapshot.Source == OpenFolder.SnapshotSource;
        var media = OpenFolder.MediaPath + "/";
        var found = new List<Found>();
        var errors = new List<string>();
        foreach (var (path, node) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!path.EndsWith(".json", StringComparison.Ordinal)) continue;
            string directory;
            if (!open) directory = Parent(path);
            else if (path.StartsWith(media, StringComparison.Ordinal)) directory = Parent(path[media.Length..^5]);
            else continue;
            try { found.Add(new Found(path, MediaSidecar.Parse(await ReadAllAsync(node, path, ct)), directory)); }
            catch (Exception e) when (e is InvalidDataException or IOException) { errors.Add($"{path}: {e.Message}"); }
        }

        var existing = library.Assets();
        var byId = existing.GroupBy(a => a.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var bySize = existing.ToLookup(a => a.OriginalResource.Size);
        int restored = 0, skipped = 0, done = 0;
        foreach (var item in found)
        {
            ct.ThrowIfCancellationRequested();
            var name = item.Sidecar.FileName;
            progress?.Report(new MediaRestoreProgress(done, found.Count, restored, skipped, name));
            try
            {
                var file = item.Sidecar.Resources.FirstOrDefault(r => r.Role == MediaResource.Original).File;
                if (file is null || Resource(files, item, file) is not { } original) throw new InvalidDataException("its original is missing from the snapshot");
                if (await AlreadyThereAsync(item.Sidecar, original, byId, bySize, ct) is { } there)
                {
                    skipped++;
                    if (item.Sidecar.Albums.Count > 0) await library.AddToAlbumsAsync(there, item.Sidecar.Albums, ct);
                }
                else
                {
                    await using var content = await repository.OpenFileAsync(original.Node, original.Path, ct);
                    await library.InsertAsync(new MediaInsert(item.Sidecar.Kind, name, item.Sidecar.Mime, item.Sidecar.Modified, item.Sidecar.Taken,
                        item.Sidecar.RelativePath, item.Sidecar.Albums.FirstOrDefault()?.Name, item.Sidecar.Favourite,
                        item.Sidecar.Albums, item.Sidecar.Latitude, item.Sidecar.Longitude, Extras(files, item)), content, ct);
                    restored++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException
                                         or InvalidOperationException or NotSupportedException)
            {
                if (errors.Count < 100) errors.Add($"{item.Directory}/{name}: {e.Message}");
            }
            done++;
        }
        progress?.Report(new MediaRestoreProgress(done, found.Count, restored, skipped, null));
        return new MediaRestoreResult(restored, skipped, found.Count, errors);
    }

    private sealed record Stored(string Path, TreeNode Node);

    /// <summary>A file the sidecar names, in the asset's directory of the snapshot.</summary>
    private static Stored? Resource(Dictionary<string, TreeNode> files, Found item, string file)
    {
        var path = item.Directory.Length == 0 ? file : $"{item.Directory}/{file}";
        return files.TryGetValue(path, out var node) ? new Stored(path, node) : null;
    }

    private static string Parent(string path) => path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    /// <summary>The resources beside the original that the library takes back (iOS: a Live Photo's video).</summary>
    private List<MediaInsertResource>? Extras(Dictionary<string, TreeNode> files, Found item)
    {
        var roles = library.RestoredRoles;
        if (roles.Count == 0) return null;
        var extras = new List<MediaInsertResource>();
        foreach (var (role, file, _, mime) in item.Sidecar.Resources)
        {
            if (role == MediaResource.Original || !roles.Contains(role) || Resource(files, item, file) is not { } stored) continue;
            extras.Add(new MediaInsertResource(role, ExtraName(item.Sidecar.FileName, file), mime, stored.Node.Size,
                () => repository.OpenFileAsync(stored.Node, stored.Path)));
        }
        return extras;
    }

    /// <summary>A further resource's name as the library knew it: the original's stem with the resource's extension (IMG_1.HEIC → IMG_1.mov).</summary>
    private static string ExtraName(string originalName, string storedName)
    {
        var ext = Path.GetExtension(storedName);
        return (Path.GetFileNameWithoutExtension(originalName) is { Length: > 0 } stem ? stem : "asset") + ext;
    }

    private async Task<MediaAsset?> AlreadyThereAsync(MediaSidecar sidecar, Stored original, Dictionary<string, MediaAsset> byId,
        ILookup<long, MediaAsset> bySize, CancellationToken ct)
    {
        var size = original.Node.Size;
        if (byId.TryGetValue(sidecar.Id, out var same) && same.OriginalResource.Size == size) return same;
        // In the place the asset would go back to: a copy elsewhere (another album) leaves this one without it.
        var candidates = bySize[size]
            .Where(c => sidecar.RelativePath is not { Length: > 0 } wanted || c.RelativePath is not { Length: > 0 } here
                        || string.Equals(Trim(wanted), Trim(here), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;
        byte[] wanted;
        await using (var content = await repository.OpenFileAsync(original.Node, original.Path, ct)) wanted = await SHA256.HashDataAsync(content, ct);
        foreach (var candidate in candidates)
        {
            try
            {
                await using var stream = library.OpenRead(candidate, candidate.OriginalResource);
                if ((await SHA256.HashDataAsync(stream, ct)).AsSpan().SequenceEqual(wanted)) return candidate;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string Trim(string relativePath) => relativePath.Trim('/');

    private async Task<byte[]> ReadAllAsync(TreeNode node, string path, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await using (var stream = await repository.OpenFileAsync(node, path, ct)) await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
