using System.Globalization;
using ASync.Agent.Control;
using ASync.App.ViewModels;
using ASync.Contracts;

namespace ASync.App.Services;

/// <summary>
/// The pairing link of the web UI's QR code: <c>async://pair?s=&lt;server&gt;&amp;c=&lt;code&gt;</c> (see AGENTS.md
/// "Device provisioning"). People may paste it into the code field.
/// </summary>
public static class PairingLink
{
    public static bool TryParse(string? text, out string server, out string code)
    {
        server = code = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("async://pair", StringComparison.OrdinalIgnoreCase)) return false;
        var query = trimmed.IndexOf('?') is var q and >= 0 ? trimmed[(q + 1)..] : "";
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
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

/// <summary>How the UI writes sizes, times and states (invariant digits, English text like the web UI).</summary>
public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>"12 photos, 3 videos"; "1 photo".</summary>
    public static string MediaCounts(int photos, int videos) =>
        $"{photos.ToString("N0", CultureInfo.CurrentCulture)} photo{(photos == 1 ? "" : "s")}" +
        (videos > 0 ? $", {videos.ToString("N0", CultureInfo.CurrentCulture)} video{(videos == 1 ? "" : "s")}" : "");

    /// <summary>"1 contact", "1,204 events".</summary>
    public static string Count(int n, string noun) => $"{n.ToString("N0", CultureInfo.CurrentCulture)} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>"just now", "5 min ago", "3 h ago", "2 days ago".</summary>
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var d = now - at;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h ago";
        var days = (int)d.TotalDays;
        return days == 1 ? "yesterday" : $"{days} days ago";
    }

    /// <summary>"now", "in 5 min", "in 3 h", "in 2 days".</summary>
    public static string In(DateTimeOffset at, DateTimeOffset now)
    {
        var d = at - now;
        if (d < TimeSpan.FromMinutes(1)) return "now";
        if (d < TimeSpan.FromHours(1)) return $"in {(int)Math.Ceiling(d.TotalMinutes)} min";
        if (d < TimeSpan.FromDays(1)) return $"in {(int)d.TotalHours} h";
        return $"in {(int)d.TotalDays} days";
    }

    // ── The web UI's labels (src/async-ui/src/utils): the same words for the same things ──

    public static string Mode(SyncMode mode) => mode switch
    {
        SyncMode.TwoWay => "Two-way sync",
        SyncMode.Mirror => "Mirror",
        _ => "Backup",
    };

    /// <summary>"Two-way sync", "Backup · Photos &amp; videos" (the web's folderTypeLabel).</summary>
    public static string FolderType(SyncMode mode, FolderKind kind) => kind switch
    {
        FolderKind.Photos => $"{Mode(mode)} · Photos & videos",
        FolderKind.Contacts => $"{Mode(mode)} · Contacts",
        FolderKind.Calendars => $"{Mode(mode)} · Calendars",
        _ => Mode(mode),
    };

    /// <summary>The folder's type pill: its type, plus how it is encrypted (the web's encryptionLabel).</summary>
    public static string FolderPill(SyncMode mode, FolderKind kind, FolderEncryption encryption) => encryption switch
    {
        FolderEncryption.EndToEnd => $"{FolderType(mode, kind)} · 🔒 End-to-end",
        FolderEncryption.Transport => $"{FolderType(mode, kind)} · 🔒 Encrypted",
        _ => FolderType(mode, kind),
    };

    public static string StorageType(StorageBackendType type) => type switch
    {
        StorageBackendType.Local => "Server disk",
        StorageBackendType.S3 => "S3-compatible",
        StorageBackendType.WebDav => "WebDAV / Nextcloud",
        StorageBackendType.Sftp => "SFTP",
        StorageBackendType.Smb => "SMB",
        _ => type.ToString(),
    };

    public static string Alert(AlertKind kind) => kind switch
    {
        AlertKind.Overdue => "Overdue",
        AlertKind.Failing => "Failing",
        AlertKind.CheckFailed => "Verify failed",
        AlertKind.PruneFailed => "Freeing space failed",
        AlertKind.QuotaWarning => "Nearly full",
        AlertKind.OverQuota => "Quota full",
        AlertKind.StorageFailing => "Storage failing",
        _ => kind.ToString(),
    };

    /// <summary>Amber for what needs attention soon (overdue, nearly full), red for the rest (the web's alertTone).</summary>
    public static PillKind AlertTone(AlertKind kind) => kind is AlertKind.Overdue or AlertKind.QuotaWarning ? PillKind.Warning : PillKind.Danger;

    public static string Progress(ProgressDto p)
    {
        var parts = new List<string>
        {
            p.TotalFiles is int total ? $"{p.Files} of {total} files" : $"{p.Files} files",
            p.TotalBytes is long totalBytes ? $"{Bytes(p.Bytes)} of {Bytes(totalBytes)}" : Bytes(p.Bytes),
        };
        return string.Join(" · ", parts);
    }
}
