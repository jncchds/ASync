using System.Net;
using System.Security.Cryptography;
using ASync.Contracts;
using ASync.Engine.Open;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Sync;

/// <summary>A file of the folder the system uploads (or has uploaded: <paramref name="Done"/>), as the run that handed it over saw it.</summary>
public sealed record HandedUpload(string Path, long Size, long Modified, bool Done);

/// <summary>A local file a run offers to the system: its path in the folder, size and modification time (Unix ms).</summary>
public sealed record OfferedUpload(string Path, long Size, long Modified);

/// <summary>
/// Uploads a run leaves to the phone's system (<see cref="SyncOptions.HandOff"/>), so they go on while the app is suspended: only new
/// files of Backup folders. The run takes what it offers and the system does not take.
/// </summary>
public interface IUploadHandOff
{
    /// <summary>The folder's files the system has now, and those it finished that no run has recorded yet.</summary>
    IReadOnlyCollection<HandedUpload> Current { get; }

    /// <summary>Offers files in order; returns the paths taken. Never throws for a file or a server that does not allow it.</summary>
    Task<IReadOnlyCollection<string>> OfferAsync(IReadOnlyList<OfferedUpload> files, Func<string, Stream> open, CancellationToken ct);

    /// <summary>The sync state has these finished uploads now.</summary>
    void Recorded(IReadOnlyCollection<string> paths);
}

/// <summary>An upload for the system: which file of which folder, and the body as it is stored, in a file of its own.</summary>
/// <param name="Size">The file's size as this device has it (an encrypted folder's body is larger: <paramref name="BodySize"/>).</param>
/// <param name="UnmeteredOnly">The folder runs on Wi-Fi only: the system must wait for it.</param>
public sealed record SystemUpload(int FolderId, string Path, long Size, long Modified, string Body, long BodySize, Uri Url, string Ticket, bool UnmeteredOnly);

/// <summary>
/// The platform's side (iOS: a background URLSession): takes uploads, remembers them across restarts, deletes their bodies. Null on
/// platforms whose background work is not cut short. Safe to use from several threads.
/// </summary>
public interface ISystemUploads
{
    /// <summary>Where bodies are written before <see cref="Enqueue"/> (which takes the file over).</summary>
    string SpoolDirectory { get; }

    /// <summary>How many more files and bytes may be handed over now (0: none).</summary>
    (int Files, long Bytes) Room();

    IReadOnlyCollection<HandedUpload> Of(int folderId);

    /// <summary>Hands one upload to the system; false when it did not take it (its body is then deleted).</summary>
    bool Enqueue(SystemUpload upload);

    void Recorded(int folderId, IReadOnlyCollection<string> paths);

    /// <summary>Takes back what the system has not sent yet, of one folder or of all (null).</summary>
    void Cancel(int? folderId);
}

/// <summary>
/// Hands a run's new files to the system: each is written to a file as it will be stored (encrypted for an encrypted folder), the
/// server gives a ticket that allows exactly that upload (<see cref="UploadTicketsRequest"/>), and the system gets both. A few files
/// per request, the first alone, so something is on its way within the first seconds of a short background run.
/// </summary>
public sealed class GatewayHandOff(AsyncApiClient api, int folderId, OpenFolder open, ISystemUploads system, bool unmeteredOnly) : IUploadHandOff
{
    /// <summary>The server's default limit for one request; larger files go in parts, which only the app can send.</summary>
    public const long MaxFile = 256L * 1024 * 1024;

    private const int MaxBatch = 8;
    private const long MaxBatchBytes = 32L * 1024 * 1024;

    /// <summary>The server has no upload tickets (older than 1.9).</summary>
    public bool Unsupported { get; private set; }

    public IReadOnlyCollection<HandedUpload> Current => system.Of(folderId);

    public void Recorded(IReadOnlyCollection<string> paths) => system.Recorded(folderId, paths);

    private sealed record Spooled(OfferedUpload File, string StoredPath, string Body, long BodySize, string Sha256);

