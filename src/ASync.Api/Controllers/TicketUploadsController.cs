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
/// asks for a ticket per file; the system then sends each file with its ticket as the only authorization. Only for Backup folders
/// of the open layout, and only for files the storage does not have: nothing is ever replaced this way.
/// </summary>
[ApiController]
public class TicketUploadsController(IFolderRepository folders, IDeviceRepository devices, FolderBackendCache backends, UploadTickets tickets,
    UploadLimits limits, UsageService usage, FolderChangeLog changes) : ControllerBase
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
            var backend = await backends.GetAsync(folder, ct);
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
            await usage.RecordAcceptedAsync(folder.Id, grant.Size);
            await changes.RecordAsync(folder, grant.DeviceId, grant.Path);
            return NoContent();
        });
    }

    /// <summary>The answer when something is at the path already: done when it is this file (sent twice), else a conflict. Null: the path is free.</summary>
    private async Task<IActionResult?> ThereAsync(IStorageBackend backend, UploadGrant grant, CancellationToken ct)
    {
        if (await backend.StatAsync(grant.Path, ct) is not { } there) return null;
        return there is { IsDirectory: false } && there.Size == grant.Size && there.LastModified?.ToUnixTimeMilliseconds() == grant.Mtime
            ? NoContent()
            : Conflict(new { message = "Another file is at this path; the app decides about it on its next run." });
    }

    private static string? Refusal(FolderDevice member) => member switch
    {
        { Paused: true } => "The folder is paused on this device.",
        { Folder: not { Mode: SyncMode.Backup, Layout: FolderLayout.Open } } => "Only Backup folders that keep their files as they are take uploads this way.",
        _ when ConversionService.Get(member.Folder) is { Running: true } => "The folder is being converted.",
        _ => null,
    };
}
