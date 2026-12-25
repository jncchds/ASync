using System.Text.Json;
using ASync.Agent;
using ASync.Contracts;
using ASync.Tests.Engine;
using Microsoft.Extensions.Logging;

namespace ASync.Tests.Agent;

/// <summary>The log as a text to share: which lines, from which files, and that it fits one message.</summary>
public class LogExportTests
{
    private static readonly LogSeverity[] All = [LogSeverity.Error, LogSeverity.Warning, LogSeverity.Information];

    private static (string Text, DeviceLogReply Reply) Read(LogExport export, params LogSeverity[] levels)
    {
        var reply = export.Read(levels);
        return (DeviceLogLimits.Unpack(reply.Packed!), reply);
    }

    [Fact]
    public void TheFiles_OldestFirst_WithExceptions_AndOnlyTheLevelsAskedFor()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "async.log");
        File.WriteAllText(log + ".2", "2026-12-24 10:00:00 info: agent: first\n");
        File.WriteAllText(log + ".1", "2026-12-24 11:00:00 warn: agent: second secret.jpg\n2026-12-24 11:00:01 fail: agent: third\nSystem.IO.IOException: boom\n   at X\n");
        File.WriteAllText(log, "2026-12-24 12:00:00 info: agent: fourth\n2026-12-24 12:00:01 dbug: agent: fifth\n");
        var crash = Path.Combine(dir.Path, "crash.txt");
        File.WriteAllText(crash, "it crashed\n");
        var export = new LogExport(log, new ActivityLog(), "1.12.0", crash);

        var (text, reply) = Read(export, All);
        Assert.False(reply.Truncated);
        Assert.StartsWith("ASync 1.12.0, ", text);
        var order = new[] { "first", "second", "third", "IOException: boom", "   at X", "fourth", "fifth", "it crashed" }.Select(s => text.IndexOf(s, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);

        text = Read(export, LogSeverity.Error).Text;
        Assert.Contains("   at X", text);
        Assert.Contains("it crashed", text);
        Assert.DoesNotContain("secret.jpg", text);
        Assert.DoesNotContain("fourth", text);

        text = Read(export, LogSeverity.Warning).Text;
        Assert.Contains("secret.jpg", text);
        Assert.DoesNotContain("boom", text);
        Assert.DoesNotContain("it crashed", text);

        Assert.Equal(DeviceBrowseRefusal.Invalid, export.Read([]).Refusal);
    }

    [Fact]
    public async Task WhatTheAgentsLoggerWrites_IsRead_WhileItIsOpen()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "async.log");
        using var file = new RollingFileLoggerProvider(log);
        var logger = file.CreateLogger("agent");
        logger.LogWarning(new IOException("disk"), "a warning");
        logger.LogInformation("a line");
        var export = new LogExport(log, new ActivityLog(), "1");
        for (var i = 0; i < 100 && !Read(export, All).Text.Contains("a line"); i++) await Task.Delay(50);
        Assert.Contains("a line", Read(export, All).Text);
        var text = Read(export, LogSeverity.Warning).Text;
        Assert.Contains("System.IO.IOException: disk", text);
        Assert.DoesNotContain("a line", text);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")] // Windows
    public void AnAppThatStartsAgain_ShowsWhatTheFileHad_UnderTheSameSources(string newLine)
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "async.log");
        Assert.Empty(LogExport.Earlier(log));
        File.WriteAllText(log + ".1", "2026-12-24 11:00:00 info: agent: Live updates connected.\n");
        File.WriteAllText(log, """
            2026-12-24 12:00:00 warn: app: "Photos": iOS could not upload a.mov
            2026-12-24 12:00:01 fail: ASync.Client.Core.SyncAgent: "Docs": unexpected error.
            System.IO.IOException: boom
               at X

            """.ReplaceLineEndings(newLine));
        var earlier = LogExport.Earlier(log);
        Assert.Equal(3, earlier.Count);
        Assert.Single(LogExport.Earlier(log, most: 1));
        Assert.Equal(2, LogExport.Earlier(log, bytes: (int)new FileInfo(log).Length).Count);
        Assert.InRange(LogExport.Earlier(log, bytes: 120).Count, 0, 1); // the half entry at the start is left out

        var activity = new ActivityLog();
        foreach (var l in earlier) activity.WriteLine(l.Level, l.Category, l.Message, l.Detail, l.At);
        activity.Write(LogSeverity.Information, "agent", "new");
        var lines = activity.All();
        Assert.Equal([("agent", "Live updates connected."), ("Photos", "IOS could not upload a.mov"), ("Docs", "Unexpected error."), ("agent", "new")],
            lines.Select(l => (l.Source, l.Message)));
        Assert.Equal(new DateTime(2026, 12, 24, 12, 0, 1), lines[2].At.LocalDateTime);
        Assert.Equal("System.IO.IOException: boom\n   at X", lines[2].Detail);
        Assert.Equal([1, 2, 3, 4], lines.Select(l => l.Id));
    }

    [Fact]
    public async Task ThePhonesOwnLines_AreInTheFileAndOnTheLogPage_AlsoThoseFromBeforeTheAgent()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "async.log");
        File.WriteAllText(log, "2026-12-24 11:00:00 info: app: before\n");
        var echoed = new List<string>();
        var host = new HostLog(log, (level, message) => echoed.Add($"{level} {message}"));
        using var file = host.File;
        host.Write(LogSeverity.Information, "registered");
        var activity = new ActivityLog();
        host.Show(activity);
        host.Write(LogSeverity.Warning, "\"Photos\": iOS could not upload a.mov");
        Assert.Equal("before", Assert.Single(host.Earlier).Message);
        Assert.Equal([("app", LogSeverity.Information), ("Photos", LogSeverity.Warning)], activity.All().Select(l => (l.Source, l.Level)));
        Assert.Equal(["Information registered", "Warning \"Photos\": iOS could not upload a.mov"], echoed);
        var export = new LogExport(log, activity, "1");
        for (var i = 0; i < 100 && !Read(export, All).Text.Contains("a.mov"); i++) await Task.Delay(50);
        var text = Read(export, LogSeverity.Warning).Text;
        Assert.Contains(" warn: app: \"Photos\": iOS could not upload a.mov", text);
        Assert.DoesNotContain("registered", text);
    }

    [Fact]
    public void WithoutAFile_TheLinesInMemory()
    {
        var activity = new ActivityLog();
        activity.Write(LogSeverity.Information, "Docs", "Listing");
        activity.Write(LogSeverity.Error, "agent", "Bad", "the exception");
        var export = new LogExport(null, activity, "1");
        var text = Read(export, All).Text;
        Assert.Contains(" info: Docs: Listing\n", text);
        Assert.Contains(" fail: agent: Bad\nthe exception\n", text);
        Assert.DoesNotContain("Listing", Read(export, LogSeverity.Error).Text);
    }

    [Fact]
    public void ALongLog_KeepsTheNewestLines_AndFitsOneMessage()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "async.log");
        var random = new Random(1);
        var noise = new byte[150];
        using (var writer = new StreamWriter(log))
            for (var i = 0; i < 30_000; i++)
            {
                random.NextBytes(noise); // hardly packs at all
                writer.Write($"2026-12-24 12:00:00 info: agent: line {i} {Convert.ToBase64String(noise)}\n");
            }

        var (text, reply) = Read(new LogExport(log, new ActivityLog(), "1"), All);

        Assert.True(reply.Truncated);
        Assert.Contains("line 29999 ", text);
        Assert.DoesNotContain("line 0 ", text);
        Assert.Contains("Older lines are left out.", text);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(reply).Length, 1, BrowseLimits.MaxReplyBytes - 1000);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(reply).Length, 1, ASync.Agent.Control.ControlProtocol.MaxLineBytes - 1000);
    }

    [Fact]
    public void AnAnswerThatUnpacksToTooMuch_IsRefused() =>
        Assert.Throws<InvalidDataException>(() => DeviceLogLimits.Unpack(DeviceLogLimits.Pack(new string('x', DeviceLogLimits.MaxText * 4 + 1))));
}
