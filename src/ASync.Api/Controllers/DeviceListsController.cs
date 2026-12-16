using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// A device reporting its photo albums, contact accounts or calendars (names and counts) after a backup, so the web UI's
/// selections have a list while the phone is offline (see <see cref="DeviceListService"/>), and its sync attempts.
/// </summary>
[ApiController]
[Route("api/sync")]
[Authorize(Roles = Roles.Device)]
public class DeviceListsController(IDeviceRepository devices, DeviceListService lists) : ControllerBase
{
    [HttpPut("media/albums")]
    public async Task<IActionResult> ReportAlbums([FromBody] ReportAlbumsRequest req)
    {
        if (User.DeviceId() is not Guid id || await devices.GetAsync(id) is not { } device) return NotFound();
        if (req.Albums is null) return BadRequest(new { message = "albums is required." });
        await lists.ReportAlbumsAsync(device, req);
        return NoContent();
    }

    [HttpPut("collections")]
    public async Task<IActionResult> ReportCollections([FromBody] ReportCollectionsRequest req)
    {
        if (User.DeviceId() is not Guid id || await devices.GetAsync(id) is not { } device) return NotFound();
        if (req.Collections is null) return BadRequest(new { message = "collections is required." });
        if (req.Kind is not (FolderKind.Contacts or FolderKind.Calendars)) return BadRequest(new { message = "kind is Contacts or Calendars." });
        await lists.ReportCollectionsAsync(device, req);
        return NoContent();
    }

    /// <summary>
    /// Attempts to sync (also those that did not start) and wake-ups, with the device's network and battery: lines in the owner's
    /// log, the status on the Devices page (<see cref="DeviceActivityService"/>).
    /// </summary>
    [HttpPost("attempts")]
    public async Task<IActionResult> ReportAttempts([FromBody] RunAttemptsRequest req, [FromServices] DeviceActivityService activity)
    {
        if (User.DeviceId() is not Guid id) return NotFound();
        return await activity.RecordAsync(id, req) is { } error ? BadRequest(new { message = error }) : NoContent();
    }
}
