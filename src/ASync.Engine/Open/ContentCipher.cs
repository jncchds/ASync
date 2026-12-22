using System.Buffers.Binary;
using System.Security.Cryptography;
using ASync.Engine.Storage;

namespace ASync.Engine.Open;

/// <summary>
/// Encryption of one live file of an encrypted open-layout folder, in authenticated blocks so ranged reads work:
/// <code>
/// "AOF1" | salt (16) | block 0 | … | block n-1
/// block i = AES-256-GCM(key, nonce = i (12 bytes, big-endian), ad = i (8 bytes) ‖ last flag, up to 64 KiB) | tag (16)
/// key = HKDF-SHA256(content key, salt);  salt = HMAC-SHA256(salt key, file id)[0..16]
/// </code>
/// The salt comes from the content (its file id): the same content gives the same ciphertext, so an interrupted upload
/// continues with identical parts, and a key is never used for two different plaintexts. An empty file is the header
/// and one empty last block, so cutting a file short is always detected.
/// </summary>
public sealed class ContentCipher(OpenKeys keys)
{
    public const int BlockSize = 64 * 1024;
    private const int TagSize = 16;
    private const int SaltSize = 16;
    public const int HeaderSize = 4 + SaltSize;
    private const int StoredBlock = BlockSize + TagSize;
    private static readonly byte[] Magic = "AOF1"u8.ToArray();

    public OpenKeys Keys => keys;

    public static long Blocks(long plainSize) => Math.Max(1, (plainSize + BlockSize - 1) / BlockSize);

    public static long CipherSize(long plainSize) => HeaderSize + plainSize + Blocks(plainSize) * TagSize;

    /// <summary>The plaintext size of a stored file of <paramref name="cipherSize"/> bytes; null when no plaintext has that size.</summary>
    public static long? PlainSize(long cipherSize)
    {
        var rest = cipherSize - HeaderSize;
        if (rest < TagSize) return null;
        var full = rest / StoredBlock;
        var remainder = rest % StoredBlock;
        if (remainder == 0) return full * BlockSize;
        return remainder < TagSize ? null : full * BlockSize + remainder - TagSize;
    }

    /// <summary>
    /// The encrypted form of <paramref name="plain"/> (seekable, read from its current position to its end) as a seekable,
    /// read-only stream with a known length. Reads the plaintext once first, to compute its file id (returned too).
    /// </summary>
    public async Task<(Stream Stream, string FileId)> EncryptAsync(Stream plain, CancellationToken ct = default)
    {
        if (!plain.CanSeek) throw new ArgumentException("Encryption needs a seekable stream.", nameof(plain));
        var start = plain.Position;
        var fileId = await Open.FileId.ComputeAsync(keys.FileId, plain, ct);
        var salt = HMACSHA256.HashData(keys.Salt, Convert.FromHexString(fileId))[..SaltSize];
        return (new EncryptingStream(this, plain, start, plain.Length - start, salt), fileId);
    }

    /// <summary>
    /// The same for a source that can only be read from its start (a phone's photo library), opened twice: once for the file id, once for
    /// the content. The stream can be moved forward only; nothing is buffered on disk.
    /// </summary>
    public async Task<Stream> EncryptAsync(Func<Stream> open, long size, CancellationToken ct = default)
    {
        string fileId;
        await using (var first = open()) fileId = await Open.FileId.ComputeAsync(keys.FileId, first, ct);
        var salt = HMACSHA256.HashData(keys.Salt, Convert.FromHexString(fileId))[..SaltSize];
        return new EncryptingStream(this, new ForwardStream(open()), 0, size, salt);
    }

