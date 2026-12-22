using System.Security.Cryptography;
using ASync.Api.Auth;
using ASync.Api.Options;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Plain;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// Uploads a phone's system carries out by itself while the app is suspended (iOS: a background URLSession). The app, signed in,
/// asks for a ticket per file; the system then sends each file with its ticket as the only authorization. Only for folders
/// of the open layout, and only for files the storage does not have: nothing is ever replaced this way.
/// </summary>
[ApiController]
public class TicketUploadsController(IFolderRepository folders, IDeviceRepository devices, FolderBackendCache backends, UploadTickets tickets,
    UploadLimits limits, UsageService usage, FolderChangeLog changes, UploadService uploads, FolderLeaseService leases, FileHashes hashes) : ControllerBase
{
    private const long MemoryBufferLimit = 8 * 1024 * 1024;

    [HttpPost("api/sync/folders/{folderId:int}/storage/upload-tickets")]
    [Authorize(Roles = Roles.Device)]
    public async Task<IActionResult> Issue(int folderId, [FromBody] UploadTicketsRequest req)
    {
        if (User.DeviceId() is not Guid deviceId || await folders.GetMembershipAsync(folderId, deviceId) is not { } member) return NotFound();
        if (Refusal(member) is { } refusal) return Conflict(new { message = refusal });
        if (req.Files is not { Count: > 0 and <= UploadTicketsRequest.MaxFiles })
            return BadRequest(new { message = $"Ask for 1 to {UploadTicketsRequest.MaxFiles} files at a time." });
        return await this.GuardAsync(() =>
        {
            var expires = tickets.NewExpiry();
            var issued = new List<string>(req.Files.Count);
            foreach (var f in req.Files)
            {
                var path = StoragePath.Normalize(f.Path);
                if (path.Length == 0 || PlainStore.IsMeta(path)) throw new ArgumentException($"Not a file of the folder: {f.Path}");
                if (f.Size < 0 || f.Size > limits.MaxSinglePut) throw new ArgumentException($"{f.Path} is over {limits.MaxSinglePut / 1024 / 1024} MB: send it in parts.");
                if (f.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)) throw new ArgumentException($"{f.Path}: the SHA-256 is not 64 hex digits.");
                issued.Add(tickets.Issue(new UploadGrant(folderId, deviceId, path, f.Size, f.Mtime, hash.ToLowerInvariant()), expires));
            }
            return Task.FromResult<IActionResult>(Ok(new UploadTicketsDto(issued, expires)));
        });
    }

    /// <summary>
    /// The upload itself. 204: the file is there (also when it already was); 401: the ticket is no longer good; 409: the folder takes
    /// no such uploads now, or another file is at the path; 400: not the content the ticket names.
    /// </summary>
    [HttpPut(UploadTicketsDto.Path)]
    [AllowAnonymous]
    [DisableRequestSizeLimit]
    public async Task<IActionResult> Upload(CancellationToken ct)
    {
        var header = Request.Headers[UploadTicketsDto.Header].FirstOrDefault();
        // The membership goes with the device's access: one removed from the folder, or revoked, has none.
        if (header is null || tickets.Read(header) is not { } grant || !await devices.IsActiveAsync(grant.DeviceId)
            || await folders.GetMembershipAsync(grant.FolderId, grant.DeviceId) is not { Folder: { } folder } member)
            return Unauthorized(new { message = "This upload permission has expired or was taken back." });
        if (Refusal(member) is { } refusal) return Conflict(new { message = refusal });
        if (Request.ContentLength != grant.Size) return BadRequest(new { message = $"The upload must be {grant.Size} bytes." });
        return await this.GuardAsync(async () =>
        {
            // Another device syncs a TwoWay or Mirror folder now: iOS sends the file again in a minute.
            if (leases.IsHeldByOther(folder.Id, grant.DeviceId))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Another device is syncing this folder; try again shortly." });
            var backend = await backends.GetAsync(folder, ct);
            if (grant.UploadId is { } uploadId) return await UploadPartAsync(folder, backend, grant, uploadId, ct);
            if (await ThereAsync(backend, grant, ct) is { } early) return early;
            if (await usage.CheckUploadAsync(folder, grant.DeviceId, grant.Path, grant.Size) is { } over) throw new QuotaExceededException(over);

            await using var buffer = grant.Size <= MemoryBufferLimit
                ? (Stream)new MemoryStream((int)grant.Size)
                : new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[81920];
            for (int read; (read = await Request.Body.ReadAsync(chunk, ct)) > 0;)
            {
                sha.AppendData(chunk, 0, read);
                await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
            }
            if (buffer.Length != grant.Size || Convert.ToHexStringLower(sha.GetHashAndReset()) != grant.Sha256)
                return BadRequest(new { message = "The upload is not the file its permission was given for." });

            // The folder's own run may have stored it while the body came in.
            if (await ThereAsync(backend, grant, ct) is { } meanwhile) return meanwhile;
            buffer.Position = 0;
            await backend.WriteAsync(grant.Path, buffer, DateTimeOffset.FromUnixTimeMilliseconds(grant.Mtime), ct);
            await hashes.WrittenAsync(folder, backend, grant.Path, grant.Size, Convert.FromHexString(grant.Sha256), 0, ct);
            await usage.RecordAcceptedAsync(folder.Id, grant.Size);
            await changes.RecordAsync(folder, grant.DeviceId, grant.Path);
            return NoContent();
        });
    }

    /// <summary>The answer when something is at the path already: done when it is this file (sent twice), else a conflict. Null: the path is free.</summary>
    private async Task<IActionResult?> ThereAsync(IStorageBackend backend, UploadGrant grant, CancellationToken ct) =>
        await UploadService.ThereAsync(backend, grant.Path, grant.Size, grant.Mtime, ct) switch
        {
            null => null,
            true => NoContent(),
            false => Conflict(new { message = new UploadConflictException().Message }),
        };

    // ── Large files, a ticket per part ──

    /// <summary>Starts an upload in parts, or continues the device's upload of the same file. 409: a file is at the path.</summary>
    [HttpPost("api/sync/folders/{folderId:int}/storage/ticket-uploads")]
    [Authorize(Roles = Roles.Device)]
    public Task<IActionResult> Start(int folderId, [FromBody] StartTicketUploadRequest req, CancellationToken ct) => ForMemberAsync(folderId, async (folder, deviceId, backend) =>
    {
        var path = StoragePath.Normalize(req.Path);
        if (path.Length == 0 || PlainStore.IsMeta(path)) throw new ArgumentException($"Not a file of the folder: {req.Path}");
        if (req.Size <= 0) throw new ArgumentException("An upload in parts needs a size.");
        if (await UploadService.ThereAsync(backend, path, req.Size, req.Mtime, ct) is not null) return Conflict(new { message = new UploadConflictException().Message });
        return Ok(UploadService.Dto(await uploads.StartAsync(folder, deviceId, backend, new StartUploadRequest(path, req.Size, req.Mtime), ct, req.PartSize, byTickets: true)));
    }, ct);

    [HttpPost("api/sync/folders/{folderId:int}/storage/ticket-uploads/{uploadId:guid}/tickets")]
    [Authorize(Roles = Roles.Device)]
    public Task<IActionResult> IssueParts(int folderId, Guid uploadId, [FromBody] UploadPartTicketsRequest req, CancellationToken ct) => ForMemberAsync(folderId, async (folder, deviceId, _) =>
    {
        if (req.Parts is not { Count: > 0 and <= UploadTicketsRequest.MaxFiles })
            return BadRequest(new { message = $"Ask for 1 to {UploadTicketsRequest.MaxFiles} parts at a time." });
        var session = await uploads.TicketSessionAsync(folder, deviceId, uploadId);
        var expires = tickets.NewExpiry();
        var issued = new List<string>(req.Parts.Count);
        foreach (var p in req.Parts)
        {
            if (p.Number < 0 || p.Number >= session.PartCount || p.Size != session.PartLength(p.Number)) throw new ArgumentException($"Part {p.Number} is not one of this upload's.");
            if (p.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)) throw new ArgumentException($"Part {p.Number}: the SHA-256 is not 64 hex digits.");
            issued.Add(tickets.Issue(new UploadGrant(folderId, deviceId, session.Path, p.Size, session.LastModified ?? 0, hash.ToLowerInvariant(), uploadId, p.Number, session.Size), expires));
        }
        return Ok(new UploadTicketsDto(issued, expires));
    }, ct);

    /// <summary>Every part is there but the file is not in place yet (the server stopped after the last part).</summary>
    [HttpPost("api/sync/folders/{folderId:int}/storage/ticket-uploads/{uploadId:guid}/complete")]
    [Authorize(Roles = Roles.Device)]
    public Task<IActionResult> Complete(int folderId, Guid uploadId, CancellationToken ct) => ForMemberAsync(folderId, async (folder, deviceId, backend) =>
    {
        var session = await uploads.TicketSessionAsync(folder, deviceId, uploadId);
        return await FinishAsync(folder, deviceId, backend, uploadId, session.Path, session.Size, session.LastModified ?? 0, ct)
            ? NoContent() : BadRequest(new { message = "Parts of this upload are missing." });
    }, ct);

    private async Task<IActionResult> UploadPartAsync(Folder folder, IStorageBackend backend, UploadGrant grant, Guid uploadId, CancellationToken ct)
    {
        try { await uploads.WritePartAsync(folder, grant.DeviceId, backend, uploadId, grant.Part, Request.Body, grant.Sha256, ct); }
        catch (UploadGoneException) when (!ct.IsCancellationRequested)
        {
            // Finished already when iOS sends the last part twice (its answer got lost).
            if (await UploadService.ThereAsync(backend, grant.Path, grant.FileSize, grant.Mtime, ct) == true) return StatusCode(StatusCodes.Status201Created);
            throw;
        }
        return await FinishAsync(folder, grant.DeviceId, backend, uploadId, grant.Path, grant.FileSize, grant.Mtime, ct) ? StatusCode(StatusCodes.Status201Created) : NoContent();
    }

    private async Task<bool> FinishAsync(Folder folder, Guid deviceId, IStorageBackend backend, Guid uploadId, string path, long size, long mtime, CancellationToken ct)
    {
        if (!await uploads.CompleteIfWholeAsync(folder, deviceId, backend, uploadId, path, size, mtime, ct)) return false;
        await changes.RecordAsync(folder, deviceId, path);
        return true;
    }

    private async Task<IActionResult> ForMemberAsync(int folderId, Func<Folder, Guid, IStorageBackend, Task<IActionResult>> action, CancellationToken ct)
    {
        if (User.DeviceId() is not Guid deviceId || await folders.GetMembershipAsync(folderId, deviceId) is not { Folder: { } folder } member) return NotFound();
        if (Refusal(member) is { } refusal) return Conflict(new { message = refusal });
        return await this.GuardAsync(async () => await action(folder, deviceId, await backends.GetAsync(folder, ct)));
    }

    private static string? Refusal(FolderDevice member) => member switch
    {
        { Paused: true } => "The folder is paused on this device.",
        { Folder: not { Layout: FolderLayout.Open } } => "Only folders that keep their files as they are take uploads this way.",
        { Folder.Mode: SyncMode.Mirror, Direction: MirrorDirection.Download } => "This device only downloads this folder.",
        _ when ConversionService.Get(member.Folder) is { Running: true } => "The folder is being converted.",
        _ => null,
    };
}
