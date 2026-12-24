using System.Net;
using System.Net.Http.Json;
using ASync.Api.Services;
using ASync.Contracts;

namespace ASync.Tests.Api;

/// <summary>
/// <c>POST /api/sync/attempts</c>: runs that did not go through and wake-ups as lines in the owner's log, and the network and
/// battery they carry (also with a finished run's report) on the Devices page.
/// </summary>
[Trait("Category", "Api")]
public class ApiDeviceActivityTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private static readonly DeviceStatusDto OnWifi = new(NetworkKind.WiFi, false, true, 82, false);

    private async Task<ServerLogPageDto> MyLogAsync(string query)
    {
        using var response = await world.SendAsync(HttpMethod.Get, $"api/log/mine{query}", world.AliceToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ServerLogPageDto>(ApiWorld.Json))!;
    }

    private async Task<DeviceDto> AliceDeviceAsync()
    {
        using var response = await world.SendAsync(HttpMethod.Get, "api/devices", world.AliceToken);
        return (await response.Content.ReadFromJsonAsync<List<DeviceDto>>(ApiWorld.Json))!.Single(d => d.Id == world.AliceDevice);
    }

    [SkippableFact]
    public async Task Attempts_AreLinesInTheOwnersLog_AndTheStatusIsOnTheDevicesPage()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var earlier = DateTime.UtcNow.AddHours(-2);
        using (var post = await world.SendAsync(HttpMethod.Post, "api/sync/attempts", world.AliceDeviceToken, new RunAttemptsRequest([
                   new(world.AliceFolder, RunAttemptOutcome.Waiting, "Waiting for Wi-Fi (this folder syncs only on unmetered networks)", "background refresh",
                       new DeviceStatusDto(NetworkKind.Cellular, true, false, 40, false), earlier),
                   new(null, RunAttemptOutcome.Woken, "Woken by the server (test): Docs: 1 up, 0 down, 0 deleted", "push test", OnWifi),
               ])))
            Assert.Equal(HttpStatusCode.NoContent, post.StatusCode);

        var lines = (await MyLogAsync($"?source=device:{world.AliceDevice}")).Lines.Select(l => l.Message).ToList();
        Assert.Contains(lines, l => l.StartsWith("Device \"alice-laptop\", folder \"Docs\": not started: Waiting for Wi-Fi", StringComparison.Ordinal)
                                    && l.Contains("started by: background refresh; mobile data, on battery, 40 %", StringComparison.Ordinal)
                                    && l.Contains("(happened 2 h 0 min earlier, sent later)", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Device \"alice-laptop\": Woken by the server (test)", StringComparison.Ordinal)
                                    && l.EndsWith("(started by: push test; Wi-Fi, charging, 82 %)", StringComparison.Ordinal));

        // The newest status is the device's.
        var status = (await AliceDeviceAsync()).Status!;
        Assert.Equal((NetworkKind.WiFi, true, 82), (status.Network, status.Charging, status.BatteryPercent));
        Assert.NotNull(status.ReportedAt);

        // A finished run carries it too, and its line says what started it.
        using (var report = await world.SendAsync(HttpMethod.Post, $"api/sync/folders/{world.AliceFolder}/report", world.AliceDeviceToken,
                   new SyncReportRequest(true, "3 up, 0 down", Trigger: "app opened", Status: OnWifi with { Charging = false, BatteryPercent = 14, BatteryLow = true })))
            report.EnsureSuccessStatusCode();
        Assert.Equal((false, 14, true), ((await AliceDeviceAsync()).Status!.Charging, (await AliceDeviceAsync()).Status!.BatteryPercent,
            (await AliceDeviceAsync()).Status!.BatteryLow));
        Assert.Contains((await MyLogAsync($"?source=folder:{world.AliceFolder}")).Lines,
            l => l.Message.EndsWith("3 up, 0 down (started by: app opened; Wi-Fi, on battery, 14 %, battery low)", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task Attempts_AreCheckedAndOnlyForDevices()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using (var empty = await world.SendAsync(HttpMethod.Post, "api/sync/attempts", world.AliceDeviceToken, new RunAttemptsRequest([])))
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var person = await world.SendAsync(HttpMethod.Post, "api/sync/attempts", world.AliceToken,
                   new RunAttemptsRequest([new(null, RunAttemptOutcome.Woken, "x")])))
            Assert.Equal(HttpStatusCode.Forbidden, person.StatusCode);

        // Someone else's folder: the line, without the folder.
        using (var other = await world.SendAsync(HttpMethod.Post, "api/sync/attempts", world.BobDeviceToken,
                   new RunAttemptsRequest([new(world.AliceFolder, RunAttemptOutcome.Skipped, "Another device is syncing; will retry")])))
            Assert.Equal(HttpStatusCode.NoContent, other.StatusCode);
        Assert.DoesNotContain((await MyLogAsync("")).Lines, l => l.Message.Contains("Another device is syncing; will retry", StringComparison.Ordinal)
                                                                  && l.Message.Contains("bob", StringComparison.Ordinal));
    }

    [Fact]
    public void Describe_SaysWhatTheDeviceKnows()
    {
        Assert.Equal("Wi-Fi, charging, 82 %", DeviceActivityService.Describe(OnWifi));
        Assert.Equal("metered network, on battery, battery low, Low Power Mode",
            DeviceActivityService.Describe(new DeviceStatusDto(Metered: true, Charging: false, BatteryLow: true, LowPowerMode: true)));
        Assert.Equal("network unknown", DeviceActivityService.Describe(new DeviceStatusDto()));
        Assert.Equal("", DeviceActivityService.Context(null, null));
    }

    [Fact]
    public void ALogLine_DoesNotRepeatItsVerb()
    {
        Assert.Equal("no longer charging (…)", DeviceActivityService.WithoutVerb("Stopped: no longer charging (…)", "stopped"));
        Assert.Equal("it continues on the next run", DeviceActivityService.WithoutVerb("Stopped; it continues on the next run", "stopped"));
        Assert.Equal("Stopped", DeviceActivityService.WithoutVerb("Stopped", "stopped"));
        Assert.Equal("Stopping soon", DeviceActivityService.WithoutVerb("Stopping soon", "stopped"));
        Assert.Equal("Waiting for Wi-Fi", DeviceActivityService.WithoutVerb("Waiting for Wi-Fi", "not started"));
    }
}
