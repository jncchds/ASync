using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>The server's recent log lines, for the web UI's Log page. Admins only: they cover every account.</summary>
[ApiController]
[Route("api/log")]
[Authorize(Roles = Roles.Admin)]
public class LogController(ServerLogService log) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ServerLogPageDto>> Get([FromQuery] long? before, [FromQuery] long? after, [FromQuery] string? source,
        [FromQuery] string? text, CancellationToken ct, [FromQuery] LogSeverity minLevel = LogSeverity.Information, [FromQuery] int limit = 300) =>
        await log.QueryAsync(new ServerLogQuery(before, after, minLevel, source, text?.Trim(), limit), ct);
}
