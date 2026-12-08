using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using ASync.Engine.Storage;

namespace ASync.Engine.Open;

/// <summary>
/// The live tree of an encrypted open-layout folder, seen in plaintext: a decorator over the folder's storage that
/// encrypts every path segment (<see cref="NameCipher"/>) and every file's content (<see cref="ContentCipher"/>).
/// <list type="bullet">
/// <item><c>.async</c> keeps its name. Under <c>.async/versions|trash|incoming|media|tmp/</c> the segments after the
///   second are encrypted like the tree's, and so are the contents.</item>
/// <item>Everything else under <c>.async/</c> (<c>layout.json</c>, <c>history/</c>, <c>names/</c>…) passes through as it is.</item>
/// <item>Stored names that do not decrypt (a file put there by another program) are left out of listings.</item>
/// <item>A stored name longer than <see cref="NameCipher.MaxStoredLength"/> is kept short, with its full form in
///   <c>.async/names/</c>.</item>
/// </list>
/// So <see cref="Plain.PlainStore"/> and the sync engine work on an encrypted folder exactly as on a plain one.
/// </summary>
public sealed class EncryptedTreeBackend : IStorageBackend
{
    public const string NamesDirectory = ".async/names";
    private static readonly HashSet<string> EncryptedMeta = new(StringComparer.Ordinal) { "versions", "trash", "incoming", "media", "tmp" };

    private readonly ConcurrentDictionary<string, string> _longNames = new(StringComparer.Ordinal);

    public EncryptedTreeBackend(IStorageBackend inner, OpenKeys keys)
    {
        Inner = inner;
        Names = new NameCipher(keys);
        Content = new ContentCipher(keys);
    }

    public IStorageBackend Inner { get; }
    public NameCipher Names { get; }
    public ContentCipher Content { get; }

    /// <summary>How many leading segments keep their names; -1: the whole path passes through (and its content too).</summary>
    private static int Kept(string[] segments) =>
        segments.Length == 0 || segments[0] != Plain.PlainStore.MetaDirectory ? 0
        : segments.Length >= 2 && EncryptedMeta.Contains(segments[1]) ? Math.Min(2, segments.Length)
        : -1;

    /// <summary>Whether <paramref name="path"/> (plaintext) is stored encrypted, name and content.</summary>
    public static bool IsEncrypted(string path)
    {
        var segments = Split(path);
        var kept = Kept(segments);
        return kept >= 0 && kept < segments.Length;
    }

    private static string[] Split(string path) => path.Length == 0 ? [] : path.Split('/');

    /// <summary>The stored path of a plaintext path. <paramref name="create"/>: record long names (before a write or a move).</summary>
    public async Task<string> ToStoredAsync(string path, bool create = false, CancellationToken ct = default)
    {
        path = StoragePath.Normalize(path);
        var segments = Split(path);
        var kept = Kept(segments);
        if (kept < 0) return path;
        for (var i = kept; i < segments.Length; i++)
        {
            var encrypted = Names.Encrypt(segments[i]);
            if (encrypted.Length > NameCipher.MaxStoredLength)
            {
                var shortName = NameCipher.ShortName(encrypted);
                if (create && _longNames.TryAdd(shortName, encrypted))
                    await Inner.WriteAllBytesAsync($"{NamesDirectory}/{shortName[1..]}", System.Text.Encoding.ASCII.GetBytes(encrypted), ct);
                encrypted = shortName;
            }
            segments[i] = encrypted;
        }
        return string.Join('/', segments);
    }

