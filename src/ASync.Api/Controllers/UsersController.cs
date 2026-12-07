using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Api.Options;
using ASync.Core.Alerts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

[ApiController]
[Route("api/users")]
[Authorize(Roles = Roles.Admin)]
public class UsersController(IUserRepository users, IPasswordHasher<AppUser> hasher, UsageService usage, UsageOptions usageOptions) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<AdminUserDto>>> GetAll()
    {
        var used = await usage.UsedByUserAsync();
        return (await users.GetAllAsync()).Select(u => ToDto(u, used)).ToList();
    }

    /// <summary>The most the user may store over all their folders (null = no limit). Takes effect on their next upload.</summary>
    [HttpPut("{id:int}/quota")]
    public async Task<ActionResult<AdminUserDto>> SetQuota(int id, [FromBody] SetQuotaRequest req)
    {
        if (req.QuotaBytes is < 0) return BadRequest(new { message = "A quota cannot be negative." });
        var user = await users.GetByIdAsync(id);
        if (user is null) return NotFound();
        user.QuotaBytes = req.QuotaBytes;
        await users.UpdateAsync(user);
        return ToDto(user, await usage.UsedByUserAsync());
    }

    [HttpPost]
    public async Task<ActionResult<AdminUserDto>> Create([FromBody] CreateUserRequest req)
    {
        if (ValidateCredentials(req.Username, req.Password) is { } invalid) return BadRequest(new { message = invalid });
        if (await users.GetByUsernameAsync(req.Username.Trim()) is not null)
            return Conflict(new { message = "Username already taken." });

        var user = new AppUser { Username = req.Username.Trim(), IsAdmin = req.IsAdmin };
        user.PasswordHash = hasher.HashPassword(user, req.Password);
        return ToDto(await users.AddAsync(user), []);
    }

    [HttpPut("{id:int}/password")]
    public async Task<IActionResult> ChangePassword(
        int id, [FromBody] ChangePasswordRequest req, [FromServices] IRefreshTokenRepository refreshTokens)
    {
        if (ValidatePassword(req.NewPassword) is { } invalid) return BadRequest(new { message = invalid });
        var user = await users.GetByIdAsync(id);
        if (user is null) return NotFound();
        user.PasswordHash = hasher.HashPassword(user, req.NewPassword);
        await users.UpdateAsync(user);
        // A new password signs the user out of every browser (open tabs keep working until their access token
        // expires). Devices are unaffected: they hold their own keys.
        await refreshTokens.RevokeAllForUserAsync(id);
        return NoContent();
    }

    [HttpPut("{id:int}/role")]
    public async Task<ActionResult<AdminUserDto>> ChangeRole(int id, [FromBody] ChangeRoleRequest req)
    {
        if (id == User.UserId() && !req.IsAdmin)
            return BadRequest(new { message = "You cannot remove your own admin role." });
        var user = await users.GetByIdAsync(id);
        if (user is null) return NotFound();
        user.IsAdmin = req.IsAdmin;
        await users.UpdateAsync(user);
        return ToDto(user, await usage.UsedByUserAsync());
    }

    /// <summary>What deleting the user would remove, for the confirmation.</summary>
    [HttpGet("{id:int}/deletion")]
    public async Task<ActionResult<UserDeletionPreviewDto>> DeletionPreview(int id, [FromServices] AccountDeletionService deletion) =>
        await deletion.PreviewAsync(id) is { } preview ? preview : NotFound();

    /// <summary>
    /// Deletes the account and everything that is theirs; their devices are revoked first, so running agents stop. Stored
    /// data stays unless <paramref name="purge"/> is set with <paramref name="confirm"/> = the username: then each folder's
    /// root is emptied in the background (the jobs are in the answer and on <c>GET /api/purges</c>).
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<ActionResult<UserDeletedDto>> Delete(int id, [FromQuery] bool purge, [FromQuery] string? confirm,
        [FromServices] AccountDeletionService deletion)
    {
        var result = await deletion.DeleteAsync(User.UserId(), id, purge, confirm);
        return result.ToActionResult();
    }

    internal static string? ValidateCredentials(string? username, string? password)
    {
        var name = username?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return "A username of 1–100 characters is required.";
        return ValidatePassword(password);
    }

    internal static string? ValidatePassword(string? password) => AccountRules.ValidatePassword(password);

    /// <summary>The user with what their folders use against their quota (<paramref name="used"/>: per user id).</summary>
    private AdminUserDto ToDto(AppUser u, Dictionary<int, long> used) =>
        new(u.Id, u.Username, u.DisplayName ?? u.Username, u.IsAdmin, u.PasswordHash is not null, u.OidcSubject is not null, u.CreatedAt,
            QuotaRules.Status(used.GetValueOrDefault(u.Id), u.QuotaBytes, usageOptions.WarnPercent));
}
