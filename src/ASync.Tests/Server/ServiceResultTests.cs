using System.Security.Claims;
using ASync.Api.Auth;
using ASync.Api.Services;
using ASync.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ASync.Tests.Server;

/// <summary><see cref="ServiceResult{T}.ToActionResult"/>: a value as 200 (or what the caller makes of it), each error kind as its status with <c>{ message }</c>.</summary>
public class ServiceResultTests
{
    [Theory]
    [InlineData(ErrorKind.BadRequest, StatusCodes.Status400BadRequest)]
    [InlineData(ErrorKind.NotFound, StatusCodes.Status404NotFound)]
    [InlineData(ErrorKind.Conflict, StatusCodes.Status409Conflict)]
    [InlineData(ErrorKind.Forbidden, StatusCodes.Status403Forbidden)]
    public void EachErrorKind_AnswersItsStatus_WithTheMessage(ErrorKind kind, int status)
    {
        var result = (ObjectResult)ServiceResult<int>.Fail("Nope.", kind).ToActionResult(_ => throw new InvalidOperationException("not called"));
        Assert.Equal(status, result.StatusCode);
        Assert.Equal("Nope.", result.Value!.GetType().GetProperty("message")!.GetValue(result.Value));
    }

    [Fact]
    public void AFailure_IsABadRequest_UnlessSaidOtherwise() =>
        Assert.Equal(StatusCodes.Status400BadRequest, ((ObjectResult)ServiceResult<int>.Fail("Nope.").ToActionResult()).StatusCode);

    [Fact]
    public void AValue_IsOk_OrWhatTheCallerMakesOfIt()
    {
        var ok = Assert.IsType<OkObjectResult>(ServiceResult<int>.Ok(7).ToActionResult());
        Assert.Equal(7, ok.Value);
        Assert.IsType<NoContentResult>(ServiceResult<int>.Ok(7).ToActionResult(_ => new NoContentResult()));
        Assert.Equal("7!", Assert.IsType<OkObjectResult>(ServiceResult<int>.Ok(7).ToActionResult(v => new OkObjectResult($"{v}!"))).Value);
    }

    [Fact]
    public void Owned_IsNull_ForSomeoneElsesOrNothing()
    {
        var alice = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")]));
        var hers = new Folder { UserId = 1 };
        Assert.Same(hers, alice.Owned(hers));
        Assert.Null(alice.Owned(new Folder { UserId = 2 }));
        Assert.Null(alice.Owned<Folder>(null));
        Assert.Equal(404, ServiceResult.NotFound("folder").StatusCode);
    }
}
