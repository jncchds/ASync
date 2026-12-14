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
