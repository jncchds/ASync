namespace ASync.Engine.Storage;

/// <summary>
/// A back-end that can tell a file's SHA-256 without sending its bytes: the device's gateway (the server reads the file on
/// its side). Comparing a device file with a storage file (adopting a tree that is already there) uses it when it is there,
/// and reads the file otherwise.
/// </summary>
public interface IContentHashing
{
    /// <summary>The file's SHA-256 (32 bytes), or null when it is not there.</summary>
    Task<byte[]?> Sha256Async(string path, CancellationToken ct = default);

    /// <summary>The hash recorded when the file was stored, without reading the file; null when there is none.</summary>
    Task<RecordedHash?> RecordedAsync(string path, CancellationToken ct = default);
}
