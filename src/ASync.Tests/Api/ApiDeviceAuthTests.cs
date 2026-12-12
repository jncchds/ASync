using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using ASync.Contracts;

namespace ASync.Tests.Api;

/// <summary>
/// Signing in over HTTP: a person's password, a device enrolled with a code (what the QR code carries), a headless device
/// approved with a device code, and revocation. The rules behind them have unit tests (DeviceProvisioningTests); these check
/// the routes, the bodies and the tokens end to end.
/// </summary>
[Trait("Category", "Api")]
public class ApiDeviceAuthTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>Signs a challenge for <paramref name="deviceId"/> with <paramref name="key"/>; null when the server refuses.</summary>
    private async Task<string?> SignInAsync(Guid deviceId, ECDsa key)
    {
        using var challenge = await world.SendAsync(HttpMethod.Post, "api/device-auth/challenge", null, new DeviceChallengeRequest(deviceId));
        if (!challenge.IsSuccessStatusCode) return null;
        var nonce = (await challenge.Content.ReadFromJsonAsync<DeviceChallengeDto>(ApiWorld.Json))!.Nonce;
        var signature = Convert.ToBase64String(key.SignData(DeviceAuthMessage.Build(deviceId, nonce), HashAlgorithmName.SHA256));
        using var token = await world.SendAsync(HttpMethod.Post, "api/device-auth/token", null, new DeviceTokenRequest(deviceId, nonce, signature));
        return token.IsSuccessStatusCode ? (await token.Content.ReadFromJsonAsync<DeviceTokenDto>(ApiWorld.Json))!.AccessToken : null;
    }

    private async Task<HttpStatusCode> SelfAsync(string token)
    {
        using var self = await world.SendAsync(HttpMethod.Get, "api/device-auth/self", token);
        return self.StatusCode;
    }

    [SkippableFact]
    public async Task APerson_SignsInWithTheRightPasswordOnly()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using (var setup = await world.SendAsync(HttpMethod.Get, "api/auth/setup", null))
            Assert.Contains("\"needsSetup\":false", await setup.Content.ReadAsStringAsync());
        using (var wrong = await world.SendAsync(HttpMethod.Post, "api/auth/login", null, new LoginRequest("alice", "wrong-password")))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var health = await world.SendAsync(HttpMethod.Get, "health", null))
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [SkippableFact]
    public async Task AnEnrollmentCode_AddsOneDevice_ThatSignsInWithItsKeyOnly()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var code = await world.PostAsync<EnrollmentCreatedDto>("api/devices/enrollments", new CreateEnrollmentRequest(), world.AliceToken);
        Assert.StartsWith("async://pair?s=", code.PairUri);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phone = await world.PostAsync<EnrolledDto>("api/device-auth/enroll",
            new EnrollRequest(code.Code.ToLowerInvariant(), "Smoke phone", DevicePlatform.IOS, PublicKey(key)), null); // typed in lower case
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using (var reused = await world.SendAsync(HttpMethod.Post, "api/device-auth/enroll", null,
                   new EnrollRequest(code.Code, "Second phone", DevicePlatform.Android, PublicKey(other))))
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);

        var token = await SignInAsync(phone.DeviceId, key);
        Assert.NotNull(token);
        using (var self = await world.SendAsync(HttpMethod.Get, "api/device-auth/self", token))
            Assert.Contains("Smoke phone", await self.Content.ReadAsStringAsync());
        Assert.Null(await SignInAsync(phone.DeviceId, other));
    }

    [SkippableFact]
    public async Task ADeviceCode_ApprovedByItsPerson_LetsTheDeviceSignIn()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var started = await world.PostAsync<DeviceCodeDto>("api/device-auth/device-code", new DeviceCodeRequest("Smoke NAS", DevicePlatform.Cli, PublicKey(key)), null);
        var poll = new DeviceCodePollRequest(started.DeviceCode);
        Assert.Equal(DeviceCodeStatus.Pending, (await world.PostAsync<DeviceCodePollDto>("api/device-auth/device-code/poll", poll, null)).Status);

        using (var pending = await world.SendAsync(HttpMethod.Get, $"api/devices/approvals/{started.UserCode}", world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
            Assert.Contains("Smoke NAS", await pending.Content.ReadAsStringAsync());
        }
        using (var approve = await world.SendAsync(HttpMethod.Post, "api/devices/approvals", world.AliceToken, new ApproveDeviceCodeRequest(started.UserCode)))
            Assert.True(approve.IsSuccessStatusCode, await approve.Content.ReadAsStringAsync());

        var approved = await world.PostAsync<DeviceCodePollDto>("api/device-auth/device-code/poll", poll, null);
        Assert.Equal(DeviceCodeStatus.Approved, approved.Status);
        Assert.NotNull(await SignInAsync(approved.Device!.DeviceId, key));
    }

    [SkippableFact]
    public async Task ARevokedDevice_LosesItsTokenAndCannotSignIn_OthersKeepWorking()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var code = await world.PostAsync<EnrollmentCreatedDto>("api/devices/enrollments", new CreateEnrollmentRequest(), world.AliceToken);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phone = await world.PostAsync<EnrolledDto>("api/device-auth/enroll", new EnrollRequest(code.Code, "Lost phone", DevicePlatform.Android, PublicKey(key)), null);
        var token = (await SignInAsync(phone.DeviceId, key))!;
        Assert.Equal(HttpStatusCode.OK, await SelfAsync(token));

        using (var revoke = await world.SendAsync(HttpMethod.Delete, $"api/devices/{phone.DeviceId}", world.AliceToken))
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await SelfAsync(token));
        Assert.Null(await SignInAsync(phone.DeviceId, key));
        Assert.Equal(HttpStatusCode.OK, await SelfAsync(world.AliceDeviceToken));
    }
}
