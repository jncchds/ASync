using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>The server's recent log lines, for the web UI's log pages (<see cref="ServerLogService"/>).</summary>
[ApiController]
[Route("api/log")]
public class LogController(ServerLogService log) : ControllerBase
{
    /// <summary>Every line. Admins only: they cover every account.</summary>
    [HttpGet]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<ServerLogPageDto>> Get([FromQuery] long? before, [FromQuery] long? after, [FromQuery] string? source,
        [FromQuery] string? text, CancellationToken ct, [FromQuery] LogSeverity minLevel = LogSeverity.Information, [FromQuery] int limit = 300) =>
        await log.QueryAsync(new ServerLogQuery(before, after, minLevel, source, text?.Trim(), limit), userId: null, ct);

    /// <summary>The caller's own: what their account, devices and folders did.</summary>
    [HttpGet("mine")]
    [Authorize(Roles = Roles.Users)]
    public async Task<ActionResult<ServerLogPageDto>> Mine([FromQuery] long? before, [FromQuery] long? after, [FromQuery] string? source,
        [FromQuery] string? text, CancellationToken ct, [FromQuery] LogSeverity minLevel = LogSeverity.Information, [FromQuery] int limit = 300) =>
        await log.QueryAsync(new ServerLogQuery(before, after, minLevel, source, text?.Trim(), limit), User.UserId(), ct);
}
