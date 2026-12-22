using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ASync.Api.Controllers;

/// <summary>
/// What devices call (anonymously, before they have a token): join an account and sign in.
/// See AGENTS.md "Device provisioning" for the full flows.
/// </summary>
[ApiController]
[Route("api/device-auth")]
[EnableRateLimiting(RateLimits.Auth)]
public class DeviceAuthController(DeviceProvisioningService provisioning, PublicUrl publicUrl, ClientRequirements requirements) : ControllerBase
{
    /// <summary>Joins the account that made <see cref="EnrollRequest.Code"/> (scanned from a QR code or typed).</summary>
    [HttpPost("enroll")]
    public async Task<ActionResult<EnrolledDto>> Enroll([FromBody] EnrollRequest req)
    {
        if (requirements.Refusal(req.AppVersion) is { } tooOld) return UpdateRequired(tooOld); // before the code is used up
        var result = await provisioning.EnrollAsync(req);
        return result.ToActionResult();
    }

    /// <summary>Starts the device-code flow for a device that cannot scan a QR code (CLI agents, servers).</summary>
    [HttpPost("device-code")]
    public async Task<ActionResult<DeviceCodeDto>> StartDeviceCode([FromBody] DeviceCodeRequest req)
    {
        if (requirements.Refusal(req.AppVersion) is { } tooOld) return UpdateRequired(tooOld);
        var result = await provisioning.StartDeviceCodeAsync(req, publicUrl.For(Request));
        return result.ToActionResult();
    }

    [HttpPost("device-code/poll")]
    [DisableRateLimiting] // polled every few seconds; the device code itself is a 256-bit secret
    public async Task<ActionResult<DeviceCodePollDto>> Poll([FromBody] DeviceCodePollRequest req) =>
        await provisioning.PollAsync(req.DeviceCode) is { } status ? status : NotFound();

    [HttpPost("challenge")]
    [EnableRateLimiting(RateLimits.DeviceSignIn)]
    public ActionResult<DeviceChallengeDto> Challenge([FromBody] DeviceChallengeRequest req) =>
        provisioning.CreateChallenge(req.DeviceId);

    [HttpPost("token")]
    [EnableRateLimiting(RateLimits.DeviceSignIn)]
    public async Task<ActionResult<DeviceTokenDto>> Token([FromBody] DeviceTokenRequest req)
    {
        // Signed in first, also with an app that is too old: the Devices page then shows its version, and only the device itself is answered.
        if (await provisioning.SignInAsync(req) is not { } token)
            return Unauthorized(new { message = "Device sign-in failed. The device may have been revoked; enroll it again." });
        return requirements.Refusal(req.AppVersion) is { } tooOld ? UpdateRequired(tooOld) : token;
    }

    private ObjectResult UpdateRequired(UpdateRequiredDto refusal) => StatusCode(StatusCodes.Status426UpgradeRequired, refusal);

    /// <summary>The calling device's own record — a cheap way for a device to check that its token works.</summary>
    [HttpGet("self")]
    [Authorize(Roles = Roles.Device)]
    [DisableRateLimiting]
    public async Task<ActionResult<DeviceDto>> Self([FromServices] IDeviceRepository devices) =>
        User.DeviceId() is Guid id && await devices.GetAsync(id) is { } device
            ? DeviceProvisioningService.ToDto(device)
            : NotFound();
}
