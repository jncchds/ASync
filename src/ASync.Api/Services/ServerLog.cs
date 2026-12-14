using System.Text.RegularExpressions;
using ASync.Contracts;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ASync.Api.Services;

/// <summary>
/// One line as it was logged, with the ids its message's arguments carry (<c>FolderId</c>, <c>DeviceId</c>, <c>UserId</c>).
/// <paramref name="Area"/>: the part of the server that wrote it; <paramref name="Internal"/>: only for admins (<see cref="LogEvents.Internal"/>).
/// </summary>
public sealed record ServerLogEntry(long Id, DateTimeOffset At, LogSeverity Level, string Area, string Message, string? Detail,
    int? FolderId, Guid? DeviceId, int? UserId, bool Internal = false)
{
    public LogSourceKind Kind => FolderId is not null ? LogSourceKind.Folder : DeviceId is not null ? LogSourceKind.Device : LogSourceKind.Server;
}

/// <summary>Marks on log lines.</summary>
public static class LogEvents
{
    /// <summary>How the server works inside (upload ids, its own paths on a storage): in the admins' log, not in people's own.</summary>
    public static readonly EventId Internal = new(1, "Internal");
}

/// <summary>
/// The server's recent log lines, kept in memory for the web UI's Log page: a ring of the last <see cref="Capacity"/> lines
/// since the server started. The full history stays in the container's log. Filled by <see cref="ServerLogProvider"/>.
/// </summary>
public sealed class ServerLog(TimeProvider time)
{
    public const int Capacity = 5_000;

    private readonly ServerLogEntry?[] _ring = new ServerLogEntry?[Capacity];
    private readonly Lock _gate = new();
    private long _next = 1;

    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();

    public void Write(LogSeverity level, string area, string message, string? detail = null, int? folderId = null, Guid? deviceId = null, int? userId = null,
        bool isInternal = false)
    {
        lock (_gate)
        {
            _ring[_next % Capacity] = new ServerLogEntry(_next, time.GetUtcNow(), level, area, message, detail, folderId, deviceId, userId, isInternal);
            _next++;
        }
    }

    /// <summary>Every line in memory, newest first.</summary>
    public List<ServerLogEntry> Snapshot()
    {
        lock (_gate)
        {
            var lines = new List<ServerLogEntry>((int)Math.Min(_next, Capacity));
            for (var id = _next - 1; id >= Math.Max(1, _next - Capacity); id--) lines.Add(_ring[id % Capacity]!);
            return lines;
        }
    }
}

/// <summary>Copies what the server logs (after its level filters) into the <see cref="ServerLog"/>.</summary>
public sealed partial class ServerLogProvider(ServerLog log) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(log, AreaOf(categoryName));

    public void Dispose() { }

    /// <summary>A logger's category as people read it: "ASync.Api.Services.FolderMaintenanceService" → "Folder maintenance".</summary>
    internal static string AreaOf(string category)
    {
        if (!category.StartsWith("ASync.Api.", StringComparison.Ordinal)) return "Server"; // the host, ASP.NET Core, EF Core
        var name = category[(category.LastIndexOf('.') + 1)..];
        if (name is "AuthController" or "JwtTokenService" or "JwtKeyService") return "Sign-in";
        if (name is "SyncHub" or "SyncController" or "FolderMembershipService") return "Sync";
        if (name.StartsWith("Alert", StringComparison.Ordinal)) return "Alerts";
        var words = Capitals().Replace(Suffix().Replace(name, ""), " $1").ToLowerInvariant();
        return words.Length == 0 ? "Server" : char.ToUpperInvariant(words[0]) + words[1..];
    }

    [GeneratedRegex("(?<=.)(Service|Controller|Scheduler|Worker|Scanner|Monitor|Sender|Dispatcher|Sweeper)$")]
    private static partial Regex Suffix();

    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex Capitals();

    private sealed class Logger(ServerLog log, string area) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            int? folder = null, user = null;
            Guid? device = null;
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
                foreach (var (key, value) in values)
                    switch (key, value)
                    {
                        case ("FolderId", int id): folder = id; break;
                        case ("DeviceId", Guid id): device = id; break;
                        case ("UserId", int id): user = id; break;
                    }
            log.Write(Severity(logLevel), area, formatter(state, exception), exception?.ToString(), folder, device, user, eventId == LogEvents.Internal);
        }

        private static LogSeverity Severity(LogLevel level) => level switch
        {
            LogLevel.Trace or LogLevel.Debug => LogSeverity.Debug,
            LogLevel.Information => LogSeverity.Information,
            LogLevel.Warning => LogSeverity.Warning,
            _ => LogSeverity.Error,
        };
    }
}

