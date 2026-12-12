using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using ASync.Contracts;

namespace ASync.App.Desktop;

/// <summary>
/// Makes this program open <c>async://pair</c> links for the user. Only for the copies that have no other way to say so:
/// <list type="bullet">
/// <item>Windows (Setup.exe): <c>HKCU\Software\Classes\async</c>.</item>
/// <item>Linux AppImage: a hidden desktop entry in <c>~/.local/share/applications</c>, made the default with xdg-mime.</item>
/// <item>The .deb/.rpm say it in their desktop entry and macOS in the app's Info.plist: nothing to do.</item>
/// </list>
/// Written at every start (only when it changed), so a moved AppImage is found again; <see cref="Uninstaller"/> removes it.
/// </summary>
internal static class LinkHandler
{
    private const string EntryName = "ua.pp.chds.async-link.desktop";
    private const string ClassesKey = @"Software\Classes\" + PairingLink.Scheme;

    public static string EntryPath =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
            ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"), "applications", EntryName);

    public static void Register(IReadOnlyList<string> program)
    {
        if (OperatingSystem.IsWindows())
        {
            var command = WindowsCommand(program);
            if (RegisteredOnWindows() == command) return;
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ClassesKey);
            key.SetValue(null, "URL:ASync");
            key.SetValue("URL Protocol", "");
            using var open = key.CreateSubKey(@"shell\open\command");
            open.SetValue(null, command);
        }
        else if (OperatingSystem.IsLinux())
        {
            var entry = DesktopEntry(program);
            if (File.Exists(EntryPath) && File.ReadAllText(EntryPath) == entry) return;
            Directory.CreateDirectory(Path.GetDirectoryName(EntryPath)!);
            File.WriteAllText(EntryPath, entry);
            try
            {
                using var _ = Process.Start(new ProcessStartInfo("xdg-mime", ["default", EntryName, $"x-scheme-handler/{PairingLink.Scheme}"]) { UseShellExecute = false });
            }
            catch (System.ComponentModel.Win32Exception) { /* no xdg-utils: the desktop may still find the entry */ }
        }
    }

    /// <summary>Removes the registration when it is this program's; true when there was one.</summary>
    public static bool Unregister(IReadOnlyList<string> program)
    {
        if (OperatingSystem.IsWindows())
        {
            if (RegisteredOnWindows() != WindowsCommand(program)) return false;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(ClassesKey, throwOnMissingSubKey: false);
            return true;
        }
        if (!OperatingSystem.IsLinux() || !File.Exists(EntryPath) || File.ReadAllText(EntryPath) != DesktopEntry(program)) return false;
        File.Delete(EntryPath);
        return true;
    }

    public static string DesktopEntry(IReadOnlyList<string> program) => new StringBuilder()
        .Append("[Desktop Entry]\n")
        .Append("Type=Application\n")
        .Append("Name=ASync\n")
        .Append("Exec=").Append(string.Join(' ', program.Select(StartAtLogin.QuoteExec))).Append(" %u\n")
        .Append("Terminal=false\n")
        .Append("NoDisplay=true\n")
        .Append($"MimeType=x-scheme-handler/{PairingLink.Scheme};\n")
        .ToString();

    public static string WindowsCommand(IReadOnlyList<string> program) => string.Join(' ', program.Select(a => $"\"{a}\"")) + " \"%1\"";

    [SupportedOSPlatform("windows")]
    private static string? RegisteredOnWindows()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ClassesKey + @"\shell\open\command");
        return key?.GetValue(null) as string;
    }
}
