using ASync.App.iOS;

namespace ASync.App.Tests;

/// <summary>What the activity log says when the app did not stay on the screen (src/ASync.App.iOS/Shared/IosPresence.cs).</summary>
public sealed class IosPresenceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("async-presence-").FullName;
    private readonly Clock _clock = new();
    private readonly List<string> _lines = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 24, 11, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test");
    }

    private IosPresence Start() => new(Path.Combine(_dir, "ios-in-front.json"), _clock, _lines.Add);

    [Fact]
    public void AnAppThatEndedInFront_SaysSoAtTheNextStart_Once()
    {
        var app = Start();
        app.InFront(blank: false);
        _clock.Now += TimeSpan.FromMinutes(20);
        app.InFront(blank: true);
        app.MemoryWarning();
        Assert.Empty(_lines);

        _clock.Now += TimeSpan.FromHours(1);
        Start();
        var line = Assert.Single(_lines);
        Assert.Contains("ended while it was open with the blank screen on, last seen 2026-12-24 12:20, after 20 min; iOS had warned 1 time(s)", line);
        Start();
        Assert.Single(_lines);
    }

    [Fact]
    public void LeavingTheScreen_IsWorthALineOnlyWithTheBlankScreen_AndIsNoCrash()
    {
        var app = Start();
        app.InFront(blank: false);
        app.Left();
        Assert.Empty(_lines);

        app.InFront(blank: true);
        _clock.Now += TimeSpan.FromMinutes(7);
        app.Left();
        app.MemoryWarning(); // in the background: nothing to remember
        app.Left();
        Assert.Contains("after 7 min: the device was locked, or another app opened", Assert.Single(_lines));
        Start();
        Assert.Single(_lines);
    }
}
