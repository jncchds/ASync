using Microsoft.AspNetCore.Mvc;

namespace ASync.Api.Services;

/// <summary>Why a service call failed, and so the HTTP status it answers with.</summary>
public enum ErrorKind { BadRequest, NotFound, Conflict, Forbidden }

/// <summary>A service call's value, or an error message for people and its <see cref="ErrorKind"/>.</summary>
public record ServiceResult<T>(bool Success, T? Value, string? Error, ErrorKind Kind = ErrorKind.BadRequest)
{
    public static ServiceResult<T> Ok(T value) => new(true, value, null);
    public static ServiceResult<T> Fail(string error, ErrorKind kind = ErrorKind.BadRequest) => new(false, default, error, kind);

    /// <summary>The value as 200 (or what <paramref name="ok"/> makes of it); an error as its status with <c>{ message }</c>.</summary>
    public ActionResult ToActionResult(Func<T, ActionResult>? ok = null) =>
        Success ? ok?.Invoke(Value!) ?? new OkObjectResult(Value) : ServiceResult.Error(Kind, Error!);
}

public static class ServiceResult
{
    /// <summary>An error answer: the status for <paramref name="kind"/> with <c>{ message }</c>.</summary>
    public static ObjectResult Error(ErrorKind kind, string message) => new(new { message })
    {
        StatusCode = kind switch
        {
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status400BadRequest,
        },
    };

    /// <summary>404 "No such <paramref name="what"/>.", also for someone else's.</summary>
    public static ObjectResult NotFound(string what) => Error(ErrorKind.NotFound, $"No such {what}.");
}
