using System.Security.Cryptography;
using ASync.Engine.Crypto;

namespace ASync.Engine.Open;

/// <summary>
/// The keys of an open-layout folder's live tree, derived from the history store's <see cref="RepositoryKeys"/> with
/// HKDF-SHA256 (one set of keys per folder: whatever opens the history store opens the tree).
/// </summary>
public sealed class OpenKeys
{
    /// <summary>File ids (HMAC-SHA256 of a file's plaintext): the history store's id key itself.</summary>
    public byte[] FileId { get; }
    public byte[] NameMac { get; }
    public byte[] NameEnc { get; }
    public byte[] Content { get; }
    public byte[] Salt { get; }

    public OpenKeys(RepositoryKeys keys)
    {
        FileId = keys.IdKey;
        NameMac = Derive(keys.IdKey, "async-open-name-mac");
        NameEnc = Derive(keys.EncryptionKey, "async-open-name-enc");
        Content = Derive(keys.EncryptionKey, "async-open-content");
        Salt = Derive(keys.IdKey, "async-open-salt");
    }

    private static byte[] Derive(byte[] key, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, RepositoryKeys.KeySize, salt: [], info: System.Text.Encoding.ASCII.GetBytes(info));
}

/// <summary>
/// A file id: HMAC-SHA256(id key, the whole plaintext) in lowercase hex. Snapshots of open-layout folders refer to file
/// content by it, and the history store keeps replaced content under it.
/// </summary>
public static class FileId
{
    public static async Task<string> ComputeAsync(byte[] idKey, Stream content, CancellationToken ct = default)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, idKey);
        var buffer = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(buffer, ct)) > 0) hmac.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(hmac.GetHashAndReset());
    }

    public static bool IsValid(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigitLower);
}