/// <summary>
/// Which log lines: older than <paramref name="Before"/> (paging back) or newer than <paramref name="After"/> (following), at
/// least <paramref name="MinLevel"/>, about <paramref name="Source"/> (a <see cref="ServerLogSourceDto.Key"/>), with
/// <paramref name="Text"/> in the message, its details or the names it is about ("alice/laptop"); at most <paramref name="Limit"/> (1–1000), newest first.
/// </summary>
public sealed record ServerLogQuery(long? Before = null, long? After = null, LogSeverity MinLevel = LogSeverity.Information, string? Source = null,
    string? Text = null, int Limit = 300);

/// <summary>
/// Answers the Log pages: filters the <see cref="ServerLog"/> and puts names in place of ids. Admins see every line, with whose it is;
/// a person sees the lines about their own account, devices and folders, without the server's inner workings.
/// </summary>
public sealed partial class ServerLogService(ServerLog log, AppDbContext db, IMemoryCache cache)
{
    /// <summary>How long a looked-up name is used; a renamed folder shows its new name after this.</summary>
    private static readonly TimeSpan NamesFor = TimeSpan.FromMinutes(1);

    /// <param name="userId">Whose log; null: the admins', of every account.</param>
    public async Task<ServerLogPageDto> QueryAsync(ServerLogQuery q, int? userId, CancellationToken ct)
    {
        var entries = log.Snapshot();
        var names = await NamesAsync(entries, ct);
        if (userId is int person) entries = [.. entries.Where(e => !e.Internal && names.IsAbout(e, person))];
        var limit = Math.Clamp(q.Limit, 1, 1000);
        var lines = new List<ServerLogLineDto>();
        foreach (var e in entries)
        {
            if (lines.Count == limit || e.Id <= q.After) break;
            if (e.Id >= q.Before || e.Level < q.MinLevel) continue;
            if (!string.IsNullOrEmpty(q.Source) && !Matches(e, q.Source, names)) continue;
            var message = names.Apply(e);
            if (userId is not null) message = IncomingPath().Replace(message, "(an upload in progress)");
            var detail = userId is null ? e.Detail : null; // stack traces and the like
            if (!string.IsNullOrEmpty(q.Text) && !message.Contains(q.Text, StringComparison.OrdinalIgnoreCase)
                && detail?.Contains(q.Text, StringComparison.OrdinalIgnoreCase) != true
                && !names.Labels(e).Any(l => l.Contains(q.Text, StringComparison.OrdinalIgnoreCase))) continue;
            lines.Add(new ServerLogLineDto(e.Id, e.At, e.Level, e.Kind, names.Source(e), message, detail, userId is null ? names.Owner(e)?.Name : null));
        }
        return new ServerLogPageDto(lines, Sources(entries, names, all: userId is null), ServerLog.Capacity, log.StartedAt);
    }

    /// <summary>A name the server gave an upload until it is complete; nothing a person would recognise.</summary>
    [GeneratedRegex(@"\.async/incoming/[^\s""':]+")]
    private static partial Regex IncomingPath();

    /// <summary>Everything about a folder, device or account, whatever else the line is about; the server's parts: the lines about none of them.</summary>
    private static bool Matches(ServerLogEntry e, string source, Names names) =>
        source == $"folder:{e.FolderId}" || source == $"device:{e.DeviceId}" || (e.Kind == LogSourceKind.Server && source == $"server:{e.Area}")
        || (names.Owner(e) is { } owner && source == $"user:{owner.Id}");

