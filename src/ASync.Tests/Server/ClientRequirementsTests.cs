using ASync.Api.Services;
using ASync.Core.Models;

namespace ASync.Tests.Server;

public class ClientRequirementsTests
{
    private static readonly Version Server = new(1, 10, 0);

    [Theory]
    [InlineData(null, "0.9.3", false)] // what the server itself needs
    [InlineData(null, "1.0.0", true)]
    [InlineData("1.9", "1.8.4", false)]
    [InlineData("1.9", "1.9.0", true)]
    [InlineData("v1.9.0", "1.9", true)]
    [InlineData("1.9.0", "1.10.0", true)] // numbers, not text
    [InlineData("1.9.0", "1.8.9-beta+abc", false)]
    [InlineData("0.5", "0.9.3", false)] // the setting only raises it
    [InlineData("1.9.0", null, true)] // unknown: let through
    [InlineData("1.9.0", "dev", true)]
    public void AnAppMustBeAtLeastTheMinimum(string? setting, string? app, bool accepted)
    {
        var requirements = new ClientRequirements(setting, Server);
        Assert.Equal(accepted, requirements.Accepts(app));
        Assert.Equal(accepted, requirements.Refusal(app) is null);
        Assert.Equal(accepted, requirements.RequiredOf(new Device { AppVersion = app }) is null);
        Assert.Null(requirements.RequiredOf(new Device { AppVersion = app, RevokedAt = DateTime.UtcNow }));
    }

    [Fact]
    public void TheRefusal_SaysBothVersions()
    {
        var refusal = new ClientRequirements("1.9", Server).Refusal("1.8.0")!;
        Assert.Equal("1.9.0", refusal.MinimumVersion);
        Assert.Contains("ASync 1.8.0 is too old", refusal.Message);
        Assert.Contains("1.9.0 or newer", refusal.Message);
    }

    [Theory]
    [InlineData("newest")]
    [InlineData("1.11.0")] // no app is newer than the server's own release
    public void AWrongSetting_IsRefused(string setting) =>
        Assert.Throws<InvalidOperationException>(() => new ClientRequirements(setting, Server));
}
