using System.Security.Cryptography;
using ASync.Engine.Storage;

namespace ASync.Engine.Repository;

/// <summary>
/// What a history store needs from its open-layout folder to read content that is not in its packs: the live tree
/// (plaintext view) and how to read a pending file (encrypted folders keep them encrypted as they were moved).
/// </summary>
public interface ILiveTreeAccess
{
    IStorageBackend Live { get; }

    /// <summary>Plaintext of a pending file read from its start (<paramref name="storedSize"/> bytes as stored).</summary>
    Stream DecodePending(Stream stored, long storedSize);

    /// <summary>The plaintext size of a pending file stored with <paramref name="storedSize"/> bytes.</summary>
    long PendingPlainSize(long storedSize);
}

/// <summary>A snapshot's file whose content is gone: it lived only in the live file, which changed outside ASync.</summary>
public class LostContentException(string path)
    : IOException($"'{path}' of this snapshot is gone: the file was changed or deleted outside ASync after the snapshot was made.")
{
    public string Path { get; } = path;
}

public sealed partial class Repository
{
    private readonly Dictionary<string, ContentEntry> _contents = new(StringComparer.Ordinal);

    /// <summary>Set by an open-layout folder: where content that is not in the packs is read from.</summary>
    public ILiveTreeAccess? LiveTree { get; set; }

    public static string PendingPath(string hash) => $"pending/{hash[..2]}/{hash}";

    /// <summary>Loads the <c>contents/</c> files (version 2) together with the index.</summary>
    public async Task LoadContentsAsync(CancellationToken ct = default)
    {
        var loaded = new Dictionary<string, ContentEntry>(StringComparer.Ordinal);
        foreach (var (_, file) in await ReadContentsFilesAsync(ct))
            foreach (var entry in file.Entries)
                loaded[entry.Hash] = entry;
        lock (_gate)
        {
            _contents.Clear();
            foreach (var (hash, entry) in loaded) _contents[hash] = entry;
        }
    }

    public ContentEntry? FindContent(string hash) { lock (_gate) return _contents.GetValueOrDefault(hash); }

    internal IReadOnlyDictionary<string, ContentEntry> ContentsSnapshot()
    {
        lock (_gate) return new Dictionary<string, ContentEntry>(_contents, StringComparer.Ordinal);
    }

    internal async Task<List<(string Id, ContentsFile File)>> ReadContentsFilesAsync(CancellationToken ct = default)
    {
        var result = new List<(string, ContentsFile)>();
        await foreach (var entry in Backend.ListAsync("contents", ct: ct))
        {
            if (entry.IsDirectory) continue;
            result.Add((entry.Name, await ReadEncryptedAsync(entry.Path, EngineJson.Default.ContentsFile, "contents", ct)));
        }
        return result;
    }

    internal async Task WriteContentsFileAsync(ContentsFile file, CancellationToken ct = default)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await WriteEncryptedAsync($"contents/{id}", file, EngineJson.Default.ContentsFile, "contents", ct);
        lock (_gate)
            foreach (var entry in file.Entries)
                _contents[entry.Hash] = entry;
    }

    /// <summary>
    /// Opens the content of a snapshot's file node at <paramref name="path"/>: its blobs (version 1, converted and folded
    /// content), a pending file, or the live file when it still has the node's size. Content read from outside the packs is
    /// checked against the file id at its end (a live file changed outside ASync fails there).
    /// </summary>
    public async Task<Stream> OpenFileAsync(TreeNode node, string path, CancellationToken ct = default)
    {
        if (node.Content is { } blobs) return new BlobStream(this, blobs, node.Size);
        if (node.Hash is not { } hash) throw new InvalidDataException($"'{path}' has neither content nor a file id.");
        if (FindContent(hash) is { } entry) return new BlobStream(this, entry.Blobs, entry.Size);
        var live = LiveTree ?? throw new LostContentException(path);
        if (await Backend.StatAsync(PendingPath(hash), ct) is { IsDirectory: false } pending)
            return Verify(live.DecodePending(await Backend.OpenReadAsync(pending.Path, ct: ct), pending.Size), hash, path);
        // Size only: a copy of the storage may not keep modification times, and the content is checked against the file id.
        if (await live.Live.StatAsync(path, ct) is { IsDirectory: false } current && current.Size == node.Size)
            return Verify(await live.Live.OpenReadAsync(path, ct: ct), hash, path);
        throw new LostContentException(path);
    }

    /// <summary>Whether a live file still is what <paramref name="node"/> recorded (same size and modification time).</summary>
    public static bool Matches(StorageEntry live, TreeNode node) =>
        live.Size == node.Size && (live.LastModified?.ToUnixTimeMilliseconds() ?? 0) == node.Modified;

    private Stream Verify(Stream inner, string hash, string path) => new VerifyingStream(inner, Keys.IdKey, hash, path);

    /// <summary>A file's chunks read one at a time.</summary>
    private sealed class BlobStream(Repository repository, IReadOnlyList<BlobId> blobs, long size) : Stream
    {
        private int _next;
        private byte[] _current = [];
        private int _offset;
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_offset == _current.Length)
            {
                if (_next == blobs.Count) return 0;
                _current = await repository.ReadBlobAsync(blobs[_next++], ct);
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            _position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Passes a stream through and throws at its end when the content is not the expected file id.</summary>
    private sealed class VerifyingStream(Stream inner, byte[] idKey, string hash, string path) : Stream
    {
        private readonly IncrementalHash _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, idKey);
        private bool _checked;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            if (n > 0) _hmac.AppendData(buffer.Span[..n]);
            else if (!_checked && buffer.Length > 0)
            {
                _checked = true;
                if (Convert.ToHexStringLower(_hmac.GetHashAndReset()) != hash) throw new LostContentException(path);
            }
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _hmac.Dispose(); inner.Dispose(); }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _hmac.Dispose();
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
