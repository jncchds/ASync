using ASync.Contracts;
using ASync.Client.Core.Sync;
using ASync.Engine.Local;

namespace ASync.Client.Core.Media;

/// <summary>
/// A device's photo library as a read-only <see cref="ILocalTree"/>, so a Photos folder backs up like a directory: unchanged assets
/// (same path, size and modification time) are not read again. Two layouts:
/// <list type="bullet">
/// <item>open-layout folders: each asset where <see cref="Placement"/> put it (the folder's path template); sidecars are not in the
/// tree, <see cref="OpenMediaSidecars"/> writes them to <c>.async/media</c>;</item>
/// <item>repository folders: the <see cref="MediaLayout"/>, with each sidecar beside its asset, written when read
/// (<see cref="AlwaysRead"/>: an album or favourite change does not change the asset's size or time).</item>
/// </list>
/// The selection's assets are listed once, when the tree is first used. A library that takes long to read (iOS) is scanned before:
/// <see cref="Scan"/> in slices, with a <see cref="Partial"/> tree of what is known after each, or <see cref="ReadLibrary"/> to its end.
/// </summary>
public sealed class MediaTree : ILocalTree
{
    private readonly IMediaLibrary _library;
    private readonly MediaSelectionDto _selection;
    private readonly string _source;
    private readonly Lazy<Selection> _selected;
    private readonly Lazy<Listing> _listing;
    private readonly MediaReadOptions _options;
    private readonly bool _scannedOnly;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _postponed = new(StringComparer.Ordinal); // path → why
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _postponedAssets = new(StringComparer.Ordinal);

