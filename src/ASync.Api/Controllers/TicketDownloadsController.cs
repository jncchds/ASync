using ASync.Api.Auth;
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
/// Downloads a phone's system carries out by itself while the app is suspended, the counterpart of <see cref="TicketUploadsController"/>:
/// a ticket allows one device to read one range of one version of a file, as it is stored.
/// </summary>
[ApiController]
public class TicketDownloadsController(IFolderRepository folders, IDeviceRepository devices, FolderBackendCache backends, DownloadTickets tickets) : ControllerBase
{
    [HttpPost("api/sync/folders/{folderId:int}/storage/download-tickets")]
    [Authorize(Roles = Roles.Device)]
    public async Task<IActionResult> Issue(int folderId, [FromBody] DownloadTicketsRequest req)
    {
        if (User.DeviceId() is not Guid deviceId || await folders.GetMembershipAsync(folderId, deviceId) is not { } member) return NotFound();
        if (Refusal(member) is { } refusal) return Conflict(new { message = refusal });
        if (req.Files is not { Count: > 0 and <= DownloadTicketsRequest.MaxFiles })
            return BadRequest(new { message = $"Ask for 1 to {DownloadTicketsRequest.MaxFiles} ranges at a time." });
        return await this.GuardAsync(() =>
        {
            var expires = tickets.NewExpiry();
            var issued = new List<string>(req.Files.Count);
            foreach (var f in req.Files)
            {
                var path = StoragePath.Normalize(f.Path);
                if (path.Length == 0 || PlainStore.IsMeta(path)) throw new ArgumentException($"Not a file of the folder: {f.Path}");
                if (f.Offset < 0 || f.Length <= 0 || f.Length > f.Size - f.Offset) throw new ArgumentException($"{f.Path}: not a range of the file.");
                issued.Add(tickets.Issue(new DownloadGrant(folderId, deviceId, path, f.Size, f.Mtime, f.Offset, f.Length), expires));
            }
            return Task.FromResult<IActionResult>(Ok(new DownloadTicketsDto(issued, expires)));
        });
    }

    /// <summary>The range, always whole (200). 401: the ticket is no longer good; 404, 409: the file is gone, or another version is there.</summary>
    [HttpGet(DownloadTicketsDto.Path)]
    [AllowAnonymous]
    public async Task<IActionResult> Download(CancellationToken ct)
    {
        var header = Request.Headers[DownloadTicketsDto.Header].FirstOrDefault();
        if (header is null || tickets.Read(header) is not { } grant || !await devices.IsActiveAsync(grant.DeviceId)
            || await folders.GetMembershipAsync(grant.FolderId, grant.DeviceId) is not { Folder: { } folder } member)
            return Unauthorized(new { message = "This download permission has expired or was taken back." });
        if (Refusal(member) is { } refusal) return Conflict(new { message = refusal });
        return await this.GuardAsync(async () =>
        {
            var backend = await backends.GetAsync(folder, ct);
            if (await backend.StatAsync(grant.Path, ct) is not { IsDirectory: false } there) return NotFound(new { message = "The file is not there any more." });
            if (there.Size != grant.Size || (there.LastModified?.ToUnixTimeMilliseconds() ?? 0) != grant.Mtime) return Conflict(new { message = "The file has changed." });
            Response.Headers.CacheControl = "no-store";
            var stream = await backend.OpenReadAsync(grant.Path, grant.Offset, grant.Length, ct);
            Response.ContentLength = grant.Length;
            return new FileStreamResult(stream, "application/octet-stream") { EnableRangeProcessing = false };
        });
    }

    private static string? Refusal(FolderDevice member) => member switch
    {
        { Paused: true } => "The folder is paused on this device.",
        { Folder: not { Layout: FolderLayout.Open } } => "Only folders that keep their files as they are allow downloads this way.",
        _ when ConversionService.Get(member.Folder) is { Running: true } => "The folder is being converted.",
        _ => null,
    };
}
