using System.Net;
using System.Security.Cryptography;
using ASync.Contracts;
using ASync.Engine.Open;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Sync;

/// <summary>A file of the folder the system uploads (or has uploaded: <paramref name="Done"/>), as the run that handed it over saw it.</summary>
/// <param name="Parts">It goes in parts: more of them can be queued when there is room.</param>
public sealed record HandedUpload(string Path, long Size, long Modified, bool Done, bool Parts = false);

/// <summary>A local file a run offers to the system: its path in the folder, size and modification time (Unix ms).</summary>
public sealed record OfferedUpload(string Path, long Size, long Modified);

/// <summary>
/// Uploads a run leaves to the phone's system (<see cref="SyncOptions.HandOff"/>), so they go on while the app is suspended: only new
/// files of folders this device uploads. The run takes what it offers and the system does not take.
/// </summary>
public interface IUploadHandOff
{
    /// <summary>The folder's files the system has now, and those it finished that no run has recorded yet.</summary>
    IReadOnlyCollection<HandedUpload> Current { get; }

    /// <summary>Whether offering more is worth it now (the system finished some meanwhile).</summary>
    bool HasRoom { get; }

    /// <summary>Offers files in order; returns the paths taken. Never throws for a file or a server that does not allow it.</summary>
    Task<IReadOnlyCollection<string>> OfferAsync(IReadOnlyList<OfferedUpload> files, Func<string, Stream> open, CancellationToken ct);

    /// <summary>
    /// Of what the last offer took: files it only keeps for the system, which has no room for them yet. The run leaves them alone, and
    /// they are offered again.
    /// </summary>
    IReadOnlyCollection<string> Waiting => [];

    /// <summary>The sync state has these finished uploads now.</summary>
    void Recorded(IReadOnlyCollection<string> paths);
}

/// <summary>An upload for the system: which file of which folder, and the body as it is stored, in a file of its own.</summary>
/// <param name="Size">The file's size as this device has it (an encrypted folder's body is larger: <paramref name="BodySize"/>).</param>
/// <param name="Part">The body is this part of the file, not all of it.</param>
/// <param name="UnmeteredOnly">The folder runs on Wi-Fi only: the system must wait for it.</param>
public sealed record SystemUpload(int FolderId, string Path, long Size, long Modified, string Body, long BodySize, Uri Url, string Ticket, bool UnmeteredOnly, int? Part = null);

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

    /// <summary>So much room that a run going on may hand over more.</summary>
    bool HasRoom { get; }

    /// <summary>Whether the system has uploads now, so that room will come.</summary>
    bool IsBusy { get; }

    /// <summary>Uploads were refused again and again: the runs do them for a while.</summary>
    bool IsPaused { get; }

    IReadOnlyCollection<HandedUpload> Of(int folderId);

    /// <summary>The parts of this version of a file the system has now.</summary>
    IReadOnlyCollection<int> PartsOf(int folderId, OfferedUpload file);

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
public sealed class GatewayHandOff(AsyncApiClient api, int folderId, IStorageBackend live, ISystemUploads system, bool unmeteredOnly) : IUploadHandOff
{
    /// <summary>The server's default limit for one request: what a server without part tickets (before 1.10) takes this way.</summary>
    public const long MaxFile = 256L * 1024 * 1024;

    /// <summary>
    /// Larger files go in parts: the phone then needs space for the queued parts only, whatever the size of the file, and a broken-off
    /// transfer costs one part. Not smaller ones: iOS is made for few large transfers and holds back apps with very many.
    /// </summary>
    public long PartsAbove { get; init; } = 64L * 1024 * 1024;

    /// <summary>The size of a part asked for (a constant of the upload once it is started).</summary>
    public int PartSize { get; init; } = 32 * 1024 * 1024;

    private bool _noParts;

    private const int MaxBatch = 8;
    private const long MaxBatchBytes = 32L * 1024 * 1024;

    /// <summary>The server has no upload tickets (older than 1.9).</summary>
    public bool Unsupported { get; private set; }

    public bool HasRoom => !Unsupported && system.HasRoom;

    public IReadOnlyCollection<HandedUpload> Current => system.Of(folderId);

    public void Recorded(IReadOnlyCollection<string> paths) => system.Recorded(folderId, paths);

    public IReadOnlyCollection<string> Waiting { get; private set; } = [];

    private sealed record Spooled(OfferedUpload File, string StoredPath, string Body, long BodySize, string Sha256);

    /// <summary>A file's content as it is on this device, copied to a file of its own.</summary>
    private sealed record Plain(string Path, string Sha256);

    /// <summary>
    /// So many files are read at once: a phone's photo library takes a while for each, and one that the cloud has to send first does not hold up
    /// the others.
    /// </summary>
    private const int ReadAhead = 4;

