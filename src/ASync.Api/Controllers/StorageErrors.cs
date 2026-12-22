using ASync.Api.Services;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Controllers;

/// <summary>
/// Storage errors become answers the client maps back to the same exceptions: 404 + <c>X-Storage-Error: not-found</c>, 400 for
/// bad paths, 502 for the back-end failing, 507 + <c>X-Storage-Error: quota</c> for an upload over the owner's quota.
/// </summary>
internal static class StorageErrors
{
    public static async Task<IActionResult> GuardAsync(this ControllerBase c, Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (QuotaExceededException e)
        {
            c.Response.Headers["X-Storage-Error"] = "quota";
            return c.StatusCode(StatusCodes.Status507InsufficientStorage, new { message = e.Message });
        }
        catch (UploadConflictException e)
        {
            return c.Conflict(new { message = e.Message });
        }
        catch (UploadGoneException e)
        {
            c.Response.Headers["X-Upload-Error"] = "gone";
            return c.NotFound(new { message = e.Message });
        }
        catch (StorageNotFoundException e)
        {
            c.Response.Headers["X-Storage-Error"] = "not-found";
            return c.NotFound(new { message = e.Message });
        }
        catch (ArgumentException e)
        {
            return c.BadRequest(new { message = e.Message });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or Amazon.Runtime.AmazonServiceException)
        {
            return c.StatusCode(StatusCodes.Status502BadGateway, new { message = $"Storage error: {e.Message}" });
        }
    }
}
