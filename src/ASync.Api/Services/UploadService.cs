using ASync.Api.Options;
using System.Buffers;
using System.Security.Cryptography;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Plain;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ASync.Api.Services;

/// <summary>The upload is unknown, expired, finished, or belongs to someone else: the device starts again.</summary>
public class UploadGoneException(string message = "This upload no longer exists; start it again.") : Exception(message);

/// <summary>Another file is at the path of an upload that never replaces one (409).</summary>
public class UploadConflictException() : Exception("Another file is at this path; the app decides about it on its next run.");

/// <summary>The upload would take its owner past a quota (the gateway answers 507 with <c>X-Storage-Error: quota</c>).</summary>
public class QuotaExceededException(string message) : Exception(message);

/// <summary>
/// Resumable uploads through the storage gateway (see <see cref="UploadSession"/>). Each part goes straight to the
/// folder's back-end (<see cref="IPartUploadBackend"/>: an S3 multipart upload, or a hidden file written at offsets) and
/// is acknowledged only once stored and matching its SHA-256; completing makes the file appear at once.
/// </summary>
/// <remarks>
/// A new upload is held to its owner's quota when it starts (its whole size, counted as used from then on, see
/// <see cref="UsageService"/>); continuing an unfinished one is never refused.
/// </remarks>
public class UploadService(IUploadSessionRepository sessions, UploadLimits limits, FolderBackendCache backends, TimeProvider clock,
    ILogger<UploadService> logger, UsageService usage, IMemoryCache cache, IDataProtectionProvider dataProtection,
    FileHashes hashes)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public static UploadSessionDto Dto(UploadSession s) =>
        new(s.Id, s.PartSize, s.PartCount, [.. s.Parts.Select(p => p.Number).Order()]);

    /// <summary>Starts an upload, or returns the device's unfinished one of the same file (same path, size and mtime).</summary>
    public async Task<UploadSession> StartAsync(Folder folder, Guid deviceId, IStorageBackend backend, StartUploadRequest req, CancellationToken ct,
        int? partSize = null, bool byTickets = false)
    {
        var path = StoragePath.Normalize(req.Path);
        if (path.Length == 0) throw new ArgumentException("An upload needs a file path.");
        if (req.Size < 0) throw new ArgumentException("The size cannot be negative.");
        var version = folder.StorageBackend?.UpdatedAt ?? default;

        if (await sessions.FindAsync(folder.Id, deviceId, path) is { } existing)
        {
            if (existing.Size == req.Size && existing.LastModified == req.Mtime && existing.BackendVersion == version)
                return existing;
            // A different file (or the back-end was changed): what was sent so far is of no use.
            await AbortQuietlyAsync(backend, existing);
            await sessions.DeleteAsync(existing.Id);
        }

        if (await usage.CheckUploadAsync(folder, deviceId, path, req.Size) is { } refusal)
            throw new QuotaExceededException(refusal);
        var mtime = req.Mtime is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
        var handle = await PartUploads.For(backend).BeginPartsAsync(path, mtime, ct);
        var session = new UploadSession
        {
            Id = Guid.CreateVersion7(), FolderId = folder.Id, DeviceId = deviceId, Path = path, Size = req.Size, LastModified = req.Mtime,
            PartSize = partSize is { } wanted ? Math.Clamp(wanted, UploadLimits.MinPartSize, UploadLimits.MaxPartSize) : limits.PartSize, ByTickets = byTickets, Handle = handle, BackendVersion = version, CreatedAt = Now, UpdatedAt = Now,
        };
        try
        {
            await sessions.AddAsync(session);
        }
        catch (DbUpdateException)
        {
            // The same device started the same upload twice at once: keep the other one.
            await PartUploads.For(backend).AbortPartsAsync(path, handle, CancellationToken.None);
            if (await sessions.FindAsync(folder.Id, deviceId, path) is { } other) return other;
            throw;
        }
        // Counted when accepted, not when complete: parallel uploads cannot each slip under the quota.
        await usage.RecordAcceptedAsync(folder.Id, req.Size);
        logger.LogInformation(LogEvents.Internal, "Upload {Id} started by device {DeviceId}: {Path} ({Size} bytes in {Parts} parts) for folder {FolderId}",
            session.Id, deviceId, path, req.Size, session.PartCount, folder.Id);
        // Its real name is known only when the device moves it into place (MovedAsync).
        if (IsIncoming(path))
            logger.LogInformation("Device {DeviceId} is uploading a large file ({Size}) to folder {FolderId}.", deviceId, Readable(req.Size), folder.Id);
        return session;
    }

    /// <summary>
    /// Stores part <paramref name="number"/> from <paramref name="body"/> (exactly its length), checked against
    /// <paramref name="sha256"/> when given. Only a stored, matching part is recorded.
    /// </summary>
    public async Task WritePartAsync(Folder folder, Guid deviceId, IStorageBackend backend, Guid id, int number, Stream body, string? sha256,
        CancellationToken ct)
    {
        var session = await OwnedAsync(folder, deviceId, id);
        if (number < 0 || number >= session.PartCount) throw new ArgumentException($"There is no part {number} (0–{session.PartCount - 1}).");
        var length = (int)session.PartLength(number);

        await limits.Parallel.WaitAsync(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            var read = 0;
            while (read < length)
            {
                var n = await body.ReadAsync(buffer.AsMemory(read, length - read), ct);
                if (n == 0) break;
                read += n;
            }
            if (read != length || await body.ReadAsync(new byte[1], ct) != 0)
                throw new ArgumentException($"Part {number} must be exactly {length} bytes.");
            var hash = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, length)));
            if (sha256 is not null && !string.Equals(hash, sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Part {number} arrived damaged (SHA-256 mismatch); send it again.");

            string? token;
            try
            {
                token = await PartUploads.For(backend).WritePartAsync(session.Path, session.Handle, number, (long)number * session.PartSize,
                    new MemoryStream(buffer, 0, length, writable: false), length, ct);
            }
            catch (StorageNotFoundException)
            {
                // The back-end no longer knows the upload (expired, aborted, its staging file removed).
                await sessions.DeleteAsync(session.Id);
                throw new UploadGoneException();
            }
            await sessions.SavePartAsync(new UploadSessionPart
            {
                SessionId = session.Id, Number = number, Size = length, Sha256 = hash, Token = token, CreatedAt = Now,
            }, Now);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            limits.Parallel.Release();
        }
    }

    /// <summary>Puts the file in place (atomically) once every part is there, and forgets the session.</summary>
    /// <summary>Puts the uploaded file in place; returns its path (for the change log).</summary>
    public async Task<string> CompleteAsync(Folder folder, Guid deviceId, IStorageBackend backend, Guid id, CancellationToken ct)
    {
        var session = await OwnedAsync(folder, deviceId, id);
        var parts = session.Parts.OrderBy(p => p.Number).ToList();
        var missing = Enumerable.Range(0, session.PartCount).Except(parts.Select(p => p.Number)).ToList();
        if (missing.Count > 0)
            throw new ArgumentException($"{missing.Count} of {session.PartCount} parts are missing (the first is {missing[0]}).");
        var mtime = session.LastModified is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
        try
        {
            await PartUploads.For(backend).CompletePartsAsync(session.Path, session.Handle,
                [.. parts.Select(p => new UploadedPart(p.Number, (long)p.Number * session.PartSize, p.Size, p.Token))], session.Size, mtime, ct);
        }
        catch (StorageNotFoundException)
        {
            await sessions.DeleteAsync(session.Id);
            throw new UploadGoneException();
        }
        await hashes.WrittenAsync(folder, backend, session.Path, session.Size, ContentHash.OfParts(parts.Select(p => Convert.FromHexString(p.Sha256))), session.PartSize, ct);
        await sessions.DeleteAsync(session.Id);
        logger.LogInformation(LogEvents.Internal, "Upload {Id} by device {DeviceId} completed: {Path} ({Size} bytes) for folder {FolderId}", session.Id, deviceId,
            session.Path, session.Size, session.FolderId);
        if (IsIncoming(session.Path)) cache.Set(Waiting(folder.Id, session.Path), session.Size, TimeSpan.FromHours(1));
        return session.Path;
    }

    /// <summary>One at a time per server: the last two parts of an upload may arrive together, and only one of them puts the file in place.</summary>
    private static readonly SemaphoreSlim Completing = new(1);

    /// <summary>
    /// For an upload with tickets, after a part: puts the file in place once all are there. True when it is there now, also when another
    /// request did it; <see cref="UploadConflictException"/> when a different file took the place: nothing is replaced, the parts go.
    /// </summary>
    public async Task<bool> CompleteIfWholeAsync(Folder folder, Guid deviceId, IStorageBackend backend, Guid id, string path, long size, long mtime,
        CancellationToken ct)
    {
        if (!await sessions.IsWholeAsync(id)) return false;
        await Completing.WaitAsync(ct);
        try
        {
            switch (await ThereAsync(backend, path, size, mtime, ct))
            {
                case true: return true;
                case false:
                    await AbortAsync(folder, deviceId, backend, id);
                    throw new UploadConflictException();
            }
            // Not the request's token: iOS may give up waiting while a storage joins the parts, and asks again with the same part.
            await CompleteAsync(folder, deviceId, backend, id, CancellationToken.None);
            return true;
        }
        finally { Completing.Release(); }
    }

    /// <summary>Whether this very file is at the path (sent before), another one is (false), or none (null).</summary>
    public static async Task<bool?> ThereAsync(IStorageBackend backend, string path, long size, long mtime, CancellationToken ct) =>
        await backend.StatAsync(path, ct) is not { } there ? null
            : there is { IsDirectory: false } && there.Size == size && there.LastModified?.ToUnixTimeMilliseconds() == mtime;

    private static bool IsIncoming(string path) => path.StartsWith(PlainStore.Incoming + "/", StringComparison.Ordinal);

    private static (string, int, string) Waiting(int folderId, string path) => (nameof(UploadService), folderId, path);

    /// <summary>
    /// After a device moved <paramref name="from"/> to <paramref name="to"/>: the last step of storing a file, which is uploaded under
    /// <see cref="PlainStore.Incoming"/> first. For a large one, whose upload the log mentions, it then says which file that was.
    /// </summary>
    public async Task MovedAsync(Folder folder, Guid deviceId, IStorageBackend backend, string from, string to, CancellationToken ct)
    {
        var key = Waiting(folder.Id, StoragePath.Normalize(from));
        if (!cache.TryGetValue(key, out long size)) return;
        cache.Remove(key);
        logger.LogInformation("Device {DeviceId} uploaded {File} ({Size}) to folder {FolderId}.", deviceId,
            await NameAsync(folder, backend, StoragePath.Normalize(to), ct) is { } name ? $"\"{name}\"" : "a large file with an encrypted name", Readable(size), folder.Id);
    }

    /// <summary>The path as its owner knows it: decrypted when the server has the folder's key; null when only the devices do.</summary>
    private async Task<string?> NameAsync(Folder folder, IStorageBackend backend, string path, CancellationToken ct)
    {
        if (folder.Encryption == FolderEncryption.None || folder.Layout != FolderLayout.Open) return path;
        if (!BackupRepositoryService.ServerReadable(folder)) return null;
        try
        {
            return (await BackupRepositoryService.OpenFolderAsync(folder, backend, dataProtection, ct)).Live is Engine.Open.EncryptedTreeBackend live
                ? await live.ToPlainAsync(path, ct)
                : path;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The file is in place; only the log does not know its name.
            logger.LogWarning(LogEvents.Internal, "Could not read the name of an uploaded file in folder {FolderId}: {Message}", folder.Id, e.Message);
            return null;
        }
    }

    private static string Readable(long bytes) => bytes >= 1L << 30
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GB")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} MB");

    public async Task AbortAsync(Folder folder, Guid deviceId, IStorageBackend backend, Guid id)
    {
        var session = await OwnedAsync(folder, deviceId, id);
        await AbortQuietlyAsync(backend, session);
        await sessions.DeleteAsync(session.Id);
    }

    /// <summary>Aborts uploads without a new part for <see cref="UploadLimits.AbandonAfter"/> (on the back-end too). Returns how many.</summary>
    public async Task<int> AbortIdleAsync(CancellationToken ct)
    {
        var idle = await sessions.GetIdleAsync(Now - limits.AbandonAfter);
        var aborted = 0;
        foreach (var session in idle)
        {
            ct.ThrowIfCancellationRequested();
            // The phone's system may wait for Wi-Fi for as long as its tickets are good.
            if (session.ByTickets && session.UpdatedAt > Now - UploadTickets.Lifetime) continue;
            aborted++;
            if (session.Folder?.StorageBackend is not null)
            {
                try
                {
                    await using var backend = await backends.OpenDedicatedAsync(session.Folder);
                    await AbortQuietlyAsync(backend, session);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(LogEvents.Internal, "Could not open the storage of folder {FolderId} to abort upload {Id}: {Message}", session.FolderId, session.Id, e.Message);
                }
            }
            await sessions.DeleteAsync(session.Id);
        }
        return aborted;
    }

    /// <summary>The device's upload that was started for tickets; <see cref="UploadGoneException"/> when there is none.</summary>
    public async Task<UploadSession> TicketSessionAsync(Folder folder, Guid deviceId, Guid id) =>
        await OwnedAsync(folder, deviceId, id) is { ByTickets: true } s ? s : throw new UploadGoneException();

    private async Task<UploadSession> OwnedAsync(Folder folder, Guid deviceId, Guid id) =>
        await sessions.GetAsync(id) is { } s && s.FolderId == folder.Id && s.DeviceId == deviceId
            ? s.BackendVersion == (folder.StorageBackend?.UpdatedAt ?? default) ? s : throw new UploadGoneException("The folder's storage was changed; start the upload again.")
            : throw new UploadGoneException();

    private async Task AbortQuietlyAsync(IStorageBackend backend, UploadSession session)
    {
        try
        {
            await PartUploads.For(backend).AbortPartsAsync(session.Path, session.Handle, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // What is left is found by PlainStore.CleanUpAsync (files) or AbortStalePartsAsync (S3) later.
            logger.LogWarning(LogEvents.Internal, "Could not abort upload {Id} on the storage: {Message}", session.Id, e.Message);
        }
    }
}