    /// <summary>
    /// After so many files that there was no room for, the offer ends: with a little room left, going through all of a large library for
    /// something that fits would take the rest of a short background run.
    /// </summary>
    private const int MaxWithoutRoom = 50;

    public async Task<IReadOnlyCollection<string>> OfferAsync(IReadOnlyList<OfferedUpload> files, Func<string, Stream> read, CancellationToken ct)
    {
        var taken = new List<string>();
        var waiting = new List<string>();
        Waiting = waiting;
        var batch = new List<Spooled>();
        var reading = new List<(OfferedUpload File, Task<Plain?> Content)>();
        var limit = 1;
        var withoutRoom = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long Reserved() => batch.Sum(b => b.BodySize) + reading.Sum(r => r.File.Size);

        // The next file that is read, the first of them when there are several. False: the system takes no more.
        async Task<bool> TakeReadAsync()
        {
            await Task.WhenAny(reading.Select(r => r.Content));
            var i = reading.FindIndex(r => r.Content.IsCompleted);
            var (file, content) = reading[i];
            reading.RemoveAt(i);
            if (await content is not { } plain) return true;
            batch.Add(await StoreAsync(file, plain, ct));
            if (batch.Count < limit && batch.Sum(b => b.BodySize) < MaxBatchBytes) return true;
            if (!await SendAsync(batch, taken, ct)) return false;
            limit = Math.Min(MaxBatch, limit * 2);
            return true;
        }

        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (withoutRoom >= MaxWithoutRoom) break;
                var (roomFiles, roomBytes) = system.Room();
                if (file.Size > PartsAbove && !_noParts)
                {
                    if (roomFiles <= batch.Count + reading.Count || roomBytes - Reserved() < Math.Min(PartSize, file.Size))
                    {
                        // No room for a part. The server is not asked: there may be hundreds of such files.
                        withoutRoom++;
                        if (system.PartsOf(folderId, file).Count > 0) taken.Add(file.Path); // the system's already, or a run would send all of it again
                        else if (!system.IsPaused && (system.IsBusy || Reserved() > 0))
                        {
                            taken.Add(file.Path);
                            waiting.Add(file.Path);
                        }
                        continue; // else nothing is on its way that would make room: the run has to do it
                    }
                    while (reading.Count > 0)
                        if (!await TakeReadAsync()) return taken;
                    if (batch.Count > 0 && !await SendAsync(batch, taken, ct)) return taken;
                    if (await OfferPartsAsync(file, read, last: ReferenceEquals(file, files[^1]), ct)) taken.Add(file.Path);
                    if (!_noParts) continue;
                    (roomFiles, roomBytes) = system.Room();
                }
                if (roomFiles <= batch.Count + reading.Count || roomBytes <= Reserved()) break;
                if (file.Size > MaxFile) continue;
                if (file.Size > roomBytes - Reserved())
                {
                    withoutRoom++;
                    continue;
                }
                reading.Add((file, Task.Run(() => ReadAsync(file, read, stop.Token), CancellationToken.None)));
                // The first one alone, so that something is on its way at once.
                while (reading.Count >= Math.Min(ReadAhead, limit))
                    if (!await TakeReadAsync()) return taken;
            }
            while (reading.Count > 0)
            {
                // What is ready does not wait for the last ones, which may take long.
                if (batch.Count > 0 && !reading.Any(r => r.Content.IsCompleted) && !await SendAsync(batch, taken, ct)) return taken;
                if (!await TakeReadAsync()) return taken;
            }
            if (batch.Count > 0) await SendAsync(batch, taken, ct);
            return taken;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or ApiException and not DeviceRevokedException)
        {
            // No room on the phone, an older server, the network gone: the run does the uploads itself (and reports what is wrong).
            Unsupported |= e is ApiException { Status: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed };
            return taken;
        }
        finally
        {
            foreach (var left in batch) Delete(left.Body);
            await stop.CancelAsync();
            var dropped = reading.Select(r => DropAsync(r.Content)).ToArray();
            // Not longer: iOS waits for the run to stop. A read that hangs deletes its file when it ends, or the sweep at the next start does.
            if (dropped.Length > 0) await Task.WhenAny(Task.WhenAll(dropped), Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
        }
    }

    private static async Task DropAsync(Task<Plain?> content)
    {
        try { if (await content is { } plain) Delete(plain.Path); }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Queues parts of a large file, as many as there is room for (half of it at most, so that a long video does not hold up the photos
    /// after it; all of it when none come after it, <paramref name="last"/>). True when the file is the system's now: also when its parts have to wait for room, or a run would send all of it again.
    /// </summary>
    private async Task<bool> OfferPartsAsync(OfferedUpload file, Func<string, Stream> read, bool last, CancellationToken ct)
    {
        var queued = system.PartsOf(folderId, file);
        var (roomFiles, roomBytes) = system.Room();
        // No room and nothing on its way that would make some: the run has to do it.
        if (roomFiles == 0) return queued.Count > 0 || !system.IsPaused && system.IsBusy;

        var tree = live as EncryptedTreeBackend;
        var stored = StoragePath.Normalize(tree is null ? file.Path : await tree.ToStoredAsync(file.Path, create: true, ct));
        var size = tree is null ? file.Size : ContentCipher.CipherSize(file.Size);
        UploadSessionDto upload;
        try { upload = await api.StartTicketUploadAsync(folderId, new StartTicketUploadRequest(stored, size, file.Modified, PartSize), ct); }
        catch (ApiException e) when (e.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            _noParts = true; // a server before 1.10
            return false;
        }
        // It arrived since the run looked at the storage, or another file did: the next run sees it there and compares.
        catch (ApiException e) when (e.Status == HttpStatusCode.Conflict) { return true; }
        var missing = Enumerable.Range(0, upload.PartCount).Except(upload.ReceivedParts).Except(queued).ToList();
        if (missing.Count == 0)
        {
            if (queued.Count == 0) await api.CompleteTicketUploadAsync(folderId, upload.Id, ct); // the server stopped right before it did
            return true; // the next run finds the file on the storage
        }
        var room = (int)Math.Min(roomFiles, Math.Max(1, roomBytes / (last ? 1 : 2) / upload.PartSize));
        if (roomBytes < Math.Min(upload.PartSize, size)) return queued.Count > 0 || system.IsBusy;

        Directory.CreateDirectory(system.SpoolDirectory);
        var url = new Uri(api.Server, UploadTicketsDto.Path);
        var added = 0;
        try
        {
            await using var source = tree is null ? new ForwardStream(read(file.Path)) : await tree.Content.EncryptAsync(() => read(file.Path), file.Size, ct);
            foreach (var number in missing.Take(room))
            {
                var length = Math.Min(upload.PartSize, size - (long)number * upload.PartSize);
                var body = Path.Combine(system.SpoolDirectory, $"{Guid.NewGuid():N}.body");
                var kept = false;
                try
                {
                    source.Position = (long)number * upload.PartSize;
                    var hash = await CopyAsync(source, body, ct, length);
                    if (new FileInfo(body).Length != length) return queued.Count + added > 0; // not the file the run saw any more
                    var ticket = await api.GetPartTicketsAsync(folderId, upload.Id, new UploadPartTicketsRequest([new UploadPartTicket(number, length, hash)]), ct);
                    kept = system.Enqueue(new SystemUpload(folderId, file.Path, file.Size, file.Modified, body, length, url, ticket.Tickets.Single(), unmeteredOnly, number));
                    if (!kept) break;
                    added++;
                }
                finally { if (!kept) Delete(body); }
            }
        }
        // The file cannot be read now (only in iCloud, say), or shrank: the run says so.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && !IsFull(e)) { return queued.Count + added > 0; }
        return queued.Count + added > 0;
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

    /// <summary>The content in a file, with its hash; null when the file cannot be read now or is not the one the run saw (the run then says so).</summary>
    private async Task<Plain?> ReadAsync(OfferedUpload file, Func<string, Stream> read, CancellationToken ct)
    {
        Directory.CreateDirectory(system.SpoolDirectory);
        var plain = Path.Combine(system.SpoolDirectory, $"{Guid.NewGuid():N}.plain");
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
            keep = new FileInfo(plain).Length == file.Size;
            return keep ? new Plain(plain, hash) : null;
        }
        finally
        {
            if (!keep) Delete(plain);
        }
    }

    /// <summary>The body as it will be stored: encrypted for an encrypted folder. The plain file is gone afterwards.</summary>
    private async Task<Spooled> StoreAsync(OfferedUpload file, Plain plain, CancellationToken ct)
    {
        var body = Path.ChangeExtension(plain.Path, ".body");
        var keep = false;
        try
        {
            var (stored, hash) = (file.Path, plain.Sha256);
            if (live is EncryptedTreeBackend tree)
            {
                stored = await tree.ToStoredAsync(file.Path, create: true, ct);
                await using var content = new FileStream(plain.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                var (encrypted, _) = await tree.Content.EncryptAsync(content, ct);
                await using (encrypted) hash = await CopyAsync(encrypted, body, ct);
            }
            else File.Move(plain.Path, body);
            keep = true;
            return new Spooled(file, StoragePath.Normalize(stored), body, new FileInfo(body).Length, hash);
        }
        finally
        {
            Delete(plain.Path);
            if (!keep) Delete(body);
        }
    }

    /// <summary>ENOSPC, or Windows's ERROR_DISK_FULL: trying the next file makes no sense.</summary>
    private static bool IsFull(Exception e) => e is IOException io && (io.HResult & 0xFFFF) is 28 or 112;

    private static async Task<string> CopyAsync(Stream source, string path, CancellationToken ct, long length = long.MaxValue)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 18];
        for (int read; (read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), ct)) > 0; length -= read)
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
