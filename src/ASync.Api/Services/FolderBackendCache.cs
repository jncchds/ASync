using System.Collections.Concurrent;
using ASync.Core.Models;
using ASync.Engine.Storage;

namespace ASync.Api.Services;

/// <summary>
/// Open back-end connections per folder, reused across gateway requests (an SFTP or SMB handshake per request would
/// be far too slow) and closed after a few idle minutes. A connection is replaced when the back-end's settings
/// change. Thread-safety of each connection is the back-end's own (SFTP/SMB serialise their operations).
/// It is also the gate for moving a folder's files (<see cref="FolderMoveService"/>): every use of a folder's storage starts here, so a
/// folder that is held, or whose move broke off, is refused (<see cref="FolderMovingException"/>), and uses under way are counted.
/// </summary>
public sealed class FolderBackendCache(IServiceScopeFactory scopes, TimeProvider clock, IHttpContextAccessor? http = null) : IAsyncDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(3);

    private sealed class Entry(IStorageBackend backend, DateTime version)
    {
        public IStorageBackend Backend { get; } = backend;
        public DateTime Version { get; } = version;
        public DateTime LastUsed { get; set; }
    }

    private readonly ConcurrentDictionary<int, Entry> _entries = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The folder's storage: its root on its back-end (inside the owner's area of a shared back-end).</summary>
    public async Task<IStorageBackend> GetAsync(Folder folder, CancellationToken ct = default)
    {
        var backend = folder.StorageBackend ?? throw new InvalidOperationException("Load the folder with its storage back-end.");
        var now = clock.GetUtcNow().UtcDateTime;
        // In use until the request is answered.
        var use = Enter(folder);
        if (http?.HttpContext is { } request) request.Response.RegisterForDispose(use);
        else use.Dispose();
        if (_entries.TryGetValue(folder.Id, out var entry) && entry.Version == backend.UpdatedAt)
        {
            entry.LastUsed = now;
            return entry.Backend;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_entries.TryGetValue(folder.Id, out entry) && entry.Version == backend.UpdatedAt)
            {
                entry.LastUsed = now;
                return entry.Backend;
            }
            if (entry is not null && _entries.TryRemove(folder.Id, out var stale)) await stale.Backend.DisposeAsync();

            await using var scope = scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<StorageBackendService>();
            var opened = new PrefixedBackend(service.OpenForUser(backend, folder.UserId, folder.StorageArea), folder.RootPath);
            _entries[folder.Id] = new Entry(opened, backend.UpdatedAt) { LastUsed = now };
            return opened;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A connection of the caller's own to the folder's storage, for long jobs (prune, check): the cached one is
    /// closed after a few minutes without a new request. The caller disposes it.
    /// </summary>
    public async Task<IStorageBackend> OpenDedicatedAsync(Folder folder)
    {
        var backend = folder.StorageBackend ?? throw new InvalidOperationException("Load the folder with its storage back-end.");
        var use = Enter(folder);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<StorageBackendService>();
            return new PrefixedBackend(service.OpenForUser(backend, folder.UserId, folder.StorageArea), folder.RootPath, onDispose: use.Dispose);
        }
        catch
        {
            use.Dispose();
            throw;
        }
    }

    // ── Moving a folder's files ───────────────────────────────────────────────

    private readonly Lock _usesLock = new();
    private readonly Dictionary<int, int> _uses = [];
    private readonly HashSet<int> _held = [];
    /// <summary>Where moved folders are now: a request that loaded its folder before the move must not write to the old place.</summary>
    private readonly Dictionary<int, string> _moved = [];

    private Use Enter(Folder folder)
    {
        lock (_usesLock)
        {
            if (_held.Contains(folder.Id) || FolderMoveService.IsMoving(folder) || (_moved.TryGetValue(folder.Id, out var area) && area != folder.StorageArea))
                throw new FolderMovingException();
            _uses[folder.Id] = _uses.GetValueOrDefault(folder.Id) + 1;
        }
        return new Use(this, folder.Id);
    }

    private sealed class Use(FolderBackendCache cache, int folderId) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) != 0) return;
            lock (cache._usesLock)
                if (--cache._uses[folderId] == 0) cache._uses.Remove(folderId);
        }
    }

    /// <summary>Refuses every new use of the folder's storage until <see cref="Release"/> or <see cref="MovedAsync"/>.</summary>
    public void Hold(int folderId) { lock (_usesLock) _held.Add(folderId); }

    public void Release(int folderId) { lock (_usesLock) _held.Remove(folderId); }

    /// <summary>Waits until nothing uses the folder's storage any more; false when that takes longer than <paramref name="wait"/>.</summary>
    public async Task<bool> QuietAsync(int folderId, TimeSpan wait, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; ; waited += TimeSpan.FromMilliseconds(100))
        {
            lock (_usesLock)
                if (!_uses.ContainsKey(folderId)) return true;
            if (waited >= wait) return false;
            await Task.Delay(100, ct);
        }
    }

    /// <summary>The folder's files are in <paramref name="area"/> now: it opens again, there.</summary>
    public async Task MovedAsync(int folderId, string area)
    {
        await ForgetAsync(folderId);
        lock (_usesLock)
        {
            _moved[folderId] = area;
            _held.Remove(folderId);
        }
    }

    /// <summary>Closes connections idle for a while (called periodically).</summary>
    public async Task SweepAsync()
    {
        var cutoff = clock.GetUtcNow().UtcDateTime - IdleTimeout;
        foreach (var (id, entry) in _entries)
            if (entry.LastUsed < cutoff && _entries.TryRemove(new KeyValuePair<int, Entry>(id, entry)))
                await entry.Backend.DisposeAsync();
    }

    public async Task ForgetAsync(int folderId)
    {
        if (_entries.TryRemove(folderId, out var entry)) await entry.Backend.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _entries.Values) await entry.Backend.DisposeAsync();
        _entries.Clear();
        _gate.Dispose();
    }
}

/// <summary>The folder's files are being moved on its storage: nobody may read or write them now. Answered with 503 (<c>FolderMovingFilter</c>).</summary>
public sealed class FolderMovingException() : Exception("The folder's files are being moved on the storage. Try again when that has finished.");
