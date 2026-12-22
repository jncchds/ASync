using System.Globalization;
using System.Security.Cryptography;

namespace ASync.Engine.Storage;

/// <summary>
/// SHA-256 of a file, or for one uploaded in parts the SHA-256 of its parts' hashes one after the other: known from the parts
/// without reading the file again.
/// </summary>
public static class ContentHash
{
    /// <param name="partSize">0: the whole file's hash.</param>
    /// <param name="also">Fed every byte too (a second hash from the same read).</param>
    public static async Task<byte[]> ComputeAsync(Stream content, int partSize = 0, IncrementalHash? also = null, CancellationToken ct = default)
    {
        using var current = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var parts = partSize > 0 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var buffer = new byte[81920];
        long left = partSize;
        var any = false;
        int read;
        while ((read = await content.ReadAsync(parts is null ? buffer : buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct)) > 0)
        {
            any = true;
            current.AppendData(buffer, 0, read);
            also?.AppendData(buffer, 0, read);
            if (parts is null || (left -= read) > 0) continue;
            parts.AppendData(current.GetHashAndReset());
            left = partSize;
            any = false;
        }
        if (parts is null) return current.GetHashAndReset();
        if (any) parts.AppendData(current.GetHashAndReset());
        return parts.GetHashAndReset();
    }

    /// <summary>The same from the parts' hashes, in order.</summary>
    public static byte[] OfParts(IEnumerable<byte[]> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in parts) hash.AppendData(p);
        return hash.GetHashAndReset();
    }
}

/// <summary>What the server recorded for a file, sent with its content: the version it is of (size, time) and its <see cref="ContentHash"/>.</summary>
public sealed record RecordedHash(string Sha256, long Size, long Modified, int PartSize)
{
    public const string Header = "X-File-SHA256";

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Sha256};{Size};{Modified};{PartSize}");

    /// <summary>Null when the header is missing or not understood.</summary>
    public static RecordedHash? Parse(string? header) =>
        header?.Split(';') is [{ Length: 64 } sha, var s, var m, var p]
        && long.TryParse(s, CultureInfo.InvariantCulture, out var size) && long.TryParse(m, CultureInfo.InvariantCulture, out var modified)
        && int.TryParse(p, CultureInfo.InvariantCulture, out var part) && part >= 0
            ? new RecordedHash(sha, size, modified, part) : null;
}

/// <summary>A read's stream that knows the hash recorded for the whole file (the gateway's).</summary>
public interface IHasRecordedHash
{
    RecordedHash? Recorded { get; }
}
