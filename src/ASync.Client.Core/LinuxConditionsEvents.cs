using Tmds.DBus.Protocol;

namespace ASync.Client.Core;

/// <summary>
/// Linux: follows NetworkManager (the Metered property among others) and UPower (the charger, the battery) on the system bus.
/// The signals only say "look again"; the values come from <see cref="DesktopConditions"/>. Without a system bus (a container)
/// or either service nothing arrives, and the agent's own looks remain.
/// </summary>
internal static class LinuxConditionsEvents
{
    private static readonly (string Service, string Path, string Interface)[] Sources =
    [
        ("org.freedesktop.NetworkManager", "/org/freedesktop/NetworkManager", "org.freedesktop.NetworkManager"),
        ("org.freedesktop.UPower", "/org/freedesktop/UPower", "org.freedesktop.UPower"),
        // All batteries as one: its state and percentage.
        ("org.freedesktop.UPower", "/org/freedesktop/UPower/devices/DisplayDevice", "org.freedesktop.UPower.Device"),
    ];

    /// <param name="followed">Told true once the signals are followed, false when the bus went away.</param>
    /// <param name="address">The bus, for the tests; null: the system bus.</param>
    public static IDisposable? Follow(Action changed, Action<bool> followed, string? address = null)
    {
        address ??= DBusAddress.System;
        if (string.IsNullOrEmpty(address)) return null;
        var bus = new DBusConnection(address);
        _ = FollowAsync(bus, changed, followed);
        return new Unwatch(() =>
        {
            followed(false);
            bus.Dispose();
        });
    }

    private static async Task FollowAsync(DBusConnection bus, Action changed, Action<bool> followed)
    {
        try
        {
            await bus.ConnectAsync().ConfigureAwait(false);
            foreach (var (service, path, name) in Sources)
                await bus.AddMatchAsync(new MatchRule
                {
                    Type = MessageType.Signal, Sender = service, Path = path,
                    Interface = "org.freedesktop.DBus.Properties", Member = "PropertiesChanged", Arg0 = name,
                }, n => { if (n.IsCompletion) return; changed(); }, emitOnCapturedContext: false).ConfigureAwait(false);
            followed(true);
            changed(); // what changed before the signals were followed
            await bus.DisconnectedAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* no system bus, or it refuses us: the agent looks by itself */ }
        finally { followed(false); }
    }
}
