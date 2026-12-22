namespace ASync.Core.Models;

/// <summary>
/// The SHA-256 a stored file had when it arrived (or, for a file that was there before, when a check first read it): what the
/// scheduled check and downloads compare the storage's bytes with. Of the bytes as stored, so an encrypted file's is its ciphertext's
/// and the server needs no key.
/// </summary>
public class FileHash
{
    public int FolderId { get; set; }
    /// <summary>SHA-256 of <see cref="Path"/> in UTF-8: the key, as a path may be longer than an index takes.</summary>
    public byte[] PathKey { get; set; } = [];
    /// <summary>The path on the storage, in the folder.</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    /// <summary>The modification time the storage gave the file (Unix milliseconds); null when not known. Another time: changed outside ASync.</summary>
    public long? Modified { get; set; }
    /// <summary>The hash; with <see cref="PartSize"/>, of the hashes of its parts one after the other.</summary>
    public byte[] Sha256 { get; set; } = [];
    /// <summary>0: <see cref="Sha256"/> is the whole file's. Else the size of the parts it was uploaded in.</summary>
    public int PartSize { get; set; }
    public DateTime RecordedAt { get; set; }
    /// <summary>When a check last read the file and found it right.</summary>
    public DateTime? CheckedAt { get; set; }
    /// <summary>The last check found other content under the same modification time.</summary>
    public bool Damaged { get; set; }

    public static byte[] KeyOf(string path) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path));
}
