using System.Reflection;
using ASync.Contracts;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// The oldest app this server works with. A device is asked at every sign-in (at least every 15 minutes) and when it enrolls: an older one is
/// refused with 426 and a message for its person, before it does anything with the folders.
/// </summary>
public sealed class ClientRequirements
{
    /// <summary>
    /// What this server's code needs. Raise it in the commit that drops support for older apps; <c>Clients:MinimumVersion</c> can only
    /// ask for more. Clients before 1.0 are not supported.
    /// </summary>
    public static readonly Version BuiltIn = new(1, 0, 0);

    public ClientRequirements(IConfiguration configuration) : this(configuration["Clients:MinimumVersion"], ServerVersion) { }

    internal ClientRequirements(string? setting, Version server)
    {
        Minimum = BuiltIn;
        if (string.IsNullOrWhiteSpace(setting)) return;
        var wanted = Parse(setting) ?? throw new InvalidOperationException($"Clients__MinimumVersion is not a version like 1.9.0: \"{setting}\".");
        // A newer one than the server itself would lock out every app there is.
        if (wanted > server) throw new InvalidOperationException($"Clients__MinimumVersion ({wanted}) is newer than this server ({server}). Update the server first.");
        if (wanted > Minimum) Minimum = wanted;
    }

    private static Version ServerVersion => Parse(typeof(ClientRequirements).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion) ?? new Version(int.MaxValue, 0, 0);

    public Version Minimum { get; }

    /// <summary>An app that does not say its version, or not one that can be read, is let through: a development build, say.</summary>
    public bool Accepts(string? appVersion) => Parse(appVersion) is not { } version || version >= Minimum;

    /// <summary>What to tell a device whose app is too old; null when it may go on.</summary>
    public UpdateRequiredDto? Refusal(string? appVersion) => Accepts(appVersion) ? null : new UpdateRequiredDto(
        $"ASync {Parse(appVersion)} is too old for this server, which needs {Minimum} or newer. Update ASync on this device to keep syncing.", Minimum.ToString());

    /// <summary>The version a person's device needs, for the web UI; null when it is new enough or was removed.</summary>
    public string? RequiredOf(Device device) => device.RevokedAt is null && !Accepts(device.AppVersion) ? Minimum.ToString() : null;

    /// <summary>With three numbers always: 1.9 and 1.9.0 are the same.</summary>
    private static Version? Parse(string? text) => Push.PushService.AppVersion(text) is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
}