    public async Task<IReadOnlyCollection<string>> OfferAsync(IReadOnlyList<OfferedUpload> files, Func<string, Stream> read, CancellationToken ct)
    {
        var taken = new List<string>();
        var batch = new List<Spooled>();
        var limit = 1;
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var (roomFiles, roomBytes) = system.Room();
                if (roomFiles <= batch.Count || roomBytes <= batch.Sum(b => b.BodySize)) break;
                if (file.Size > MaxFile || file.Size > roomBytes - batch.Sum(b => b.BodySize)) continue;
                if (await SpoolAsync(file, read, ct) is not { } spooled) continue;
                batch.Add(spooled);
                if (batch.Count < limit && batch.Sum(b => b.BodySize) < MaxBatchBytes) continue;
                if (!await SendAsync(batch, taken, ct)) return taken;
                limit = Math.Min(MaxBatch, limit * 2);
            }
            if (batch.Count > 0) await SendAsync(batch, taken, ct);
            return taken;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or ApiException and not DeviceRevokedException)
        {
            // No room on the phone, an older server, the network gone: the run does the uploads itself (and reports what is wrong).
            Unsupported = e is ApiException { Status: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed };
            return taken;
        }
        finally
        {
            foreach (var left in batch) Delete(left.Body);
        }
    }

    /// <summary>Gets the batch's tickets and hands it over; empties it. False: the system takes no more.</summary>
    private async Task<bool> SendAsync(List<Spooled> batch, List<string> taken, CancellationToken ct)
    {
        var tickets = await api.GetUploadTicketsAsync(folderId,
            new UploadTicketsRequest([.. batch.Select(b => new UploadTicketFile(b.StoredPath, b.BodySize, b.File.Modified, b.Sha256))]), ct);
        if (tickets.Tickets.Count != batch.Count) return false;
        var url = new Uri(api.Server, UploadTicketsDto.Path);
        for (var i = 0; batch.Count > 0; i++)
        {
            var b = batch[0];
            if (!system.Enqueue(new SystemUpload(folderId, b.File.Path, b.File.Size, b.File.Modified, b.Body, b.BodySize, url, tickets.Tickets[i], unmeteredOnly)))
                return false;
            batch.RemoveAt(0); // the system has its body now
            taken.Add(b.File.Path);
        }
        return true;
    }

    /// <summary>The body in a file, with its hash; null when the file cannot be read now or is not the one the run saw (the run then says so).</summary>
    private async Task<Spooled?> SpoolAsync(OfferedUpload file, Func<string, Stream> read, CancellationToken ct)
    {
        Directory.CreateDirectory(system.SpoolDirectory);
        var plain = Path.Combine(system.SpoolDirectory, $"{Guid.NewGuid():N}.plain");
        var body = Path.ChangeExtension(plain, ".body");
        var keep = false;
        try
        {
            string hash;
            try
            {
                await using var source = read(file.Path);
                hash = await CopyAsync(source, plain, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && !IsFull(e)) { return null; }
            if (new FileInfo(plain).Length != file.Size) return null;

            var stored = file.Path;
            if (open.Live is EncryptedTreeBackend tree)
            {
                stored = await tree.ToStoredAsync(file.Path, create: true, ct);
                await using var content = new FileStream(plain, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                var (encrypted, _) = await tree.Content.EncryptAsync(content, ct);
                await using (encrypted) hash = await CopyAsync(encrypted, body, ct);
            }
            else File.Move(plain, body);
            keep = true;
            return new Spooled(file, StoragePath.Normalize(stored), body, new FileInfo(body).Length, hash);
        }
        finally
        {
            Delete(plain);
            if (!keep) Delete(body);
        }
    }

    /// <summary>ENOSPC, or Windows's ERROR_DISK_FULL: trying the next file makes no sense.</summary>
    private static bool IsFull(Exception e) => e is IOException io && (io.HResult & 0xFFFF) is 28 or 112;

    private static async Task<string> CopyAsync(Stream source, string path, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 18];
        for (int read; (read = await source.ReadAsync(buffer, ct)) > 0;)
        {
            sha.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
