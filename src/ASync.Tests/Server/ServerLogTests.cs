using ASync.Api.Services;
using ASync.Contracts;
using Microsoft.Extensions.Logging;

namespace ASync.Tests.Server;

/// <summary>The server's in-memory log behind the web UI's Log page (the filters and names: Api/ApiLogTests).</summary>
public class ServerLogTests
{
    private readonly ServerLog _log = new(TimeProvider.System);

    [Fact]
    public void TheProvider_KeepsTheIds_TheAreaAndTheException_AndTheFactorysLevel()
    {
        var device = Guid.NewGuid();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(new ServerLogProvider(_log)));
        var logger = factory.CreateLogger<FolderMaintenanceService>();
        logger.LogInformation("Device {DeviceId} of user {UserId} in folder {FolderId}.", device, 3, 12);
        logger.LogError(new IOException("boom"), "Broken.");
        logger.LogDebug("not kept: below the factory's level");

        var lines = _log.Snapshot();
        Assert.Equal(2, lines.Count);
        Assert.Equal((LogSeverity.Error, "Broken.", LogSourceKind.Server), (lines[0].Level, lines[0].Message, lines[0].Kind));
        Assert.Contains("boom", lines[0].Detail);
        Assert.Equal((12, device, 3, "Folder maintenance", LogSourceKind.Folder),
            (lines[1].FolderId!.Value, lines[1].DeviceId!.Value, lines[1].UserId!.Value, lines[1].Area, lines[1].Kind));
    }

    [Theory]
    [InlineData("ASync.Api.Services.FolderMaintenanceService", "Folder maintenance")]
    [InlineData("ASync.Api.HostedServices.UsageScanner", "Usage")]
    [InlineData("ASync.Api.Controllers.AuthController", "Sign-in")]
    [InlineData("ASync.Api.Hubs.SyncHub", "Sync")]
    [InlineData("ASync.Api", "Server")]
    [InlineData("Microsoft.Hosting.Lifetime", "Server")]
    public void AnArea_IsWhatPeopleRead(string category, string area) => Assert.Equal(area, ServerLogProvider.AreaOf(category));

    [Fact]
    public void TheRing_KeepsTheLastCapacityLines_NewestFirst()
    {
        for (var i = 0; i < ServerLog.Capacity + 10; i++) _log.Write(LogSeverity.Information, "Server", "x");
        var lines = _log.Snapshot();
        Assert.Equal(ServerLog.Capacity, lines.Count);
        Assert.Equal((ServerLog.Capacity + 10L, 11L), (lines[0].Id, lines[^1].Id));
    }
}
