using System.Net;
using ASync.Contracts;
using ASync.Engine.Open;
using ASync.Engine.Plain;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Sync;

/// <summary>The rest of this download is the system's now: the run goes on with other files and a later one puts it together.</summary>
public sealed class LeftToSystemException() : IOException("The system downloads the rest of this file.");

/// <summary>
/// Downloads a run leaves to the phone's system (<see cref="SyncOptions.Downloads"/>), so they go on while the app is suspended. The run
/// reads every large file through this: what the system fetched already comes from there, the rest from the server, or from the
/// system later (<see cref="LeftToSystemException"/>).
/// </summary>
public interface IDownloadHandOff
{
    /// <summary>The files this run downloads; what was fetched of others, or of other versions of these, is dropped.</summary>
    void Keep(IReadOnlyCollection<OfferedUpload> files);

    /// <summary>Reads a file of this size and time as it is on the storage, in plaintext, from <paramref name="offset"/>.</summary>
    Task<Stream> OpenReadAsync(string path, long size, long modified, long offset, CancellationToken ct);

    /// <summary>The file is in place: nothing fetched of it is needed any more.</summary>
    void Done(string path);
}

/// <summary>A range of a stored file for the system to fetch into a file. <paramref name="Size"/> and <paramref name="Modified"/> say which version, as the run sees it.</summary>
public sealed record SystemDownload(int FolderId, string Path, long Size, long Modified, long From, long Length, Uri Url, string Ticket, bool UnmeteredOnly);

/// <summary>A range the system fetches, or has fetched into <paramref name="File"/>.</summary>
public sealed record FetchedPiece(string Id, string Path, long Size, long Modified, long From, long Length, string? File);

/// <summary>The platform's side of <see cref="GatewayDownloads"/>; it shares room and refusals with <see cref="ISystemUploads"/>.</summary>
public interface ISystemDownloads
{
    /// <summary>Downloads should go to the system now: the app is not on the screen and may be suspended any moment.</summary>
    bool Leaves { get; }

    (int Files, long Bytes) Room();
    bool IsBusy { get; }
    bool IsPaused { get; }
    IReadOnlyCollection<FetchedPiece> PiecesOf(int folderId);
    bool Enqueue(SystemDownload download);

    /// <summary>Cancels what is not fetched yet and deletes what is.</summary>
    void Release(IReadOnlyCollection<string> ids);
}

/// <summary>
/// Large files are fetched in ranges with a ticket each (<see cref="DownloadTicketsRequest"/>), as they are stored: an encrypted folder's are
/// decrypted when the run reads them. The run appends what is there to its partial file and frees the ranges, so a file of any
/// size needs only the ranges on their way as extra space.
/// </summary>
/// <param name="backend">The folder's storage on the server; <paramref name="live"/> is what the run reads (the same, or its decrypting view).</param>
public sealed class GatewayDownloads(AsyncApiClient api, int folderId, RemoteStorageBackend backend, IStorageBackend live, ISystemDownloads system, bool unmeteredOnly) : IDownloadHandOff
{
    /// <summary>Smaller files the run downloads itself, also in the background: the half minute it has is enough for many.</summary>
    public long Above { get; init; } = 4L * 1024 * 1024;

