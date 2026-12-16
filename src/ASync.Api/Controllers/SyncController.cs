using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// What a device calls to sync: its folders and settings, leases, repository keys and results.
/// The data itself goes through <see cref="FolderStorageController"/>.
/// </summary>
[ApiController]
[Route("api/sync/folders")]
[Authorize(Roles = Roles.Device)]
public class SyncController(IFolderRepository folders, IDeviceRepository devices, FolderService service, FolderMembershipService memberships,
    BackupRepositoryService repositories, FolderMaintenanceService maintenance, FolderLeaseService leases, IAlertRepository alerts,
    ILogger<SyncController> logger) : ControllerBase
{

    private Guid DeviceId => User.DeviceId() ?? throw new InvalidOperationException("Not a device token.");

    private async Task<FolderDevice?> MembershipAsync(int folderId) => await folders.GetMembershipAsync(folderId, DeviceId);

    /// <summary>Every folder this device syncs, with its own settings.</summary>
    [HttpGet]
    public async Task<ActionResult<List<DeviceFolderDto>>> GetAll() =>
        (await folders.GetForDeviceAsync(DeviceId)).Select(f => FolderMapper.ToDeviceDto(f, f.Devices[0])).ToList();

    /// <summary>
    /// Open problems the server's overdue detection sees with this device's folders: this device is Overdue or Failing
    /// there, or the folder's last check or prune failed. The apps show them next to the folder.
    /// </summary>
    [HttpGet("alerts")]
    public async Task<ActionResult<List<DeviceFolderAlertDto>>> GetAlerts()
    {
        var mine = (await folders.GetForDeviceAsync(DeviceId)).Select(f => f.Id).ToHashSet();
        var open = await alerts.GetForUserAsync(User.UserId(), DateTime.MaxValue);
        return open.Where(i => i.ResolvedAt is null && i.FolderId is int folder && mine.Contains(folder)
                               && (i.Kind is AlertKind.Overdue or AlertKind.Failing ? i.DeviceId == DeviceId : i.Kind is AlertKind.CheckFailed or AlertKind.PruneFailed))
            .Select(i => new DeviceFolderAlertDto(i.FolderId!.Value, i.Kind, i.Detail, i.OpenedAt))
            .ToList();
    }

    // ── Adding folders from the device ───────────────────────────────────────
    // Only with the device's "May add folders" (the person switches it on the Devices page); 403 otherwise. Always for
    // the device's owner and this device itself: never another device, a storage back-end's settings or the account.

    /// <summary>The storage back-ends the owner may use (names and types only) and the owner's folders this device could join.</summary>
    [HttpGet("options")]
    public async Task<ActionResult<DeviceFolderOptionsDto>> Options() =>
        await memberships.OptionsAsync(await devices.GetAsync(DeviceId));

    /// <summary>Creates a folder of the device's owner, with this device attached (the rules of <c>POST /api/folders</c>).</summary>
    [HttpPost]
    public async Task<ActionResult<DeviceFolderCreatedDto>> Create([FromBody] DeviceCreateFolderRequest req, CancellationToken ct)
    {
        var device = await devices.GetAsync(DeviceId);
        if (FolderMembershipService.DeviceMayAddFolders(device) is { } refused) return StatusCode(StatusCodes.Status403Forbidden, new { message = refused });
        if (req.Folder is null) return BadRequest(new { message = "Describe the folder to create." });
        var result = await service.CreateAsync(device!.UserId, req.Folder, ct, new FolderService.FirstDevice(device, req.LocalPath ?? "", req.Direction, req.Media, req.Collections, req.Excludes));
        if (!result.Success) return result.ToActionResult();
        var (folder, recoveryKey) = result.Value!;
        if (recoveryKey is not null) Response.Headers.CacheControl = "no-store";
        return new DeviceFolderCreatedDto(FolderMapper.ToDeviceDto(folder, folder.Devices.Single(d => d.DeviceId == device.Id)), recoveryKey);
    }

    /// <summary>Attaches this device to one of its owner's folders.</summary>
    [HttpPost("{id:int}/join")]
    public async Task<ActionResult<DeviceFolderDto>> Join(int id, [FromBody] DeviceJoinFolderRequest req)
    {
        var device = await devices.GetAsync(DeviceId);
        if (FolderMembershipService.DeviceMayAddFolders(device) is { } refused) return StatusCode(StatusCodes.Status403Forbidden, new { message = refused });
        var folder = await folders.GetAsync(id);
        if (folder is null || folder.UserId != device!.UserId) return NotFound(new { message = "There is no such folder in this account." });
        var result = await memberships.JoinAsync(folder, device, req);
        if (!result.Success) return result.ToActionResult();
        return FolderMapper.ToDeviceDto(folder, folder.Devices.Single(d => d.DeviceId == device.Id));
    }

    /// <summary>
    /// Detaches this device from a folder (the folder and its data stay). Not behind <c>MayAddFolders</c>: leaving only takes
    /// this device's own access away, which it could already stop by pausing the folder.
    /// </summary>
    [HttpPost("{id:int}/leave")]
    public async Task<IActionResult> Leave(int id)
    {
        if (await devices.GetAsync(DeviceId) is not { RevokedAt: null })
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "This device was removed from the account." });
        if (await MembershipAsync(id) is null) return NotFound(new { message = "This device is not part of that folder." });
        var folder = await folders.GetAsync(id);
        var result = await memberships.DetachDeviceAsync(folder!, DeviceId);
        return result.ToActionResult(_ => NoContent());
    }

    [HttpPatch("{id:int}")]
    public async Task<ActionResult<DeviceFolderDto>> UpdateOwnSettings(int id, [FromBody] UpdateDeviceFolderRequest req)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        var result = await memberships.UpdateMembershipAsync(m, req);
        if (!result.Success) return result.ToActionResult();
        return FolderMapper.ToDeviceDto(m.Folder!, m);
    }

    [HttpPost("{id:int}/report")]
    public async Task<IActionResult> Report(int id, [FromBody] SyncReportRequest report, [FromServices] DeviceActivityService activity)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        await memberships.RecordReportAsync(m, report);
        if (report.Status is { } status) await activity.UpdateStatusAsync(DeviceId, status);
        return NoContent();
    }

    /// <summary>This device changed the folder's content: the server tells the other devices.</summary>
    [HttpPost("{id:int}/changed")]
    public async Task<IActionResult> Changed(int id)
    {
        if (await MembershipAsync(id) is null) return NotFound();
        if (await folders.GetAsync(id) is { } folder) await service.NotifyChangedAsync(folder, DeviceId);
        return NoContent();
    }

    /// <summary>
    /// The folder's change log after <paramref name="since"/> (Mirror and TwoWay folders): what the storage gateway changed,
    /// so the device need not list the whole storage. Without <paramref name="since"/>: only where the log is now.
    /// </summary>
    [HttpGet("{id:int}/changes")]
    public async Task<ActionResult<FolderChangesDto>> Changes(int id, [FromQuery] long? since, [FromQuery] int? limit,
        [FromServices] FolderChangeLog log)
    {
        if (await MembershipAsync(id) is not { Folder: { } folder }) return NotFound();
        if (folder.Mode == SyncMode.Backup) return BadRequest(new { message = "Backup folders have no change log." });
        return await log.ReadAsync(folder, since, limit ?? FolderChangeLog.PageLimit);
    }

    // ── Leases (Mirror/TwoWay) ───────────────────────────────────────────────

    [HttpPost("{id:int}/lease")]
    public async Task<ActionResult<LeaseDto>> Acquire(int id)
    {
        if (await MembershipAsync(id) is null) return NotFound();
        if (leases.TryAcquire(id, DeviceId, out _) is not { } lease)
            return Conflict(new { message = "Another device is syncing this folder right now. Try again in a moment." });
        logger.LogInformation("Device {DeviceId} started syncing folder {FolderId}.", DeviceId, id);
        return lease;
    }

    [HttpPost("{id:int}/lease/{leaseId}/renew")]
    public async Task<ActionResult<LeaseDto>> Renew(int id, string leaseId)
    {
        // Only a device of the folder may touch its lease (found by the API tests: lease ids were the only guard).
        if (await MembershipAsync(id) is null) return NotFound();
        return leases.Renew(id, leaseId) is { } lease ? lease : Conflict(new { message = "The lease has expired." });
    }

    [HttpDelete("{id:int}/lease/{leaseId}")]
    public async Task<IActionResult> Release(int id, string leaseId)
    {
        if (await MembershipAsync(id) is null) return NotFound();
        leases.Release(id, leaseId);
        return NoContent();
    }

    // ── Repositories (Backup) ────────────────────────────────────────────────

    /// <summary>The key that opens a Transport-encrypted repository. End-to-end repositories have none (404).</summary>
    [HttpGet("{id:int}/repository-key")]
    public async Task<ActionResult<RepositoryKeyDto>> RepositoryKey(int id)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        if (m.Folder!.ProtectedRepositoryKey is null) return NotFound(new { message = "This folder's repository is end-to-end encrypted." });
        return new RepositoryKeyDto(Convert.ToBase64String(repositories.ServerKey(m.Folder)));
    }

    // ── Maintenance (Backup) ─────────────────────────────────────────────────

    /// <summary>
    /// Which prune or check this device should run now (end-to-end folders: only devices hold the key). With
    /// <paramref name="manual"/>, claims that job for a run by hand (whether due or not).
    /// </summary>
    [HttpPost("{id:int}/maintenance/claim")]
    public async Task<ActionResult<MaintenanceClaimDto>> ClaimMaintenance(int id, [FromQuery] MaintenanceKind? manual)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        return maintenance.ClaimMaintenance(m, manual);
    }

    /// <summary>The result of a prune or check this device ran.</summary>
    [HttpPost("{id:int}/maintenance/report")]
    public async Task<IActionResult> ReportMaintenance(int id, [FromBody] MaintenanceReportRequest report)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        var device = await devices.GetAsync(DeviceId);
        var result = await maintenance.ReportMaintenanceAsync(m, report, device?.Name ?? "a device");
        return result.ToActionResult(_ => NoContent());
    }

    /// <summary>
    /// The end-to-end folder's conversion this device runs (<c>async-cli convert</c>): its progress, an error, or its end, which
    /// changes the folder's layout and encryption.
    /// </summary>
    [HttpPut("{id:int}/conversion")]
    public async Task<IActionResult> ReportConversion(int id, [FromBody] FolderConversionDto report, [FromServices] ConversionService conversions)
    {
        if (await MembershipAsync(id) is null) return NotFound();
        var folder = await folders.GetAsync(id);
        return (await conversions.ReportAsync(folder!, report)).ToActionResult(_ => NoContent());
    }

    /// <summary>A device created this end-to-end folder's repository.</summary>
    [HttpPost("{id:int}/repository-ready")]
    public async Task<IActionResult> RepositoryReady(int id)
    {
        if (await MembershipAsync(id) is not { } m) return NotFound();
        if (m.Folder!.Encryption != FolderEncryption.EndToEnd) return BadRequest(new { message = "Only end-to-end folders are set up by devices." });
        if (!m.Folder.RepositoryReady)
        {
            var folder = await folders.GetAsync(id);
            await service.MarkRepositoryReadyAsync(folder!);
        }
        return NoContent();
    }
}
