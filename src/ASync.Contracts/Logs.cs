namespace ASync.Contracts;

/// <summary>How bad a log line is, in the agent's log and the server's (Trace counts as Debug, Critical as Error).</summary>
public enum LogSeverity { Debug, Information, Warning, Error }

/// <summary>
/// One line of the server's log. <paramref name="Message"/> names folders, devices and people instead of their ids.
/// <paramref name="Source"/>: the folder or device it is about, else the server's part ("Usage", "Sign-in");
/// <paramref name="Detail"/>: the exception, if any; <paramref name="User"/>: whose folder, device or account it is. Both only in the
/// admins' log.
/// </summary>
public sealed record ServerLogLineDto(long Id, DateTimeOffset At, LogSeverity Level, LogSourceKind SourceKind, string Source, string Message,
    string? Detail = null, string? User = null);

public enum LogSourceKind { Folder, Device, Server, User }

/// <summary>A choice of the log page's source filter: <paramref name="Key"/> goes back as <c>source</c> ("folder:12", "device:…",
/// "server:Usage", and for admins "user:3": everything of one account). Admins get folders and devices as "username/name".</summary>
public sealed record ServerLogSourceDto(string Key, LogSourceKind Kind, string Label);

/// <summary>
/// Log lines, newest first, the sources in memory and how many lines the server keeps. <paramref name="StartedAt"/>: when this
/// log began; ids start again with it, so a page following an earlier one reloads.
/// </summary>
public sealed record ServerLogPageDto(List<ServerLogLineDto> Lines, List<ServerLogSourceDto> Sources, int Capacity, DateTimeOffset StartedAt);

// ── A device's own log ───────────────────────────────────────────────────────
//
// The web UI asks an online device for it over the hub (the client result "log"), the device's app asks its agent (the control
// operation "log-file"). Nothing is stored on the server.

/// <summary>Which lines of its log a device sends. Information includes Debug lines, if the device writes any.</summary>
public sealed record DeviceLogRequest(LogSeverity[] Levels);

/// <summary>The device's log as text, oldest line first, packed; or why there is none.</summary>
/// <param name="Packed">The text, UTF-8, gzip.</param>
/// <param name="Truncated">Older lines were left out: more than <see cref="DeviceLogLimits.MaxText"/>.</param>
public sealed record DeviceLogReply(byte[]? Packed = null, bool Truncated = false, DeviceBrowseRefusal? Refusal = null, string? Message = null);

/// <summary><c>GET /api/devices/{id}/log</c>.</summary>
public sealed record DeviceLogDto(string Text, bool Truncated);

public static class DeviceLogLimits
{
    /// <summary>Characters of log text in one answer; the newest are kept.</summary>
    public const int MaxText = 4_000_000;
    /// <summary>Packed bytes in one answer: as Base64 they fit one message of the hub (<see cref="BrowseLimits.MaxReplyBytes"/>) and of the control channel.</summary>
    public const int MaxPacked = 700_000;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static byte[] Pack(string text)
    {
        using var packed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal))
            gzip.Write(System.Text.Encoding.UTF8.GetBytes(text));
        return packed.ToArray();
    }

    /// <summary>The text of an answer. More than a device may send is refused (a small message can unpack to very much).</summary>
    public static string Unpack(byte[] packed)
    {
        using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress);
        using var text = new MemoryStream();
        var buffer = new byte[1 << 16];
        for (int read; (read = gzip.Read(buffer)) > 0;)
        {
            if (text.Length + read > MaxText * 4L) throw new InvalidDataException("The log is larger than a device may send.");
            text.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
    }
}