    public long PieceSize { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gaps up to this size are not worth a trip through the system.</summary>
    public long Small { get; init; } = 1024 * 1024;

    /// <summary>The server has no download tickets (older than 1.10).</summary>
    public bool Unsupported { get; private set; }

    private sealed record Target(string Path, long Size, long Modified, string Stored, long StoredSize);

    public void Keep(IReadOnlyCollection<OfferedUpload> files)
    {
        var pieces = system.PiecesOf(folderId);
        if (pieces.Count == 0) return;
        var wanted = files.ToHashSet();
        system.Release([.. pieces.Where(p => !wanted.Contains(new OfferedUpload(p.Path, p.Size, p.Modified))).Select(p => p.Id)]);
    }

    public void Done(string path) => system.Release([.. system.PiecesOf(folderId).Where(p => p.Path == path).Select(p => p.Id)]);

    public async Task<Stream> OpenReadAsync(string path, long size, long modified, long offset, CancellationToken ct)
    {
        path = PlainStore.CheckPath(path);
        if (size <= Above) return await live.OpenReadAsync(path, offset, ct: ct);
        var tree = live as EncryptedTreeBackend;
        var target = new Target(path, size, modified, StoragePath.Normalize(tree is null ? path : await tree.ToStoredAsync(path, ct: ct)),
            tree is null ? size : ContentCipher.CipherSize(size));
        backend.ReadThrough = (stored, from, length) =>
            // A short read at the start is the header of an encrypted file, needed however far the download is.
            stored != target.Stored || from == 0 && length <= Small ? null
            : new PiecedStream(this, target, from, length is { } l ? Math.Min(target.StoredSize, from + l) : target.StoredSize);
        try { return await live.OpenReadAsync(path, offset, ct: ct); }
        catch
        {
            backend.ReadThrough = null;
            throw;
        }
    }

    private List<FetchedPiece> Pieces(Target t) =>
        [.. system.PiecesOf(folderId).Where(p => p.Path == t.Path && p.Size == t.Size && p.Modified == t.Modified).OrderBy(p => p.From)];

    /// <summary>
    /// Queues the next ranges from <paramref name="from"/> on, as many as there is room for (half of it at most). True when the file is the
    /// system's: something of it is on its way, or will be once there is room.
    /// </summary>
    private async Task<bool> OfferAsync(Target t, long from, CancellationToken ct)
    {
        if (Unsupported || system.IsPaused) return false;
        var pieces = Pieces(t);
        var queued = pieces.Any(p => p.File is null);
        var (files, bytes) = system.Room();
        if (files == 0 || bytes < Math.Min(PieceSize, t.StoredSize - from)) return queued || system.IsBusy;
        var count = Math.Min(Math.Min(files, DownloadTicketsRequest.MaxFiles), Math.Max(1, bytes / 2 / PieceSize));
        var ranges = new List<DownloadTicketFile>();
        while (from < t.StoredSize && ranges.Count < count)
        {
            if (pieces.Find(p => p.From <= from && from < p.From + p.Length) is { } there)
            {
                from = there.From + there.Length;
                continue;
            }
            var end = Math.Min(from + PieceSize, Math.Min(t.StoredSize, pieces.Find(p => p.From > from)?.From ?? long.MaxValue));
            ranges.Add(new DownloadTicketFile(t.Stored, t.StoredSize, t.Modified, from, end - from));
            from = end;
        }
        if (ranges.Count == 0) return queued;
        try
        {
            var tickets = await api.GetDownloadTicketsAsync(folderId, new DownloadTicketsRequest(ranges), ct);
            var url = new Uri(api.Server, DownloadTicketsDto.Path);
            foreach (var (range, ticket) in ranges.Zip(tickets.Tickets))
            {
                if (!system.Enqueue(new SystemDownload(folderId, t.Path, t.Size, t.Modified, range.Offset, range.Length, url, ticket, unmeteredOnly))) break;
                queued = true;
            }
        }
        catch (Exception e) when (e is HttpRequestException or ApiException and not DeviceRevokedException)
        {
            Unsupported |= e is ApiException { Status: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed };
        }
        return queued;
    }

    /// <summary>A stored file from <c>from</c> to <c>end</c>: out of fetched ranges where there are any, else from the server.</summary>
    private sealed class PiecedStream(GatewayDownloads owner, Target target, long from, long end) : Stream
    {
        private long _position = from, _segmentEnd;
        private Stream? _segment;
        private string? _piece;
        private bool _gap, _refused;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (buffer.Length > 0 && _position < end)
            {
                // The app was left while this file was being downloaded: the system goes on from here.
                if (_segment is not null && _piece is null && !_gap && !_refused && owner.LeavesNow) await CloseAsync();
                if (_segment is null) await NextAsync(ct);
                var n = await _segment!.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _segmentEnd - _position)], ct);
                if (n == 0 && _piece is null) return 0;
                _position += n;
                if (n > 0 && _position < _segmentEnd) return n;
                var read = _piece;
                await CloseAsync();
                if (read is not null) owner.Release(read); // it is in the run's partial file now (or was cut short: fetched again)
                if (n > 0) return n;
            }
            return 0;
        }

        private async Task NextAsync(CancellationToken ct)
        {
            var pieces = owner.Pieces(target);
            foreach (var p in pieces.Where(p => p.File is not null && p.From <= _position && _position < p.From + p.Length))
            {
                try { _segment = new FileStream(p.File!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true) { Position = _position - p.From }; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) // iOS emptied the caches
                {
                    owner.Release(p.Id);
                    continue;
                }
                (_piece, _segmentEnd) = (p.Id, Math.Min(end, p.From + p.Length));
                return;
            }
            pieces = owner.Pieces(target);
            _segmentEnd = Math.Min(end, pieces.Find(p => p.File is not null && p.From > _position)?.From ?? end);
            _gap = _segmentEnd - _position <= owner.Small;
            if (!_gap && !_refused && owner.LeavesNow)
            {
                if (await owner.OfferAsync(target, _position, ct)) throw new LeftToSystemException();
                _refused = true;
            }
            // The run is faster now: not both.
            if (!_gap) owner.Release([.. pieces.Where(p => p.File is null).Select(p => p.Id)]);
            _segment = await owner.DirectAsync(target.Stored, _position, _segmentEnd - _position, ct);
        }

        private async Task CloseAsync()
        {
            if (_segment is not null) await _segment.DisposeAsync();
            (_segment, _piece) = (null, null);
        }

        public override async ValueTask DisposeAsync()
        {
            await CloseAsync();
            owner.Closed();
            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _segment?.Dispose(); owner.Closed(); }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }

    private bool LeavesNow => !Unsupported && system.Leaves;
    private void Closed() => backend.ReadThrough = null;
    private void Release(params string[] ids) { if (ids.Length > 0) system.Release(ids); }
    private Task<Stream> DirectAsync(string stored, long offset, long length, CancellationToken ct) => backend.OpenDirectAsync(stored, offset, length, ct);
}
