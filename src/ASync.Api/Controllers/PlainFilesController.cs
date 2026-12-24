using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// The files of a Mirror/TwoWay folder as they are on the storage: browse, download (files, or directories as a ZIP),
/// earlier versions, the trash, and restores; of an open-layout Backup folder only the current files, read-only. Owner only. See <see cref="PlainFileService"/>.
/// </summary>
[ApiController]
[Route("api/folders/{id:int}/files")]
[Authorize(Roles = Roles.Users)]
public class PlainFilesController(IFolderRepository folders, PlainFileService files, DownloadTickets<PlainDownloadTicket> tickets,
    ILogger<PlainFilesController> logger) : FolderFilesController(folders, logger)
{
    protected override BrowseRefusal? CannotBrowse(Folder folder) => PlainFileService.CannotBrowse(folder);
    protected override string Missing => "That file no longer exists.";
    protected override string Source => "the storage";

    /// <summary><see cref="FolderFilesController.WithFolderAsync"/> for what a Backup folder does not have here: versions, trash, restores.</summary>
    private Task<IActionResult> WithVersionsAsync(int id, Func<Folder, Task<IActionResult>> action, CancellationToken ct) =>
        WithFolderAsync(id, User.UserId(), async folder =>
            PlainFileService.ReadOnly(folder) is { } refusal ? StatusCode(refusal.Status, new { message = refusal.Message }) : await action(folder), ct);

    /// <summary>One directory (<paramref name="path"/> "" = the folder root). <c>.async/</c> is not listed.</summary>
    [HttpGet]
    public Task<IActionResult> List(int id, [FromQuery] string? path, CancellationToken ct) =>
        WithFolderAsync(id, User.UserId(), async folder => Ok(await (await files.OpenAsync(folder, ct)).ListDirectoryAsync(path ?? "", ct)), ct);

    /// <summary>A file's earlier versions, newest first.</summary>
    [HttpGet("history")]
    public Task<IActionResult> History(int id, [FromQuery] string? path, CancellationToken ct) =>
        WithVersionsAsync(id, async folder => Ok(await (await files.OpenAsync(folder, ct)).HistoryAsync(path ?? "", ct)), ct);

    /// <summary>Every file that has earlier versions.</summary>
    [HttpGet("versions")]
    public Task<IActionResult> Versions(int id, CancellationToken ct) =>
        WithVersionsAsync(id, async folder => Ok(await (await files.OpenAsync(folder, ct)).VersionedFilesAsync(ct)), ct);

    /// <summary>Deleted files, grouped by the minute they were deleted, newest first.</summary>
    [HttpGet("trash")]
    public Task<IActionResult> Trash(int id, CancellationToken ct) =>
        WithVersionsAsync(id, async folder => Ok(await (await files.OpenAsync(folder, ct)).TrashAsync(ct)), ct);

    /// <summary>Deletes everything in the trash for good. Needs <c>?confirm=true</c>.</summary>
    [HttpDelete("trash")]
    public Task<IActionResult> EmptyTrash(int id, [FromQuery] bool confirm, CancellationToken ct) =>
        WithVersionsAsync(id, async folder =>
        {
            if (!confirm) return BadRequest(new { message = "Emptying the trash deletes its files for good: confirm it." });
            var deleted = await (await files.OpenAsync(folder, ct)).Store.EmptyTrashAsync(ct);
            logger.LogInformation("User {UserId} emptied the trash of folder {FolderId} ({Files} files).", folder.UserId, folder.Id, deleted);
            return Ok(new PlainEmptyTrashResultDto(deleted));
        }, ct);

    /// <summary>
    /// Restores versions and trashed files. 409 while a device is syncing the folder, and (with
    /// <see cref="PlainRestoreConflict.Refuse"/>) when a trashed file's path is taken now.
    /// </summary>
    [HttpPost("restore")]
    public Task<IActionResult> Restore(int id, [FromBody] PlainRestoreRequest req, CancellationToken ct) =>
        WithVersionsAsync(id, async folder =>
        {
            try
            {
                var result = await files.RestoreAsync(folder, req, ct);
                logger.LogInformation("User {UserId} restored {Count} file(s) in folder {FolderId}.", folder.UserId, result.RestoredTo.Length, folder.Id);
                return Ok(result);
            }
            catch (FolderBusyException e)
            {
                var device = folder.Devices.FirstOrDefault(d => d.DeviceId == e.Holder)?.Device?.Name;
                return Conflict(new
                {
                    message = device is null
                        ? "Another restore of this folder is running. Try again in a moment."
                        : $"{device} is syncing this folder right now. Try again in a moment.",
                    busy = true,
                });
            }
            catch (PlainRestoreConflictException e)
            {
                return Conflict(new PlainRestoreConflictDto(e.Message, e.Conflicts));
            }
        }, ct);

    /// <summary>
    /// A link valid for a few minutes that downloads a file (a current one, a version or a trashed one), or a current
    /// directory as a ZIP, without an Authorization header.
    /// </summary>
    [HttpPost("download-link")]
    public Task<IActionResult> DownloadLink(int id, [FromBody] PlainDownloadLinkRequest req, CancellationToken ct) =>
        WithFolderAsync(id, User.UserId(), folder =>
        {
            if (req.Source != PlainSource.Current && PlainFileService.ReadOnly(folder) is { } refusal)
                return Task.FromResult<IActionResult>(StatusCode(refusal.Status, new { message = refusal.Message }));
            if (req.Zip && req.Source != PlainSource.Current) return Task.FromResult<IActionResult>(BadRequest(new { message = "Only current directories can be downloaded as a ZIP." }));
            PlainBrowser.StoragePathOf(req.Source, req.Path ?? "", req.Stamp); // validates the path and stamp (400)
            return Task.FromResult(Link("/api/file-downloads", tickets.Issue(new PlainDownloadTicket(folder.UserId, folder.Id, req.Source,
                StoragePath.Normalize(req.Path ?? ""), req.Stamp, req.Zip))));
        }, ct);

    /// <summary>Where download links lead. The ticket is the authorization, and the folder's owner is checked again.</summary>
    [HttpGet("/api/file-downloads")]
    [AllowAnonymous]
    public async Task<IActionResult> Download([FromQuery(Name = "t")] string? ticket, CancellationToken ct)
    {
        if ((ticket is null ? null : tickets.Read(ticket)) is not { } grant) return LinkExpired();
        return await WithFolderAsync(grant.FolderId, grant.UserId, async folder =>
        {
            var browser = await files.OpenAsync(folder, ct);
            var path = grant.Path;
            var name = path.Length == 0 ? SafeFileName(folder.Name, "folder") : path[(path.LastIndexOf('/') + 1)..];
            if (grant.Zip) return await SendAsync(folder, $"{name}.zip", "application/zip", null, body => browser.WriteZipAsync(path, body, ct));

            var file = await browser.FindFileAsync(grant.Source, path, grant.Stamp, ct);
            var shown = grant.Source switch
            {
                PlainSource.Version when grant.Stamp is { Length: >= 13 } s => Suffixed(name, $"version {s[..8]}-{s[9..13]}"),
                PlainSource.Trash when grant.Stamp is { Length: >= 13 } s => Suffixed(name, $"deleted {s[..8]}-{s[9..13]}"),
                _ => name,
            };
            return await SendAsync(folder, shown, "application/octet-stream", file.Size, body => browser.CopyFileAsync(file, body, ct));
        }, ct);
    }

    /// <summary><c>report.pdf</c> → <c>report (version 20261114-1203).pdf</c>.</summary>
    private static string Suffixed(string name, string suffix)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? $"{name[..dot]} ({suffix}){name[dot..]}" : $"{name} ({suffix})";
    }
}
