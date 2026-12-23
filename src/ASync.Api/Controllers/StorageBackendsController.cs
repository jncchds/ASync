using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>Storage back-ends: the user's own, plus shared ones that admins manage. See <see cref="StorageBackendService"/>.</summary>
[ApiController]
[Route("api/storage-backends")]
[Authorize(Roles = Roles.Users)]
public class StorageBackendsController(IStorageBackendRepository backends, StorageBackendService service) : ControllerBase
{
    private bool IsAdmin => User.IsInRole(Roles.Admin);

    /// <summary>The caller's back-ends and the shared ones, with how much the caller (and, for admins, everyone) stores on each.</summary>
    [HttpGet]
    public async Task<ActionResult<List<StorageBackendDto>>> GetAll([FromServices] UsageService usage)
    {
        var (mine, all) = await usage.UsedByBackendAsync(User.UserId(), IsAdmin);
        return (await backends.GetVisibleAsync(User.UserId()))
            .Select(b => service.ToDto(b, User.UserId(), IsAdmin, mine.GetValueOrDefault(b.Id), all?.GetValueOrDefault(b.Id)))
            .ToList();
    }

    /// <summary>Admins: how much each user may keep on a shared back-end (null = no limit of its own).</summary>
    [HttpPut("{id:int}/quota")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<StorageBackendDto>> SetQuota(int id, [FromBody] SetQuotaRequest req)
    {
        var backend = await backends.GetAsync(id);
        if (backend is null || !StorageBackendService.CanUse(backend, User.UserId())) return NotFound();
        if (!backend.IsShared) return BadRequest(new { message = "Only shared back-ends have a quota of their own; set the user's quota instead." });
        if (req.QuotaBytes is < 0) return BadRequest(new { message = "A quota cannot be negative." });
        backend.UserQuotaBytes = req.QuotaBytes;
        await backends.UpdateAsync(backend);
        return service.ToDto(backend, User.UserId(), IsAdmin);
    }

    /// <summary>What the add-back-end form needs to know: where Local back-ends may live, and how a new shared one names users' directories.</summary>
    [HttpGet("options")]
    public IActionResult Options() => Ok(new { localRoots = service.LocalRoots, canCreateLocal = IsAdmin, canCreateShared = IsAdmin, userFolders = service.DefaultUserFolders });

    [HttpPost]
    public async Task<ActionResult<StorageBackendDto>> Create([FromBody] SaveStorageBackendRequest req)
    {
        var result = await service.CreateAsync(User.UserId(), IsAdmin, req);
        return result.ToActionResult(v => Ok(service.ToDto(v, User.UserId(), IsAdmin)));
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<StorageBackendDto>> Update(int id, [FromBody] SaveStorageBackendRequest req, [FromServices] IFolderRepository folders)
    {
        var backend = await backends.GetAsync(id);
        if (backend is null || !StorageBackendService.CanUse(backend, User.UserId())) return NotFound();
        if (!StorageBackendService.CanEdit(backend, User.UserId(), IsAdmin)) return Forbid();
        // The folders there would look empty at the new place, and two-way folders would take that for deletions.
        if (!req.DataMoved && req.Settings is not null && service.ChangesLocation(backend, req.Settings) && await folders.AnyUsingBackendAsync(id))
            return Conflict(new { message = "Folders are stored here, and their files do not move by themselves. Move the files on the storage first, then confirm the new location." });
        var result = await service.UpdateAsync(backend, IsAdmin, req);
        return result.ToActionResult(v => Ok(service.ToDto(v, User.UserId(), IsAdmin)));
    }

    /// <summary>Removes the back-end's configuration. The data stored on it is left untouched.</summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, [FromServices] IFolderRepository folders)
    {
        var backend = await backends.GetAsync(id);
        if (backend is null || !StorageBackendService.CanUse(backend, User.UserId())) return NotFound();
        if (!StorageBackendService.CanEdit(backend, User.UserId(), IsAdmin)) return Forbid();
        if (await folders.AnyUsingBackendAsync(id))
            return BadRequest(new { message = "Folders are stored here. Remove those folders first." });
        await service.DeleteAsync(backend);
        return NoContent();
    }

    /// <summary>Tests settings before saving. With <see cref="StorageTestRequest.BackendId"/>, empty secrets come from that back-end.</summary>
    [HttpPost("test")]
    public async Task<ActionResult<StorageTestResultDto>> Test([FromBody] StorageTestRequest req, CancellationToken ct)
    {
        Core.Models.StorageBackend? existing = null;
        if (req.BackendId is int id)
        {
            existing = await backends.GetAsync(id);
            if (existing is null || !StorageBackendService.CanUse(existing, User.UserId())) return NotFound();
            if (!StorageBackendService.CanEdit(existing, User.UserId(), IsAdmin)) return Forbid();
            if (existing.Type != req.Settings.Type) return BadRequest(new { message = "The settings are for a different type of back-end." });
        }
        var result = await service.TestAsync(req.Settings, existing, IsAdmin, ct);
        return result.ToActionResult();
    }

    [HttpPost("{id:int}/test")]
    public async Task<ActionResult<StorageTestResultDto>> TestSaved(int id, CancellationToken ct)
    {
        var backend = await backends.GetAsync(id);
        if (backend is null || !StorageBackendService.CanUse(backend, User.UserId())) return NotFound();
        if (!StorageBackendService.CanEdit(backend, User.UserId(), IsAdmin)) return Forbid();
        return await service.TestSavedAsync(backend, ct);
    }
}
