namespace ASync.Contracts;

/// <summary>
/// The link that adds a device: <c>async://pair?s=&lt;server&gt;&amp;c=&lt;code&gt;</c>, both percent-encoded, in any order. The
/// server makes it (the web UI's QR code and link hold it), the apps open it, and people may paste it into the code field
/// or pass it to <c>async-cli enroll</c>. See AGENTS.md "Device provisioning". Unknown parameters are ignored.
/// </summary>
public static class PairingLink
{
    public const string Scheme = "async";

    public static string Create(string server, string code) =>
        $"{Scheme}://pair?s={Uri.EscapeDataString(server)}&c={Uri.EscapeDataString(code)}";

    public static bool TryParse(string? text, out string server, out string code)
    {
        server = code = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        var question = trimmed.IndexOf('?');
        if (question < 0) return false;
        // Browsers and the OS may add the slash of an empty path: async://pair/?s=…
        if (!trimmed[..question].TrimEnd('/').Equals($"{Scheme}://pair", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var part in trimmed[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var value = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            switch (part[..eq].ToLowerInvariant())
            {
                case "s": server = value.Trim(); break;
                case "c": code = value.Trim(); break;
            }
        }
        return server.Length > 0 && code.Length > 0;
    }
}