    /// <summary>The salt of a stored file, from its header; throws when the header is not this format's.</summary>
    public static byte[] ReadSalt(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || !header[..4].SequenceEqual(Magic))
            throw new CryptographicException("Not an encrypted ASync file.");
        return header[4..HeaderSize].ToArray();
    }

    /// <summary>
    /// Reads plaintext bytes [<paramref name="offset"/>, +<paramref name="length"/>) of the stored file at
    /// <paramref name="path"/> (<paramref name="cipherSize"/> bytes) with two ranged reads: the header, then the blocks.
    /// </summary>
    public async Task<Stream> OpenReadAsync(IStorageBackend backend, string path, long cipherSize, long offset = 0, long? length = null,
        CancellationToken ct = default)
    {
        var plainSize = PlainSize(cipherSize) ?? throw new CryptographicException($"'{path}' is not an encrypted ASync file (its size is wrong).");
        offset = Math.Clamp(offset, 0, plainSize);
        var count = Math.Min(length ?? long.MaxValue, plainSize - offset);
        if (count == 0 && plainSize > 0) return new MemoryStream([], writable: false);
        var salt = ReadSalt(await backend.ReadRangeAsync(path, 0, HeaderSize, ct));
        var first = offset / BlockSize;
        var last = (offset + count - 1) / BlockSize;
        var from = HeaderSize + first * StoredBlock;
        var to = Math.Min(cipherSize, HeaderSize + (last + 1) * StoredBlock);
        var inner = await backend.OpenReadAsync(path, from, to - from, ct);
        return new DecryptingStream(this, inner, salt, plainSize, first, (int)(offset - first * BlockSize), count);
    }

    /// <summary>Decrypts a whole stored file read from its start (a pending file of the history store, say).</summary>
    public Stream Decrypt(Stream stored, long cipherSize)
    {
        var plainSize = PlainSize(cipherSize) ?? throw new CryptographicException("Not an encrypted ASync file (its size is wrong).");
        var header = new byte[HeaderSize];
        stored.ReadExactly(header);
        return new DecryptingStream(this, stored, ReadSalt(header), plainSize, 0, 0, plainSize);
    }

    private AesGcm Aead(byte[] salt) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, keys.Content, 32, salt, "async-open-file"u8.ToArray()), TagSize);

    private static void Nonce(long index, Span<byte> nonce, Span<byte> ad, bool last)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], index);
        BinaryPrimitives.WriteInt64BigEndian(ad, index);
        ad[8] = last ? (byte)1 : (byte)0;
    }

    private sealed class EncryptingStream(ContentCipher cipher, Stream plain, long start, long plainSize, byte[] salt) : Stream
    {
        private readonly AesGcm _aes = cipher.Aead(salt);
        private readonly long _blocks = Blocks(plainSize);
        private readonly byte[] _header = [.. Magic, .. salt];
        private long _position;
        private long _cachedIndex = -1;
        private readonly byte[] _cached = new byte[StoredBlock];
        private int _cachedLength;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => CipherSize(plainSize);
        public override long Position { get => _position; set => _position = Math.Clamp(value, 0, Length); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var total = 0;
            while (buffer.Length > 0 && _position < Length)
            {
                int n;
                if (_position < HeaderSize)
                {
                    n = Math.Min(buffer.Length, HeaderSize - (int)_position);
                    _header.AsSpan((int)_position, n).CopyTo(buffer);
                }
                else
                {
                    var relative = _position - HeaderSize;
                    var index = relative / StoredBlock;
                    var within = (int)(relative % StoredBlock);
                    Load(index);
                    n = Math.Min(buffer.Length, _cachedLength - within);
                    _cached.AsSpan(within, n).CopyTo(buffer);
                }
                buffer = buffer[n..];
                _position += n;
                total += n;
            }
            return total;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(Read(buffer.Span));

        private void Load(long index)
        {
            if (index == _cachedIndex) return;
            var length = (int)Math.Min(BlockSize, plainSize - index * BlockSize);
            var block = new byte[length];
            plain.Position = start + index * BlockSize;
            plain.ReadExactly(block);
            Span<byte> nonce = stackalloc byte[12];
            Span<byte> ad = stackalloc byte[9];
            Nonce(index, nonce, ad, index == _blocks - 1);
            _aes.Encrypt(nonce, block, _cached.AsSpan(0, length), _cached.AsSpan(length, TagSize), ad);
            _cachedLength = length + TagSize;
            _cachedIndex = index;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _aes.Dispose(); plain.Dispose(); }
            base.Dispose(disposing);
        }
    }

    /// <summary>Plaintext from stored blocks starting at block <paramref name="firstBlock"/>; verifies every block it reads.</summary>
    private sealed class DecryptingStream(ContentCipher cipher, Stream inner, byte[] salt, long plainSize, long firstBlock, int skip, long count)
        : Stream
    {
        private readonly AesGcm _aes = cipher.Aead(salt);
        private readonly long _blocks = Blocks(plainSize);
        private readonly byte[] _stored = new byte[StoredBlock];
        private readonly byte[] _plain = new byte[BlockSize];
        private long _index = firstBlock;
        private int _available, _offset, _skip = skip;
        private readonly long _count = count;
        private long _left = count;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _count;
        public override long Position { get => _count - _left; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0) return 0;
            if (_left == 0)
            {
                if (plainSize == 0 && _index == 0) await NextBlockAsync(ct); // an empty file's one block still proves it whole
                return 0;
            }
            if (_offset == _available)
            {
                await NextBlockAsync(ct);
                _offset = Math.Min(_skip, _available);
                _skip = 0;
            }
            var n = (int)Math.Min(Math.Min(buffer.Length, _available - _offset), _left);
            _plain.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            _left -= n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        private async Task NextBlockAsync(CancellationToken ct)
        {
            if (_index >= _blocks) throw new CryptographicException("An encrypted file ends early.");
            var length = (int)Math.Min(BlockSize, plainSize - _index * BlockSize);
            await inner.ReadExactlyAsync(_stored.AsMemory(0, length + TagSize), ct);
            var nonce = new byte[12];
            var ad = new byte[9];
            Nonce(_index, nonce, ad, _index == _blocks - 1);
            _aes.Decrypt(nonce, _stored.AsSpan(0, length), _stored.AsSpan(length, TagSize), _plain.AsSpan(0, length), ad); // throws when tampered
            _available = length;
            _offset = 0;
            _index++;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _aes.Dispose(); inner.Dispose(); }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _aes.Dispose();
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