    /// <summary>The plaintext path of a stored path; null when a segment is not ours (a foreign file).</summary>
    public async Task<string?> ToPlainAsync(string stored, CancellationToken ct = default)
    {
        var segments = Split(stored);
        var kept = Kept(segments);
        if (kept < 0) return stored;
        for (var i = kept; i < segments.Length; i++)
        {
            var name = segments[i];
            if (name.Length > 1 && name[0] == NameCipher.LongMarker)
            {
                if (!_longNames.TryGetValue(name, out var full))
                {
                    try { full = System.Text.Encoding.ASCII.GetString(await Inner.ReadAllBytesAsync($"{NamesDirectory}/{name[1..]}", ct)); }
                    catch (StorageNotFoundException) { return null; }
                    if (NameCipher.ShortName(full) != name) return null;
                    _longNames[name] = full;
                }
                name = full;
            }
            if (Names.TryDecrypt(name) is not { } plain) return null;
            segments[i] = plain;
        }
        return string.Join('/', segments);
    }

    private async Task<StorageEntry?> ToPlainEntryAsync(StorageEntry entry, CancellationToken ct)
    {
        if (await ToPlainAsync(entry.Path, ct) is not { } path) return null;
        if (entry.IsDirectory || !IsEncrypted(path)) return entry with { Path = path };
        return ContentCipher.PlainSize(entry.Size) is { } size ? entry with { Path = path, Size = size } : null;
    }

    public async Task<StorageEntry?> StatAsync(string path, CancellationToken ct = default)
    {
        var stored = await ToStoredAsync(path, ct: ct);
        return await Inner.StatAsync(stored, ct) is { } entry ? await ToPlainEntryAsync(entry with { Path = stored }, ct) : null;
    }

    public async IAsyncEnumerable<StorageEntry> ListAsync(string directory, bool recursive = false, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var entry in Inner.ListAsync(await ToStoredAsync(directory, ct: ct), recursive, ct))
            if (await ToPlainEntryAsync(entry, ct) is { } plain && !plain.Path.Split('/').Any(s => s.EndsWith(".async-tmp", StringComparison.Ordinal)))
                yield return plain; // staged part uploads have encrypted names: hidden here, as back-ends hide them
    }

    public async Task<Stream> OpenReadAsync(string path, long offset = 0, long? length = null, CancellationToken ct = default)
    {
        var stored = await ToStoredAsync(path, ct: ct);
        if (!IsEncrypted(StoragePath.Normalize(path))) return await Inner.OpenReadAsync(stored, offset, length, ct);
        var entry = await Inner.StatAsync(stored, ct);
        if (entry is null or { IsDirectory: true }) throw new StorageNotFoundException(path);
        return await Content.OpenReadAsync(Inner, stored, entry.Size, offset, length, ct);
    }

    public async Task WriteAsync(string path, Stream content, DateTimeOffset? lastModified = null, CancellationToken ct = default)
    {
        var stored = await ToStoredAsync(path, create: true, ct);
        if (!IsEncrypted(StoragePath.Normalize(path)))
        {
            await Inner.WriteAsync(stored, content, lastModified, ct);
            return;
        }
        Stream? buffered = null;
        try
        {
            if (!content.CanSeek)
            {
                buffered = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                await content.CopyToAsync(buffered, ct);
                buffered.Position = 0;
            }
            var (encrypted, _) = await Content.EncryptAsync(buffered ?? new NonDisposing(content), ct);
            await using (encrypted) await Inner.WriteAsync(stored, encrypted, lastModified, ct);
        }
        finally
        {
            if (buffered is not null) await buffered.DisposeAsync();
        }
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default) => await Inner.DeleteAsync(await ToStoredAsync(path, ct: ct), ct);

    public async Task MoveAsync(string from, string to, CancellationToken ct = default) =>
        await Inner.MoveAsync(await ToStoredAsync(from, ct: ct), await ToStoredAsync(to, create: true, ct), ct);

    public async Task DeleteDirectoryIfEmptyAsync(string path, CancellationToken ct = default) =>
        await Inner.DeleteDirectoryIfEmptyAsync(await ToStoredAsync(path, ct: ct), ct);

    public ValueTask DisposeAsync() => Inner.DisposeAsync();

    /// <summary>Lets the caller keep the stream it passed in.</summary>
    private sealed class NonDisposing(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