    /// <summary>
    /// The filter's choices: folders, devices, the server's parts and (<paramref name="all"/>, for admins) people. There folders and devices
    /// are "username/name", since two people may both have a "laptop".
    /// </summary>
    private static List<ServerLogSourceDto> Sources(List<ServerLogEntry> entries, Names names, bool all)
    {
        string Label(Owned? owned, string unknown) => owned is null ? unknown : all ? $"{owned.Owner}/{owned.Name}" : owned.Name;
        var sources = entries.Select(e => e.FolderId).OfType<int>().Distinct()
            .Select(id => new ServerLogSourceDto($"folder:{id}", LogSourceKind.Folder, Label(names.Folders.GetValueOrDefault(id), $"Folder {id}")))
            .Concat(entries.Select(e => e.DeviceId).OfType<Guid>().Distinct()
                .Select(id => new ServerLogSourceDto($"device:{id}", LogSourceKind.Device, Label(names.Devices.GetValueOrDefault(id), $"Device {id}"))))
            .Concat(entries.Where(e => e.Kind == LogSourceKind.Server).Select(e => e.Area).Distinct()
                .Select(area => new ServerLogSourceDto($"server:{area}", LogSourceKind.Server, area)));
        if (all)
            sources = sources.Concat(entries.Select(names.Owner).OfType<Person>().Distinct()
                .Select(u => new ServerLogSourceDto($"user:{u.Id}", LogSourceKind.User, u.Name)));
        return [.. sources.OrderBy(s => s.Kind).ThenBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Key, StringComparer.Ordinal)];
    }

    private async Task<Names> NamesAsync(List<ServerLogEntry> entries, CancellationToken ct) => new(
        await LookUpAsync("folder", entries.Select(e => e.FolderId), async ids => (await db.Folders.Where(f => ids.Contains(f.Id))
            .Join(db.Users, f => f.UserId, u => u.Id, (f, u) => new { f.Id, f.Name, UserId = u.Id, u.Username }).ToListAsync(ct))
            .ToDictionary(f => f.Id, f => new Owned(f.Name, f.UserId, f.Username))),
        await LookUpAsync("device", entries.Select(e => e.DeviceId), async ids => (await db.Devices.Where(d => ids.Contains(d.Id))
            .Join(db.Users, d => d.UserId, u => u.Id, (d, u) => new { d.Id, d.Name, UserId = u.Id, u.Username }).ToListAsync(ct))
            .ToDictionary(d => d.Id, d => new Owned(d.Name, d.UserId, d.Username))),
        await LookUpAsync("user", entries.Select(e => e.UserId), async ids => (await db.Users.Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Username }).ToListAsync(ct))
            .ToDictionary(u => u.Id, u => new Owned(u.Username, u.Id, u.Username))));

    /// <summary>The names of these ids, from the cache or the database; an id whose row is gone is remembered as null.</summary>
    private async Task<Dictionary<T, Owned>> LookUpAsync<T>(string kind, IEnumerable<T?> wanted, Func<List<T>, Task<Dictionary<T, Owned>>> load) where T : struct
    {
        var found = new Dictionary<T, Owned>();
        var missing = new List<T>();
        foreach (var id in wanted.OfType<T>().Distinct())
            if (!cache.TryGetValue((nameof(ServerLog), kind, id), out Owned? known)) missing.Add(id);
            else if (known is not null) found[id] = known;
        if (missing.Count == 0) return found;
        foreach (var (id, named) in await load(missing)) found[id] = named;
        foreach (var id in missing) cache.Set((nameof(ServerLog), kind, id), found.GetValueOrDefault(id), NamesFor);
        return found;
    }

    /// <summary>A folder's, device's or person's name, and whose it is (a person's: their own).</summary>
    internal sealed record Owned(string Name, int OwnerId, string Owner);

    internal sealed record Person(int Id, string Name);

    internal sealed record Names(Dictionary<int, Owned> Folders, Dictionary<Guid, Owned> Devices, Dictionary<int, Owned> Users)
    {
        private Owned? Folder(ServerLogEntry e) => e.FolderId is int id ? Folders.GetValueOrDefault(id) : null;
        private Owned? Device(ServerLogEntry e) => e.DeviceId is Guid id ? Devices.GetValueOrDefault(id) : null;
        private Owned? User(ServerLogEntry e) => e.UserId is int id ? Users.GetValueOrDefault(id) : null;

        public string Source(ServerLogEntry e) => e.Kind switch
        {
            LogSourceKind.Folder => Folder(e)?.Name ?? $"Folder {e.FolderId}",
            LogSourceKind.Device => Device(e)?.Name ?? $"Device {e.DeviceId}",
            _ => e.Area,
        };

        public Person? Owner(ServerLogEntry e) => (Folder(e) ?? Device(e) ?? User(e)) is { } owned ? new Person(owned.OwnerId, owned.Owner) : null;

        /// <summary>Whether the line is this person's: something in it is theirs, and nothing in it somebody else's.</summary>
        public bool IsAbout(ServerLogEntry e, int userId)
        {
            Owned?[] about = [Folder(e), Device(e), User(e)];
            return about.Any(o => o is not null) && about.All(o => o is null || o.OwnerId == userId);
        }

        /// <summary>What the line is about as "username/name", for the text filter.</summary>
        public IEnumerable<string> Labels(ServerLogEntry e) => new[] { Folder(e), Device(e) }.OfType<Owned>().Select(o => $"{o.Owner}/{o.Name}");

        /// <summary>"folder 12" becomes folder "Docs", and so on for the line's own device and user; unknown ids stay.</summary>
        public string Apply(ServerLogEntry e)
        {
            var message = e.Message;
            if (Folder(e) is { } folder) message = Replace(message, "folder", $"{e.FolderId}", folder.Name);
            if (Device(e) is { } device) message = Replace(message, "device", $"{e.DeviceId}", device.Name);
            if (User(e) is { } user) message = Replace(message, "user", $"{e.UserId}", user.Name);
            return message;
        }

        private static string Replace(string message, string noun, string id, string name) =>
            Regex.Replace(message, $@"\b({noun}) {id}\b", m => $"{m.Groups[1].Value} \"{name}\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
