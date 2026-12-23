using ASync.Api.Auth;
using ASync.Api.HostedServices;
using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ASync.Api.Controllers;

/// <summary>A person managing their folders and which devices sync them. See <see cref="FolderService"/>.</summary>
[ApiController]
[Route("api/folders")]
[Authorize(Roles = Roles.Users)]
public class FoldersController(IFolderRepository folders, FolderService service, FolderMembershipService memberships,
    BackupRepositoryService repositories, IUserRepository users, IPasswordHasher<AppUser> hasher) : ControllerBase
{

    /// <summary>The person's folders, each with its storage usage as last counted (see <see cref="UsageService"/>).</summary>
    [HttpGet]
    public async Task<ActionResult<List<FolderDto>>> GetAll([FromServices] IUsageRepository usage, [FromServices] UserAreaService areas, [FromServices] Hubs.DeviceConnections? live = null)
    {
        var counted = (await usage.GetForUserAsync(User.UserId())).ToDictionary(u => u.FolderId);
        var mine = await folders.GetForUserAsync(User.UserId());
        var moves = await areas.MoveTargetsAsync(mine);
        return mine
            .Select(f => WithLive(FolderMapper.ToDto(f), live) with
            {
                Usage = counted.TryGetValue(f.Id, out var u) ? UsageService.ToDto(u) : null, MoveTo = moves.GetValueOrDefault(f.Id),
            })
            .ToList();
    }

    /// <summary>The devices' live state the server only keeps in memory: local changes waiting for the quiet period, a run in
    /// progress, runs waiting for the run conditions.</summary>
    private static FolderDto WithLive(FolderDto dto, Hubs.DeviceConnections? live) => live is null ? dto :
        dto with
        {
            Devices = [.. dto.Devices.Select(d =>
            {
                var now = live.Live(d.DeviceId, dto.Id);
                return d with { ChangesWaitingUntil = live.ChangesWaiting(d.DeviceId, dto.Id), RunningSince = now?.RunningSince, Waiting = now?.Waiting };
            })],
        };

    [HttpGet("{id:int}")]
    public async Task<ActionResult<FolderDto>> Get(int id, [FromServices] Hubs.DeviceConnections? live = null) =>
        User.Owned(await folders.GetAsync(id)) is { } f ? WithLive(FolderMapper.ToDto(f), live) : ServiceResult.NotFound("folder");

    [HttpPost]
    public async Task<ActionResult<FolderDto>> Create([FromBody] SaveFolderRequest req, CancellationToken ct)
    {
        var result = await service.CreateAsync(User.UserId(), req, ct);
        if (!result.Success) return result.ToActionResult();
        var (folder, recoveryKey) = result.Value!;
        if (recoveryKey is not null) Response.Headers.CacheControl = "no-store";
        return FolderMapper.ToDto(folder) with { RecoveryKey = recoveryKey };
    }

    /// <summary>
    /// A new recovery key for a Transport Backup folder (it replaces the previous one), shown once. The owner only,
    /// after re-entering their password (or confirming, for accounts without one). Rate-limited like sign-in, since
    /// it checks a password.
    /// </summary>
    [HttpPost("{id:int}/recovery-key")]
    [EnableRateLimiting(RateLimits.Auth)]
    public async Task<ActionResult<RecoveryKeyDto>> IssueRecoveryKey(int id, [FromBody] IssueRecoveryKeyRequest req, CancellationToken ct)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var user = await users.GetByIdAsync(folder.UserId);
        if (user is null) return NotFound();
        if (user.PasswordHash is not null)
        {
            if (string.IsNullOrEmpty(req.Password)
                || hasher.VerifyHashedPassword(user, user.PasswordHash, req.Password) == PasswordVerificationResult.Failed)
                return BadRequest(new { message = "Enter your current password to make a recovery key." });
        }
        else if (!req.Confirm)
        {
            return BadRequest(new { message = "Confirm that you want a new recovery key (the previous one stops working)." });
        }

        var result = await repositories.IssueRecoveryKeyAsync(folder, ct);
        if (!result.Success) return result.ToActionResult();
        Response.Headers.CacheControl = "no-store";
        return result.Value!;
    }

    /// <summary>
    /// Converts a folder: a backup repository to the open layout, or an open-layout folder to another encryption. The server runs
    /// it in the background, or (end-to-end folders) a device does. A folder that gets the server's key answers with its new
    /// recovery key, shown once.
    /// </summary>
    [HttpPost("{id:int}/convert")]
    public async Task<ActionResult<ConvertFolderResultDto>> Convert(int id, [FromBody] ConvertFolderRequest req,
        [FromServices] ConversionService conversions, [FromServices] ConversionSignal signal, CancellationToken ct)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var result = await conversions.StartAsync(folder, req, ct);
        if (!result.Success) return result.ToActionResult();
        signal.Notify();
        if (result.Value!.RecoveryKey is not null) Response.Headers.CacheControl = "no-store";
        return result.Value;
    }

    /// <summary>
    /// Moves the folder's data on shared storage into the owner's directory as the storage names it now (<see cref="FolderDto.MoveTo"/>).
    /// Runs in the background as a conversion; the folder cannot be used while its files are on their way.
    /// </summary>
    [HttpPost("{id:int}/move")]
    public async Task<ActionResult<FolderConversionDto>> Move(int id, [FromServices] FolderMoveService moves, [FromServices] ConversionSignal signal,
        CancellationToken ct)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var result = await moves.StartAsync(folder, ct);
        if (!result.Success) return result.ToActionResult();
        signal.Notify();
        return result.Value!;
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<FolderDto>> Update(int id, [FromBody] SaveFolderRequest req)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var result = await service.UpdateAsync(folder, req);
        return Outcome(result);
    }

    /// <summary>
    /// Stops syncing the folder everywhere (204). The data on storage and on devices stays, unless <paramref name="purge"/>
    /// is set with <paramref name="confirm"/> = the folder's name: then the folder's root on its storage is emptied by a
    /// background job (202 with the job; it shows in <c>GET /api/purges</c>). Refused (409) while a device is
    /// syncing it or its repository is locked, and when another folder's data lies in or around that directory.
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, [FromQuery] bool purge, [FromQuery] string? confirm,
        [FromServices] PurgeService purges, [FromServices] PurgeSignal signal, CancellationToken ct)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        if (FolderMoveService.IsMoving(folder)) return Conflict(new { message = "The folder's files are being moved on the storage. Try again when that has finished." });
        if (!purge)
        {
            await service.DeleteAsync(folder);
            return NoContent();
        }

        if (confirm?.Trim() != folder.Name)
            return BadRequest(new { message = "Type the folder's name to confirm that its stored data should be deleted." });
        var owner = await users.GetByIdAsync(folder.UserId);
        var job = purges.NewJob(folder, User.UserId(), owner?.Username);
        if (await purges.OverlapAsync(job) is { } overlap) return Conflict(new { message = overlap });
        try
        {
            await using var raw = purges.Open(job);
            if (await purges.BusyAsync(job, raw, ct) is { } busy)
                return Conflict(new { message = $"{busy} Try again when it has finished; nothing was deleted." });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return BadRequest(new { message = $"Could not reach the storage, so nothing was deleted: {e.Message}" });
        }

        await service.DeleteAsync(folder, job);
        signal.Notify();
        await purges.QueuedAsync(job);
        return Accepted(PurgeService.ToDto(job));
    }

    /// <summary>Adds a device to the folder, or changes its settings there.</summary>
    [HttpPut("{id:int}/devices")]
    public async Task<ActionResult<FolderDto>> AttachDevice(int id, [FromBody] AttachDeviceRequest req)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        return Outcome(await memberships.AttachDeviceAsync(folder, req));
    }

    [HttpDelete("{id:int}/devices/{deviceId:guid}")]
    public async Task<ActionResult<FolderDto>> DetachDevice(int id, Guid deviceId)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        return Outcome(await memberships.DetachDeviceAsync(folder, deviceId));
    }

    /// <summary>
    /// Sync now for one device of the folder: a connected device gets <see cref="SyncEvents.SyncNow"/> with the run conditions
    /// it ignores (<see cref="SyncNowRequest.Ignore"/>; no body ignores them all); one that is not is woken by push when it can
    /// be (with the same conditions; an app before 1.8 then syncs all its folders, as their conditions allow); otherwise 409, it syncs when it next connects.
    /// </summary>
    [HttpPost("{id:int}/devices/{deviceId:guid}/sync")]
    [EnableRateLimiting(RateLimits.Browse)] // the per-person budget for requests that reach devices
    public async Task<IActionResult> SyncNow(int id, Guid deviceId, [FromServices] DeviceConnections connections,
        [FromServices] ISyncNotifier notifier, [FromServices] Services.Push.PushService push,
        [FromServices] IDeviceLiveness liveness, [FromBody] SyncNowRequest? req = null)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var membership = folder.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (membership?.Device is not { } device) return NotFound(new { message = "That device is not part of this folder." });
        if (device.RevokedAt is not null) return Conflict(new { message = $"\"{device.Name}\" was removed from your account." });
        if (membership.Paused) return Conflict(new { message = $"\"{folder.Name}\" is paused on {device.Name}. Resume it first." });

        var ignore = req?.Ignore ?? RunConditionsDto.All;
        var honoured = FolderMapper.Conditions(membership).Without(ignore);
        // A suspended phone still counts as connected for half a minute: only one that answers, or cannot be pushed to, gets the event.
        if (connections.IsConnected(deviceId) && (!push.CanWake(device) || await liveness.AnswersAsync(deviceId, HttpContext.RequestAborted)))
        {
            await notifier.ToDevicesAsync([deviceId], SyncEvents.SyncNow, folder.Id, ignore);
            return Ok(new { message = honoured.Any
                ? $"{device.Name} was asked to sync \"{folder.Name}\" as soon as its remaining conditions allow."
                : $"{device.Name} is syncing \"{folder.Name}\" now." });
        }
        if (push.CanWake(device))
        {
            // Not a change wake: that one runs only folders that download, and this folder may be a backup.
            var woken = await push.WakeAsync(deviceId, Services.Push.PushService.SyncNowReason(device.AppVersion), force: true, HttpContext.RequestAborted,
                new SyncNowWake(folder.Id, ignore));
            if (woken.Sent && woken.Ok)
                return Ok(new { message = !(Services.Push.PushService.AppVersion(device.AppVersion) >= PushWake.SyncNowFolderSince)
                    ? $"{device.Name} was woken up; it syncs its folders in a moment, as their conditions allow."
                    : honoured.Any ? $"{device.Name} was woken up; it syncs \"{folder.Name}\" as soon as its remaining conditions allow."
                    : $"{device.Name} was woken up; it syncs \"{folder.Name}\" in a moment." });
            return Conflict(new { message = $"{device.Name} is offline and could not be woken: {woken.Message}" });
        }
        return Conflict(new { message = $"{device.Name} is offline. It syncs \"{folder.Name}\" when it next connects." });
    }

    /// <summary>
    /// Stops the run of the folder on one device (<see cref="SyncEvents.CancelRun"/>): what was transferred stays, and the
    /// device runs the folder again when it is next due. 409 when the device is not connected.
    /// </summary>
    [HttpPost("{id:int}/devices/{deviceId:guid}/cancel")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<IActionResult> CancelRun(int id, Guid deviceId, [FromServices] DeviceConnections connections, [FromServices] ISyncNotifier notifier)
    {
        if (User.Owned(await folders.GetAsync(id)) is not { } folder) return ServiceResult.NotFound("folder");
        var membership = folder.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (membership?.Device is not { } device) return NotFound(new { message = "That device is not part of this folder." });
        if (!connections.IsConnected(deviceId))
            return Conflict(new { message = $"{device.Name} is offline, so it cannot be told to stop. A run it had going ends with it." });
        await notifier.ToDevicesAsync([deviceId], SyncEvents.CancelRun, folder.Id);
        return Ok(new { message = $"{device.Name} was told to stop syncing \"{folder.Name}\"; it continues when next due." });
    }

    private ActionResult<FolderDto> Outcome(ServiceResult<Core.Models.Folder> result) =>
        result.ToActionResult(f => Ok(FolderMapper.ToDto(f)));
}
