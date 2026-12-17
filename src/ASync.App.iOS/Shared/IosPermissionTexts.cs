namespace ASync.App.iOS;

/// <summary>The words of the iPhone's own rows in Settings → Permissions (<c>IosLocalNetwork.Permission</c>).</summary>
public static class IosPermissionTexts
{
    public const string LocalNetworkTitle = "Local network";

    public const string LocalNetworkBrief = "Allow this to reach a server on your home network.";

    public const string LocalNetworkInfo =
        "When your ASync server is on the same network as this iPhone (an address like 192.168.… or a .local name), iOS asks " +
        "before ASync may connect to it, and syncs fail without it. A server reached over the internet does not need it. Once " +
        "refused, turn it on in Settings › ASync › Local Network.";
}
