using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASync.Contracts;
using ASync.Engine.Open;
using ASync.Engine.Plain;
using ASync.Engine.Repository;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Media;

/// <summary>
/// An open-layout Photos folder on one device (<c>docs/design/open-layout.md</c>, section 7): where each asset goes in the live
/// tree (the folder's path template, with <c>IMG_0001 (2).jpg</c> when the path is taken by another file) and its sidecar under
/// <c>.async/media</c>. The path an asset got is kept in the device's state, so it never moves.
/// </summary>
public sealed class OpenMedia
{
    private const string StateFile = "media.json";
    private readonly string _file;
    private readonly Dictionary<string, Placed> _assets;

    /// <summary>Where an asset went, and the SHA-256 of the sidecar written for it (null: none yet).</summary>
    public sealed record Placed(string Path, string? Sidecar = null);

    private OpenMedia(string file, Dictionary<string, Placed> assets) => (_file, _assets) = (file, assets);

    public IReadOnlyDictionary<string, Placed> Assets => _assets;

    public static OpenMedia Load(string stateDirectory)
    {
        var file = Path.Combine(stateDirectory, StateFile);
        Dictionary<string, Placed>? assets = null;
        try { assets = JsonSerializer.Deserialize(File.ReadAllBytes(file), OpenMediaJson.Default.DictionaryStringPlaced); }
        catch (Exception e) when (e is IOException or JsonException) { }
        return new OpenMedia(file, assets ?? new Dictionary<string, Placed>(StringComparer.Ordinal));
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_assets, OpenMediaJson.Default.DictionaryStringPlaced));
        File.Move(temp, _file, overwrite: true);
    }

    /// <summary>
    /// Gives every selected asset without one a path, and sets the tree's <see cref="MediaTree.Placement"/>. A path is taken when
    /// another asset of this device has it, or the storage has a different file there (another phone, or a file put there before);
    /// a file with the same size and time or the same content is this asset (adopting a tree that is already there).
    /// </summary>
    /// <param name="sameContent">Whether the live file at a path has the content of an asset's resource.</param>
    /// <returns>The storage's listing when it was needed, for the sync that follows (<see cref="Sync.SyncOptions.Listed"/>); else null.</returns>
    public async Task<IReadOnlyList<StorageEntry>?> PlaceAsync(MediaTree tree, IStorageBackend live, string? template, string? device,
        Func<string, MediaAsset, MediaResource, CancellationToken, Task<bool>> sameContent, CancellationToken ct = default)
    {
        var selected = tree.Selected;
        List<StorageEntry>? listed = null;
        if (selected.Any(a => !_assets.ContainsKey(a.Id)))
        {
            var existing = new Dictionary<string, StorageEntry>(StringComparer.OrdinalIgnoreCase); // SMB, Nextcloud and macOS ignore case
            await foreach (var e in live.ListAsync("", recursive: true, ct))
                if (!e.IsDirectory && !PlainStore.IsMeta(e.Path))
                {
                    existing[e.Path] = e;
                    (listed ??= []).Add(e);
                }
            listed ??= [];
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in selected)
                if (_assets.TryGetValue(asset.Id, out var placed))
                    foreach (var r in asset.Resources) taken.Add(MediaLayout.PlacedPath(placed.Path, r));
            foreach (var (_, placed) in _assets) taken.Add(placed.Path);

            async Task<bool> FreeAsync(string original, MediaAsset asset)
            {
                foreach (var r in asset.Resources)
                {
                    var path = MediaLayout.PlacedPath(original, r);
                    if (taken.Contains(path)) return false;
                    if (existing.TryGetValue(path, out var there)
                        && !(there.Size == r.Size && (there.LastModified?.ToUnixTimeMilliseconds() == (r.Modified ?? asset.Modified)
                                                      || await sameContent(there.Path, asset, r, ct))))
                        return false;
                }
                return true;
            }

            // Oldest first: of two photos with one name, the earlier keeps it.
            foreach (var asset in selected.Where(a => !_assets.ContainsKey(a.Id)).OrderBy(a => a.When).ThenBy(a => a.Id, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var album = asset.AlbumIds.Select(id => tree.AlbumNames.GetValueOrDefault(id)).FirstOrDefault(n => !string.IsNullOrEmpty(n));
                var path = PathTemplates.Render(template, new PathTemplateInput(asset.FileName, asset.When, asset.Kind == MediaKind.Video, album, device));
                var candidate = path;
                for (var n = 2; !await FreeAsync(candidate, asset); n++) candidate = PathTemplates.WithSuffix(path, n);
                _assets[asset.Id] = new Placed(candidate);
                foreach (var r in asset.Resources) taken.Add(MediaLayout.PlacedPath(candidate, r));
            }
            Save();
        }
        tree.Placement = _assets.ToDictionary(a => a.Key, a => a.Value.Path, StringComparer.Ordinal);
        return listed;
    }

    /// <summary>
    /// After the sync: writes the sidecar of every selected asset whose sidecar changed (albums, favourite…) and whose original is
    /// on the storage, and deletes the sidecars of assets that left the selection. Replaced and deleted sidecars that a snapshot
    /// refers to move into the history store first, like any file. Not for originals still on their way (<paramref name="pending"/>):
    /// a snapshot has both or neither.
    /// </summary>
    public async Task WriteSidecarsAsync(MediaTree tree, OpenFolder open, IReadOnlyDictionary<string, TreeNode> referenced,
        IReadOnlySet<string> pending, CancellationToken ct = default)
    {
        var selected = tree.Selected.ToDictionary(a => a.Id, StringComparer.Ordinal);
        try
        {
            foreach (var (id, placed) in _assets.ToList())
            {
                ct.ThrowIfCancellationRequested();
                var path = MediaLayout.SidecarPath(placed.Path);
                if (!selected.TryGetValue(id, out var asset))
                {
                    if (placed.Sidecar is not null && !await open.PreserveAsync(path, referenced, ct))
                        await open.Live.DeleteAsync(path, ct);
                    _assets.Remove(id);
                    continue;
                }
                if (tree.IsAssetPostponed(id) || pending.Contains(placed.Path)) continue;
                var json = tree.Sidecar(asset);
                var hash = Convert.ToHexStringLower(SHA256.HashData(json));
                if (hash == placed.Sidecar || await open.Live.StatAsync(placed.Path, ct) is not { IsDirectory: false }) continue;
                await open.PreserveAsync(path, referenced, ct);
                await open.Live.WriteAllBytesAsync(path, json, ct);
                _assets[id] = placed with { Sidecar = hash };
            }
        }
        finally { Save(); }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, OpenMedia.Placed>))]
internal partial class OpenMediaJson : JsonSerializerContext;
