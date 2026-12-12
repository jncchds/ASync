using ASync.Agent;
using ASync.Agent.Control;
using ASync.Contracts;
using Microsoft.Extensions.Logging;

namespace ASync.Tests.Agent;

/// <summary>The agent's in-memory log behind the app's Log page.</summary>
public class ActivityLogTests
{
    [Fact]
    public void Query_NewestFirst_FilteredByLevelSourceAndText()
    {
        var log = new ActivityLog();
        log.Write(LogSeverity.Debug, "agent", "Woken");
        log.Write(LogSeverity.Information, "Docs", "Listing the storage…");
        log.Write(LogSeverity.Warning, "Photos", "Could not read IMG_1.jpg");
        log.Write(LogSeverity.Information, "Docs", "Comparing the two sides…");

        Assert.Equal([4L, 3, 2], log.Query(new LogQueryDto()).Lines.Select(l => l.Id));
        Assert.Equal([4L, 3, 2, 1], log.Query(new LogQueryDto(MinLevel: LogSeverity.Debug)).Lines.Select(l => l.Id));
        Assert.Equal([4L, 2], log.Query(new LogQueryDto(Source: "Docs")).Lines.Select(l => l.Id));
        Assert.Equal([3L], log.Query(new LogQueryDto(Text: "img_")).Lines.Select(l => l.Id));
        Assert.Empty(log.Query(new LogQueryDto(Source: "DOCS")).Lines);
        Assert.Equal(["Docs", "Photos", "agent"], log.Query(new LogQueryDto()).Sources);
    }

    [Fact]
    public void Query_PagesBack_AndFollowsForward()
    {
        var log = new ActivityLog();
        for (var i = 0; i < 10; i++) log.Write(LogSeverity.Information, "agent", $"line {i + 1}");
        Assert.Equal([10L, 9, 8], log.Query(new LogQueryDto(Limit: 3)).Lines.Select(l => l.Id));
        Assert.Equal([7L, 6, 5], log.Query(new LogQueryDto(Before: 8, Limit: 3)).Lines.Select(l => l.Id));
        Assert.Equal([10L, 9], log.Query(new LogQueryDto(After: 8)).Lines.Select(l => l.Id));
        Assert.Empty(log.Query(new LogQueryDto(After: 10)).Lines);
    }

    [Fact]
    public void TheRing_KeepsTheLastCapacityLines()
    {
        var log = new ActivityLog();
        for (var i = 0; i < ActivityLog.Capacity + 10; i++) log.Write(LogSeverity.Information, "agent", "x");
        var all = log.Query(new LogQueryDto(Limit: 1000, Before: 12 + 1000));
        Assert.Equal(1000, all.Lines.Count);
        var oldest = log.Query(new LogQueryDto(Before: 20, Limit: 1000)).Lines;
        Assert.Equal([19L, 18, 17, 16, 15, 14, 13, 12, 11], oldest.Select(l => l.Id)); // 1–10 were overwritten
    }

    [Fact]
    public void TheProvider_NamesTheFolder_AndKeepsTheException()
    {
        var log = new ActivityLog();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(new ActivityLogProvider(log)));
        var logger = factory.CreateLogger("agent");
        logger.LogInformation("\"{Name}\": {Step}", "Docs", "Listing the storage…");
        logger.LogInformation("Syncing \"{Name}\" ({Mode}) at {Path}.", "Docs", "TwoWay", "C:\\Docs");
        logger.LogWarning("\"{Name}\" failed: {Message}", "Docs", "disk full");
        logger.LogError(new IOException("boom"), "Live updates are unavailable.");
        logger.LogDebug("not kept: below the factory's level");

        var lines = log.Query(new LogQueryDto(MinLevel: LogSeverity.Debug)).Lines;
        Assert.Equal(
        [
            ("agent", "Live updates are unavailable.", LogSeverity.Error),
            ("Docs", "Failed: disk full", LogSeverity.Warning),
            ("Docs", "Syncing \"Docs\" (TwoWay) at C:\\Docs.", LogSeverity.Information),
            ("Docs", "Listing the storage…", LogSeverity.Information),
        ], lines.Select(l => (l.Source, l.Message, l.Level)));
        Assert.Contains("System.IO.IOException: boom", lines[0].Detail);
    }
}