    /// <param name="source">Recorded in each sidecar: which library it came from ("android-mediastore", "ios-photokit").</param>
    /// <param name="options">What the run may do now (iOS: whether iCloud downloads are allowed on this network).</param>
    public MediaTree(IMediaLibrary library, MediaSelectionDto? selection, string source = "", string name = "Photos", MediaReadOptions? options = null)
    {
        _library = library;
        _options = options ?? MediaReadOptions.Default;
        _selection = selection ?? MediaSelectionDto.Everything;
        _source = source;
        Name = name;
        _selected = new Lazy<Selection>(Select, LazyThreadSafetyMode.ExecutionAndPublication);
        _listing = new Lazy<Listing>(Build, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private MediaTree(MediaTree whole) : this(whole._library, whole._selection, whole._source, whole.Name, whole._options) => _scannedOnly = true;

    /// <summary>
    /// Reads more of the library, for about <paramref name="budget"/>; true once all of it is known. Before this tree is listed.
    /// </summary>
    public bool Scan(TimeSpan budget, RunProgress? progress = null, CancellationToken ct = default)
    {
        if (_library.Access is MediaAccess.None or MediaAccess.Unsupported) return true; // listing it says why
        var told = false;
        return _library.Scan(budget, progress is null ? null : (known, all) =>
        {
            if (!told) progress.Step("Reading the photo library");
            told = true;
            progress.Detail($"{known:N0} of {all:N0} photos and videos");
        }, ct);
    }

    /// <summary>
    /// Whether the whole library is known (<see cref="PhotoIndexer"/> reads it apart from the run): reads at most one small batch
    /// itself. <paramref name="known"/> and <paramref name="all"/> say how far it is when it is not.
    /// </summary>
    public bool IsRead(out int known, out int all, CancellationToken ct = default)
    {
        (known, all) = (0, 0);
        if (_library.Access is MediaAccess.None or MediaAccess.Unsupported) return true; // listing it says why
        var (k, a) = (0, 0);
        var done = _library.Scan(TimeSpan.Zero, (n, of) => (k, a) = (n, of), ct);
        (known, all) = (k, a);
        return done;
    }

    /// <summary>Reads the library to its end (it can be stopped, and goes on where it was the next time).</summary>
    public void ReadLibrary(RunProgress? progress = null, CancellationToken ct = default)
    {
        while (!Scan(TimeSpan.FromMinutes(1), progress, ct)) { }
    }

    /// <summary>The same selection with only the assets read so far: for uploads before the whole library is known, never for deletions.</summary>
    public MediaTree Partial() => new(this);

    /// <summary>
    /// Open-layout folders: asset id → the path of its original in the live tree (<see cref="MediaPlacement"/>), set before the
    /// tree is first listed. Assets without a path are left out. Null: the repository layout.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Placement
    {
        get;
        set => field = _listing.IsValueCreated ? throw new InvalidOperationException("The tree was listed before its placement was set.") : value;
    }

    /// <summary>The selection's assets, each once.</summary>
    public IReadOnlyList<MediaAsset> Selected => _selected.Value.Assets;

    /// <summary>The album names by id.</summary>
    public IReadOnlyDictionary<string, string> AlbumNames => _selected.Value.AlbumNames;

    private sealed record Item(MediaAsset Asset, MediaResource? Resource);

    private sealed record Selection(List<MediaAsset> Assets, Dictionary<string, string> AlbumNames);

    private sealed class Listing
    {
        public readonly Dictionary<string, List<LocalEntry>> Directories = new(StringComparer.Ordinal) { [""] = [] };
        public readonly Dictionary<string, Item> Files = new(StringComparer.Ordinal);
    }

    private Selection Select()
    {
        if (_library.Access is MediaAccess.None or MediaAccess.Unsupported)
            throw new UnauthorizedAccessException(UnavailableReason ?? "The photo library cannot be read.");
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var (albums, assets) = _library.Read(_scannedOnly);
        foreach (var album in albums) names[album.Id] = album.Name;
        var seen = new HashSet<string>(StringComparer.Ordinal); // a library may list an asset once per album
        return new Selection([.. assets.Where(a => a.Resources.Count > 0 && MediaFilter.Includes(_selection, a) && seen.Add(a.Id))], names);
    }

    private Listing Build()
    {
        var l = new Listing();
        var placement = Placement;
        foreach (var asset in Selected)
        {
            string? original = null;
            if (placement is not null && !placement.TryGetValue(asset.Id, out original)) continue;
            foreach (var resource in asset.Resources)
                l.Files[original is null ? $"{MediaLayout.Directory(asset)}/{MediaLayout.ResourceName(asset, resource)}" : MediaLayout.PlacedPath(original, resource)] =
                    new Item(asset, resource);
            if (original is null) l.Files[$"{MediaLayout.Directory(asset)}/{MediaLayout.SidecarName(asset)}"] = new Item(asset, null);
        }
        var dirs = new Dictionary<string, long>(StringComparer.Ordinal); // directory → newest modification inside
        foreach (var (path, item) in l.Files)
        {
            var dir = Parent(path);
            if (!l.Directories.TryGetValue(dir, out var entries)) l.Directories[dir] = entries = [];
            entries.Add(new LocalEntry(path[(path.LastIndexOf('/') + 1)..], LocalEntryKind.File, item.Resource?.Size ?? 0, item.Resource?.Modified ?? item.Asset.Modified));
            for (; dir.Length > 0; dir = Parent(dir)) dirs[dir] = Math.Max(dirs.GetValueOrDefault(dir), item.Asset.Modified);
        }
        foreach (var (dir, modified) in dirs)
        {
            var parent = Parent(dir);
            if (!l.Directories.TryGetValue(parent, out var entries)) l.Directories[parent] = entries = [];
            entries.Add(new LocalEntry(dir[(dir.LastIndexOf('/') + 1)..], LocalEntryKind.Directory, 0, modified));
            l.Directories.TryAdd(dir, []);
        }
        return l;
    }

    private static string Parent(string path) => path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    /// <summary>
    /// What the selection holds (photos, videos, their bytes): the run's report to the server. Without those whose original is still on
    /// its way (<paramref name="pending"/>).
    /// </summary>
    public MediaCountsDto Counts(IReadOnlySet<string>? pending = null)
    {
        var placement = Placement;
        IReadOnlyList<MediaAsset> selected = pending is not { Count: > 0 } || placement is null
            ? Selected
            : [.. Selected.Where(a => !placement.TryGetValue(a.Id, out var path) || !pending.Contains(path))];
        var videos = selected.Count(a => a.Kind == MediaKind.Video);
        return new MediaCountsDto(selected.Count - videos, videos, selected.Sum(a => a.Size), _library.Access);
    }

    public string Location => $"photo library ({_selection.Describe()})";
    public string Name { get; }
    public string? FileSystemPath => null;
    public bool CanSetModified => false;
    public bool Watchable => false;

    public bool Exists() => _library.Access is MediaAccess.Full or MediaAccess.Partial;

    public string? UnavailableReason => _library.Access switch
    {
        MediaAccess.None => "ASync may not read the photos on this device. Allow it in the app: Photos… on this folder's card.",
        MediaAccess.Unsupported => "This device has no photo library ASync can read.",
        _ => null,
    };

    public bool AlwaysRead(string path) => Placement is null && path.EndsWith(".json", StringComparison.Ordinal);

    public IReadOnlyList<LocalEntry> List(string directory) =>
        _listing.Value.Directories.TryGetValue(directory, out var entries)
            ? entries
            : throw new DirectoryNotFoundException($"{directory} is not in the photo library.");

    public LocalEntry? Stat(string path)
    {
        if (path.Length == 0) return new LocalEntry("", LocalEntryKind.Directory, 0, 0);
        var slash = path.LastIndexOf('/');
        var (dir, name) = slash < 0 ? ("", path) : (path[..slash], path[(slash + 1)..]);
        return _listing.Value.Directories.TryGetValue(dir, out var entries) ? entries.FirstOrDefault(e => e.Name == name) : null;
    }

    /// <summary>
    /// Files left for the next run because their library could not give them now (<see cref="MediaUnavailableException"/>: an
    /// original only in iCloud): the run keeps what earlier snapshots hold of them and does not count them as errors.
    /// </summary>
    public int Postponed => _postponed.Count;

    /// <summary>The first reason a file was left for the next run, or null.</summary>
    public string? PostponedReason => _postponed.Values.FirstOrDefault();

    /// <summary>Whether a <c>BackupRunner</c> error ("path: message") is one of the <see cref="Postponed"/> files.</summary>
    public bool IsPostponed(string error)
    {
        var colon = error.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && _postponed.ContainsKey(error[..colon]);
    }

    public Stream OpenRead(string path)
    {
        if (!_listing.Value.Files.TryGetValue(path, out var item)) throw new FileNotFoundException($"{path} is not in the photo library.");
        // A sidecar after one of its asset's files had to wait (they are read in name order: IMG_1.heic before IMG_1.json): it
        // waits too, so a new asset never lands as a sidecar without its original.
        if (item.Resource is null && _postponedAssets.ContainsKey(item.Asset.Id))
            throw Postpone(path, item.Asset, new MediaUnavailableException($"{item.Asset.FileName} waits for its original."));
        if (item.Resource is { } resource)
        {
            // PhotoKit says a cloud original cannot come down when the read starts, or part way through it.
            try { return new WatchedStream(_library.OpenRead(item.Asset, resource, _options), e => Postpone(path, item.Asset, e)); }
            catch (MediaUnavailableException e) { throw Postpone(path, item.Asset, e); }
        }
        return new MemoryStream(Sidecar(item.Asset), writable: false);
    }

    /// <summary>The asset's sidecar JSON, naming its files as they are stored (<see cref="Placement"/> when set).</summary>
    public byte[] Sidecar(MediaAsset asset)
    {
        MediaDetails details;
        try { details = _library.Details(asset); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { details = new(); }
        var original = Placement?.GetValueOrDefault(asset.Id);
        Func<MediaResource, string>? fileName = original is null ? null : r => MediaLayout.PlacedPath(original, r)[(original.LastIndexOf('/') + 1)..];
        return MediaSidecar.For(asset, AlbumNames, details, _source, fileName).ToJson();
    }

    /// <summary>A resource's bytes from the library (by asset, before the tree is listed).</summary>
    public Stream OpenResource(MediaAsset asset, MediaResource resource) => _library.OpenRead(asset, resource, _options);

    /// <summary>Whether one of the asset's files could not be read in this run (its sidecar waits too).</summary>
    public bool IsAssetPostponed(string assetId) => _postponedAssets.ContainsKey(assetId);

    private MediaUnavailableException Postpone(string path, MediaAsset asset, MediaUnavailableException e)
    {
        _postponed.TryAdd(path, e.Message);
        _postponedAssets.TryAdd(asset.Id, 0);
        return e;
    }

    /// <summary>A resource's stream that records a <see cref="MediaUnavailableException"/> thrown while it is read.</summary>
    private sealed class WatchedStream(Stream inner, Func<MediaUnavailableException, MediaUnavailableException> unavailable) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (MediaUnavailableException e) { throw unavailable(e); }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return await inner.ReadAsync(buffer, ct); }
            catch (MediaUnavailableException e) { throw unavailable(e); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    private static NotSupportedException ReadOnly() => new("The photo library is backed up, never written by a sync.");
    public Stream OpenAppend(string path) => throw ReadOnly();
    public void Move(string from, string to, bool overwrite) => throw ReadOnly();
    public void DeleteFile(string path) => throw ReadOnly();
    public void DeleteDirectory(string path) => throw ReadOnly();
    public bool TrySetModified(string path, long modified) => false;
}
