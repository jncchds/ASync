using ASync.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ASync.Api.Controllers;

/// <summary>Any request for a folder whose files are being moved: 503, so devices fail the run and try again later.</summary>
public sealed class FolderMovingFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not FolderMovingException e) return;
        context.Result = new ObjectResult(new { message = e.Message }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
        context.ExceptionHandled = true;
    }
}
