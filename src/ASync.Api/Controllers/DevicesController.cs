using ASync.Api.Auth;
using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Api.Services.Push;
using ASync.Contracts;
using ASync.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ASync.Api.Controllers;

/// <summary>A signed-in person managing their own devices: list, rename, revoke, add (codes and approvals).</summary>
[ApiController]
[Route("api/devices")]
[Authorize(Roles = Roles.Users)]
public class DevicesController(
    IDeviceRepository devices, DeviceProvisioningService provisioning, PublicUrl publicUrl, PushService push, DeviceBrowseService browse, ClientRequirements requirements) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<DeviceDto>>> GetAll() =>
        (await devices.GetForUserAsync(User.UserId())).Select(Dto).ToList();

    private DeviceDto Dto(ASync.Core.Models.Device d) => DeviceProvisioningService.ToDto(d, push) with { Browse = browse.Availability(d), RequiredVersion = requirements.RequiredOf(d) };

    /// <summary>
    /// Folder presets for a device's system: its own, or all of them for <c>Unknown</c> and <c>Cli</c> (the system is not
    /// known) and without <paramref name="platform"/>. The web UI resolves the root on the device through its browse places.
    /// </summary>
    [HttpGet("presets")]
    public ActionResult<IReadOnlyList<FolderPresetDto>> Presets([FromQuery] DevicePlatform? platform) =>
        Ok(platform is { } p ? FolderPresets.For(p) : FolderPresets.All);

    // ── Browsing a device's folders (the folder form's picker) ───────────────

    /// <summary>
    /// Lists a directory of the owner's online device (its home without <paramref name="path"/>): the device answers over
    /// its live connection within 10 seconds. 409 when it is offline, revoked, has browsing turned off or (a phone) no All
    /// files access; 504 when it does not answer. Nothing is stored.
    /// </summary>
    [HttpGet("{id:guid}/browse")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<ActionResult<BrowseListing>> Browse(Guid id, [FromQuery] string? path, [FromQuery] bool files = true) =>
        Answer(await browse.BrowseAsync(User.UserId(), id, new BrowseRequest(path, files), HttpContext.RequestAborted));

    /// <summary>Creates a folder on the device (in <c>path</c>) and lists it.</summary>
    [HttpPost("{id:guid}/browse/mkdir")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<ActionResult<BrowseListing>> BrowseMkdir(Guid id, [FromBody] BrowseMkdirRequest req)
    {
        // Ownership first: someone else's device is not found, whatever the request says.
        if (User.Owned(await devices.GetAsync(id)) is not { } device) return ServiceResult.NotFound("device");
        if (string.IsNullOrWhiteSpace(req.Path)) return BadRequest(new { message = "Open a folder first." });
        if (string.IsNullOrWhiteSpace(req.Name)) return BadRequest(new { message = "Type a name for the new folder." });
        return Answer(await browse.BrowseAsync(User.UserId(), id, new BrowseRequest(req.Path, NewFolder: req.Name), HttpContext.RequestAborted));
    }

    /// <summary>
    /// The device's photo albums with counts (the Photos folder's media selection): asked live when the device is online (an
    /// asleep phone is woken), otherwise the last list it reported, with <c>live: false</c> and why. Someone else's device: 404.
    /// </summary>
    [HttpGet("{id:guid}/albums")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<ActionResult<DeviceAlbumsDto>> Albums(Guid id, [FromServices] DeviceListService lists) =>
        await lists.AlbumsAsync(User.UserId(), id, HttpContext.RequestAborted) is { } albums ? albums : ServiceResult.NotFound("device");

    /// <summary>
    /// The device's contact accounts or calendars with counts (a Contacts or Calendars folder's selection): live like the
    /// albums, else the last list it reported. Someone else's device: 404.
    /// </summary>
    [HttpGet("{id:guid}/collections")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<ActionResult<DeviceCollectionsDto>> Collections(Guid id, [FromQuery] FolderKind kind, [FromServices] DeviceListService lists)
    {
        // Ownership first: someone else's device is not found, whatever the request says.
        if (User.Owned(await devices.GetAsync(id)) is not { } device) return ServiceResult.NotFound("device");
        if (kind is not (FolderKind.Contacts or FolderKind.Calendars)) return BadRequest(new { message = "kind is Contacts or Calendars." });
        return await lists.CollectionsAsync(User.UserId(), id, kind, HttpContext.RequestAborted) is { } list ? list : ServiceResult.NotFound("device");
    }

    /// <summary>
    /// The device's own log with the lines of <paramref name="levels"/> (all without it), asked live; an asleep phone is woken. Nothing is
    /// stored. 409 when it is offline, too old or has browsing turned off; someone else's device: 404.
    /// </summary>
    [HttpGet("{id:guid}/log")]
    [EnableRateLimiting(RateLimits.Browse)]
    public async Task<ActionResult<DeviceLogDto>> Log(Guid id, [FromQuery] LogSeverity[]? levels, [FromServices] DeviceLogService logs)
    {
        var outcome = await logs.ReadAsync(User.UserId(), id,
            levels is { Length: > 0 } ? levels : [LogSeverity.Information, LogSeverity.Warning, LogSeverity.Error], HttpContext.RequestAborted);
        return outcome.Log is { } log ? log : StatusCode(outcome.Status, new { message = outcome.Message });
    }

    private ActionResult<BrowseListing> Answer(BrowseOutcome outcome) =>
        outcome.Listing is { } listing ? listing : StatusCode(outcome.Status, new { message = outcome.Message });

    /// <summary>Renames the device, or switches whether it may add folders itself; both optional.</summary>
    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<DeviceDto>> Update(Guid id, [FromBody] UpdateDeviceRequest req, [FromServices] ISyncNotifier notifier)
    {
        // Someone else's device is not found, whatever the request says.
        if (User.Owned(await devices.GetAsync(id)) is not { } device) return ServiceResult.NotFound("device");
        if (req.Name is not null)
        {
            var name = req.Name.Trim();
            if (name.Length is 0 or > 100) return BadRequest(new { message = "A device name of 1–100 characters is required." });
            device.Name = name;
        }
        var permissionChanged = req.MayAddFolders is bool may && may != device.MayAddFolders;
        if (req.MayAddFolders is bool allowed) device.MayAddFolders = allowed;
        await devices.UpdateAsync(device);
        if (permissionChanged)
        {
            // The device's app shows what it may do and asks again; the owner's other pages reload the list.
            await notifier.ToDevicesAsync([id], SyncEvents.ConfigChanged);
            await notifier.ToUserAsync(device.UserId, SyncEvents.DeviceStatus, id);
        }
        return Dto(device);
    }

    /// <summary>Sends a test wake-up to the device's push endpoint now (the device syncs when it gets it).</summary>
    [HttpPost("{id:guid}/push/test")]
    public async Task<ActionResult<DeviceDto>> TestPush(Guid id)
    {
        if (User.Owned(await devices.GetAsync(id)) is not { } device) return ServiceResult.NotFound("device");
        var outcome = await push.WakeAsync(id, PushWake.Test, force: true, HttpContext.RequestAborted);
        if (!outcome.Sent || !outcome.Ok) return BadRequest(new { message = outcome.Message });
        return Dto((await devices.GetAsync(id))!);
    }

    /// <summary>
    /// Revokes a device: it can no longer sign in, and the access token it holds stops working on its next request.
    /// The row stays so the device list shows what happened; enrolling again creates a new device.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, [FromServices] DeviceConnections connections, [FromServices] ISyncNotifier notifier,
        [FromServices] ILogger<DevicesController> logger)
    {
        if (User.Owned(await devices.GetAsync(id)) is not { } device) return ServiceResult.NotFound("device");
        device.RevokedAt ??= DateTime.UtcNow;
        await devices.UpdateAsync(device);
        logger.LogInformation("User {UserId} removed device {DeviceId}: it can no longer sign in.", device.UserId, id);
        // Its live-updates connection outlives the token check. Tell the agent first: an aborted connection is not
        // always noticed at once (then only after the client's 30-second server timeout).
        await notifier.ToDevicesAsync([id], SyncEvents.DeviceRevoked);
        connections.Abort(id);
        return NoContent();
    }

    /// <summary>
    /// A reinstall of the app ({id}) reclaims an earlier device (<see cref="DeviceProvisioningService.ReclaimAsync"/>). Both
    /// installations are told (<c>device.revoked</c>) and disconnected: the reinstall signs in again and is the earlier device
    /// from then on; an installation still holding the earlier device's old key can no longer sign in. Returns the reclaimed device.
    /// </summary>
    [HttpPost("{id:guid}/reclaim")]
    public async Task<ActionResult<DeviceDto>> Reclaim(Guid id, [FromBody] ReclaimDeviceRequest req, [FromServices] DeviceConnections connections,
        [FromServices] ISyncNotifier notifier)
    {
        if (User.Owned(await devices.GetAsync(id)) is not { } mine) return ServiceResult.NotFound("device");
        var result = await provisioning.ReclaimAsync(User.UserId(), id, req.DeviceId);
        if (!result.Success) return result.ToActionResult();
        var (reclaimed, reinstall) = result.Value;
        await notifier.ToDevicesAsync([reinstall.Id, reclaimed.Id], SyncEvents.DeviceRevoked);
        connections.Abort(reinstall.Id);
        connections.Abort(reclaimed.Id);
        await notifier.ToUserAsync(User.UserId(), SyncEvents.ConfigChanged);
        await notifier.ToUserAsync(User.UserId(), SyncEvents.DeviceStatus, reclaimed.Id);
        return Dto(reclaimed);
    }

    // ── Enrollment codes ─────────────────────────────────────────────────────

    [HttpGet("enrollments")]
    public async Task<ActionResult<List<EnrollmentDto>>> GetEnrollments() =>
        (await devices.GetActiveEnrollmentsAsync(User.UserId(), DateTime.UtcNow))
            .Select(t => new EnrollmentDto(t.Id, t.Label, t.Reusable, t.UsedCount, t.CreatedAt, t.ExpiresAt))
            .ToList();

    [HttpPost("enrollments")]
    public async Task<ActionResult<EnrollmentCreatedDto>> CreateEnrollment([FromBody] CreateEnrollmentRequest req) =>
        await provisioning.CreateEnrollmentAsync(User.UserId(), req, publicUrl.For(Request));

    [HttpDelete("enrollments/{id:int}")]
    public async Task<IActionResult> RevokeEnrollment(int id)
    {
        if (User.Owned(await devices.GetEnrollmentAsync(id)) is not { } token) return ServiceResult.NotFound("enrollment code");
        token.RevokedAt ??= DateTime.UtcNow;
        await devices.UpdateEnrollmentAsync(token);
        return NoContent();
    }

    // ── Approving a headless device (device-code flow) ───────────────────────

    [HttpGet("approvals/{userCode}")]
    public async Task<ActionResult<PendingDeviceDto>> GetPending(string userCode) =>
        await provisioning.GetPendingAsync(userCode) is { } pending
            ? pending
            : NotFound(new { message = "No device is waiting with this code. It may have expired; start again on the device." });

    [HttpPost("approvals")]
    public async Task<IActionResult> Decide([FromBody] ApproveDeviceCodeRequest req)
    {
        var result = await provisioning.DecideDeviceCodeAsync(User.UserId(), req);
        if (!result.Success) return result.ToActionResult();
        return result.Value is { } device ? Ok(device) : NoContent();
    }
}
