using System.Text.RegularExpressions;
using ASync.Contracts;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ASync.Api.Services;

/// <summary>
/// One line as it was logged, with the ids its message's arguments carry (<c>FolderId</c>, <c>DeviceId</c>, <c>UserId</c>).
/// <paramref name="Area"/>: the part of the server that wrote it.
/// </summary>
public sealed record ServerLogEntry(long Id, DateTimeOffset At, LogSeverity Level, string Area, string Message, string? Detail,
    int? FolderId, Guid? DeviceId, int? UserId)
{
    public LogSourceKind Kind => FolderId is not null ? LogSourceKind.Folder : DeviceId is not null ? LogSourceKind.Device : LogSourceKind.Server;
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

    public void Write(LogSeverity level, string area, string message, string? detail = null, int? folderId = null, Guid? deviceId = null, int? userId = null)
    {
        lock (_gate)
        {
            _ring[_next % Capacity] = new ServerLogEntry(_next, time.GetUtcNow(), level, area, message, detail, folderId, deviceId, userId);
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
            log.Write(Severity(logLevel), area, formatter(state, exception), exception?.ToString(), folder, device, user);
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
/// least <paramref name="MinLevel"/>, from <paramref name="Source"/> (a <see cref="ServerLogSourceDto.Key"/>), with
/// <paramref name="Text"/> in the message or its details; at most <paramref name="Limit"/> (1–1000), newest first.
/// </summary>
public sealed record ServerLogQuery(long? Before = null, long? After = null, LogSeverity MinLevel = LogSeverity.Information, string? Source = null,
    string? Text = null, int Limit = 300);

/// <summary>Answers the Log page: filters the <see cref="ServerLog"/> and puts names in place of ids.</summary>
public sealed class ServerLogService(ServerLog log, AppDbContext db, IMemoryCache cache)
{
    /// <summary>How long a looked-up name is used; a renamed folder shows its new name after this.</summary>
    private static readonly TimeSpan NamesFor = TimeSpan.FromMinutes(1);

    public async Task<ServerLogPageDto> QueryAsync(ServerLogQuery q, CancellationToken ct)
    {
        var entries = log.Snapshot();
        var names = await NamesAsync(entries, ct);
        var limit = Math.Clamp(q.Limit, 1, 1000);
        var lines = new List<ServerLogLineDto>();
        foreach (var e in entries)
        {
            if (lines.Count == limit || e.Id <= q.After) break;
            if (e.Id >= q.Before || e.Level < q.MinLevel) continue;
            if (!string.IsNullOrEmpty(q.Source) && Key(e) != q.Source) continue;
            var message = names.Apply(e);
            if (!string.IsNullOrEmpty(q.Text) && !message.Contains(q.Text, StringComparison.OrdinalIgnoreCase)
                && e.Detail?.Contains(q.Text, StringComparison.OrdinalIgnoreCase) != true) continue;
            lines.Add(new ServerLogLineDto(e.Id, e.At, e.Level, e.Kind, names.Source(e), message, e.Detail));
        }
        return new ServerLogPageDto(lines, Sources(entries, names), ServerLog.Capacity, log.StartedAt);
    }

    private static string Key(ServerLogEntry e) => e.Kind switch
    {
        LogSourceKind.Folder => $"folder:{e.FolderId}",
        LogSourceKind.Device => $"device:{e.DeviceId}",
        _ => $"server:{e.Area}",
    };

    /// <summary>The filter's choices: folders, devices, then the server's parts, by name; two with one name also say whose they are.</summary>
    private static List<ServerLogSourceDto> Sources(List<ServerLogEntry> entries, Names names)
    {
        var all = entries.DistinctBy(Key).Select(e => (Entry: e, Label: names.Source(e))).ToList();
        var twice = all.GroupBy(s => (s.Entry.Kind, s.Label)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return all
            .Select(s => new ServerLogSourceDto(Key(s.Entry), s.Entry.Kind,
                twice.Contains((s.Entry.Kind, s.Label)) && names.Owner(s.Entry) is { } owner ? $"{s.Label} ({owner})" : s.Label))
            .OrderBy(s => s.Kind).ThenBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<Names> NamesAsync(List<ServerLogEntry> entries, CancellationToken ct) => new(
        await LookUpAsync("folder", entries.Select(e => e.FolderId), ids => db.Folders.Where(f => ids.Contains(f.Id))
            .Join(db.Users, f => f.UserId, u => u.Id, (f, u) => new Named<int>(f.Id, f.Name, u.Username)).ToListAsync(ct)),
        await LookUpAsync("device", entries.Select(e => e.DeviceId), ids => db.Devices.Where(d => ids.Contains(d.Id))
            .Join(db.Users, d => d.UserId, u => u.Id, (d, u) => new Named<Guid>(d.Id, d.Name, u.Username)).ToListAsync(ct)),
        await LookUpAsync("user", entries.Select(e => e.UserId), ids => db.Users.Where(u => ids.Contains(u.Id))
            .Select(u => new Named<int>(u.Id, u.Username, null)).ToListAsync(ct)));

    /// <summary>The names of these ids, from the cache or the database; an id whose row is gone is remembered as null.</summary>
    private async Task<Dictionary<T, Named<T>>> LookUpAsync<T>(string kind, IEnumerable<T?> wanted, Func<List<T>, Task<List<Named<T>>>> load) where T : struct
    {
        var found = new Dictionary<T, Named<T>>();
        var missing = new List<T>();
        foreach (var id in wanted.OfType<T>().Distinct())
            if (!cache.TryGetValue((nameof(ServerLog), kind, id), out Named<T>? known)) missing.Add(id);
            else if (known is not null) found[id] = known;
        if (missing.Count == 0) return found;
        foreach (var named in await load(missing)) found[named.Id] = named;
        foreach (var id in missing) cache.Set((nameof(ServerLog), kind, id), found.GetValueOrDefault(id), NamesFor);
        return found;
    }

    internal sealed record Named<T>(T Id, string Name, string? Owner);

    internal sealed record Names(Dictionary<int, Named<int>> Folders, Dictionary<Guid, Named<Guid>> Devices, Dictionary<int, Named<int>> Users)
    {
        private Named<int>? Folder(ServerLogEntry e) => e.FolderId is int id ? Folders.GetValueOrDefault(id) : null;
        private Named<Guid>? Device(ServerLogEntry e) => e.DeviceId is Guid id ? Devices.GetValueOrDefault(id) : null;

        public string Source(ServerLogEntry e) => e.Kind switch
        {
            LogSourceKind.Folder => Folder(e)?.Name ?? $"Folder {e.FolderId}",
            LogSourceKind.Device => Device(e)?.Name ?? $"Device {e.DeviceId}",
            _ => e.Area,
        };

        public string? Owner(ServerLogEntry e) => e.Kind == LogSourceKind.Folder ? Folder(e)?.Owner : Device(e)?.Owner;

        /// <summary>"folder 12" becomes folder "Docs", and so on for the line's own device and user; unknown ids stay.</summary>
        public string Apply(ServerLogEntry e)
        {
            var message = e.Message;
            if (Folder(e) is { } folder) message = Replace(message, "folder", $"{folder.Id}", folder.Name);
            if (Device(e) is { } device) message = Replace(message, "device", $"{device.Id}", device.Name);
            if (e.UserId is int id && Users.GetValueOrDefault(id) is { } user) message = Replace(message, "user", $"{id}", user.Name);
            return message;
        }

        private static string Replace(string message, string noun, string id, string name) =>
            Regex.Replace(message, $@"\b({noun}) {id}\b", m => $"{m.Groups[1].Value} \"{name}\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
