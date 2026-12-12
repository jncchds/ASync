using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// Browsing and downloading a Backup folder's snapshots in the web UI, for Transport-encrypted folders (the server
/// opens them with its key). End-to-end folders answer 409: restore them with a device. See <see cref="SnapshotService"/>.
/// </summary>
[ApiController]
[Route("api/folders/{id:int}/snapshots")]
[Authorize(Roles = Roles.Users)]
public class SnapshotsController(IFolderRepository folders, IDeviceRepository devices, BackupRepositoryService repositories, SnapshotService snapshots,
    DownloadTickets<SnapshotDownloadTicket> tickets, ILogger<SnapshotsController> logger) : FolderFilesController(folders, logger)
{
    protected override BrowseRefusal? CannotBrowse(Folder folder) => SnapshotService.CannotBrowse(folder);
    protected override string Missing => "No such snapshot.";
    protected override string Source => "the backup repository";

    /// <summary>The folder's snapshots, newest first.</summary>
    [HttpGet]
    public Task<IActionResult> List(int id, CancellationToken ct) => WithFolderAsync(id, User.UserId(), async folder =>
    {
        var list = await snapshots.ReadAsync(folder, b => repositories.OpenHistoryAsync(folder, b, ct), null, b => b.Repository.ListSnapshotsAsync(ct), ct);
        var names = (await devices.GetForUserAsync(folder.UserId)).ToDictionary(d => d.Id, d => d.Name);
        return Ok(list.OrderByDescending(s => s.Time).Select(s =>
        {
            Guid? deviceId = Guid.TryParse(s.DeviceId ?? s.Source, out var g) ? g : null;
            return new SnapshotDto(s.Id, s.Time, s.Source, deviceId, deviceId is Guid d && names.TryGetValue(d, out var n) ? n : "", s.Hostname,
                [.. s.Tags], s.Stats.FilesNew, s.Stats.FilesChanged, s.Stats.FilesUnmodified, s.Stats.BytesProcessed, s.Stats.BytesAdded, s.Stats.Errors.Count);
        }).ToList());
    }, ct);

    /// <summary>One directory of a snapshot (<paramref name="path"/> "" = its root).</summary>
    [HttpGet("{snapshotId}/tree")]
    public Task<IActionResult> Tree(int id, string snapshotId, [FromQuery] string? path, CancellationToken ct) =>
        WithFolderAsync(id, User.UserId(), async folder => Ok(await snapshots.ReadAsync(folder, b => repositories.OpenHistoryAsync(folder, b, ct), snapshotId,
            async b => await b.ListDirectoryAsync(await b.LoadSnapshotAsync(snapshotId, ct), path ?? "", ct), ct)), ct);

    /// <summary>
    /// A link valid for a few minutes that downloads a file, a directory as a ZIP, or (<c>merge</c>) a Contacts or Calendars
    /// folder's account or calendar directory as one .vcf or .ics. It grants only that, and needs no Authorization header,
    /// so the browser streams the download to disk itself.
    /// </summary>
    [HttpPost("{snapshotId}/download-link")]
    public Task<IActionResult> DownloadLink(int id, string snapshotId, [FromBody] DownloadLinkRequest req, CancellationToken ct) =>
        WithFolderAsync(id, User.UserId(), folder => Task.FromResult(SnapshotBrowser.IsSnapshotId(snapshotId)
            ? Link("/api/snapshot-downloads", tickets.Issue(new SnapshotDownloadTicket(folder.UserId, folder.Id, snapshotId,
                StoragePath.Normalize(req.Path ?? ""), req.Zip || req.Merge, req.Merge)))
            : NotFound(new { message = "No such snapshot." })), ct);

    public record DownloadLinkRequest(string? Path, bool Zip = false, bool Merge = false);

    /// <summary>Where download links lead. The ticket is the authorization (see <see cref="DownloadLink"/>).</summary>
    [HttpGet("/api/snapshot-downloads")]
    [AllowAnonymous]
    public async Task<IActionResult> Download([FromQuery(Name = "t")] string? ticket, CancellationToken ct)
    {
        if ((ticket is null ? null : tickets.Read(ticket)) is not { } grant) return LinkExpired();
        return await WithFolderAsync(grant.FolderId, grant.UserId, folder => SendAsync(grant, folder, ct), ct);
    }

    private async Task<IActionResult> SendAsync(SnapshotDownloadTicket grant, Folder folder, CancellationToken ct)
    {
        var (path, zip, merge) = (grant.Path, grant.Zip, grant.Merge);
        if (merge && folder.Kind is not (FolderKind.Contacts or FolderKind.Calendars))
            return BadRequest(new { message = "Only a Contacts or Calendars folder's account or calendar downloads as one file." });
        var (browser, snapshot, node) = await snapshots.ReadAsync(folder, b => repositories.OpenHistoryAsync(folder, b, ct), grant.SnapshotId, async b =>
        {
            var s = await b.LoadSnapshotAsync(grant.SnapshotId, ct);
            return (b, s, await b.FindAsync(s, path, ct));
        }, ct);

        if (zip ? node.Type != NodeType.Directory : node.Type != NodeType.File)
            return BadRequest(new { message = zip ? $"\"{path}\" is not a directory." : $"\"{path}\" is not a file." });
        if (!zip && !browser.CanRead(node))
            await browser.Repository.LoadIndexAsync(ct); // written after the index was loaded, e.g. by a repack

        // A shared lock, so a prune does not delete the data while it is being sent.
        await using var repoLock = await browser.Repository.LockAsync(exclusive: false, $"download by user {grant.UserId} (web)", ct);
        var name = node.Name.Length > 0 ? node.Name : SafeFileName(folder.Name, "snapshot");
        if (merge)
        {
            var calendars = folder.Kind == FolderKind.Calendars;
            // An account's or calendar's directory is "<name>~<id>": the file is named after the name.
            var merged = $"{(name.LastIndexOf('~') is var tilde and > 0 ? name[..tilde] : name)}{(calendars ? ".ics" : ".vcf")}";
            return await SendAsync(folder, merged, calendars ? "text/calendar; charset=utf-8" : "text/vcard; charset=utf-8", null,
                body => CollectionMerge.WriteAsync(browser, node, path, calendars, body, ct));
        }
        if (!zip) return await SendAsync(folder, name, "application/octet-stream", node.Size, body => browser.CopyFileAsync(node, path, body, ct));

        var lastRefresh = DateTime.UtcNow;
        return await SendAsync(folder, $"{name}-{snapshot.Time.UtcDateTime:yyyyMMdd-HHmm}.zip", "application/zip", null,
            body => browser.WriteZipAsync(node, path, body, async () =>
            {
                if (DateTime.UtcNow - lastRefresh < TimeSpan.FromMinutes(5)) return;
                lastRefresh = DateTime.UtcNow;
                await repoLock.RefreshAsync(ct);
            }, ct), plainName: $"{name}.zip");
    }
}
