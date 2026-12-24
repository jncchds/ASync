using ASync.Contracts;
using System.Runtime.CompilerServices;

namespace ASync.Agent.Control;

/// <summary>
/// Talks to a running agent. <see cref="TryConnectAsync"/> returns null when no agent listens, so callers can fall back
/// to doing the work themselves. One request at a time per client; <see cref="SubscribeAsync"/> opens its own connection.
/// </summary>
public sealed class ControlClient : IAsyncDisposable
{
    private readonly ControlConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _nextId;

    private ControlClient(ControlEndpoint endpoint, ControlConnection connection, HelloDto hello)
    {
        Endpoint = endpoint;
        _connection = connection;
        Hello = hello;
    }

    public ControlEndpoint Endpoint { get; }

    /// <summary>What the agent said when the client connected (protocol version, agent version, process, mode).</summary>
    public HelloDto Hello { get; }

    /// <summary>Connects to the agent of <paramref name="configDirectory"/> (see <see cref="ControlEndpoint.Discover"/>), or null.</summary>
    public static Task<ControlClient?> TryConnectAsync(string configDirectory, CancellationToken ct = default) =>
        // Nothing listening is known at once; the time is for an agent on a busy computer.
        TryConnectAsync(ControlEndpoint.Discover(configDirectory), TimeSpan.FromSeconds(10), ct);

    public static async Task<ControlClient?> TryConnectAsync(ControlEndpoint endpoint, TimeSpan timeout, CancellationToken ct = default)
    {
        var stream = await ControlTransport.TryConnectAsync(endpoint, timeout, ct);
        if (stream is null) return null;
        var connection = new ControlConnection(stream);
        try
        {
            await connection.WriteAsync(new ControlRequest { Id = 0, Op = ControlProtocol.Ops.Hello }, ControlJsonContext.Default.ControlRequest, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout + TimeSpan.FromSeconds(3));
            var answer = await connection.ReadAsync(ControlJsonContext.Default.ControlResponse, limit.Token);
            if (answer?.Hello is not { } hello) throw new IOException("The agent closed the control connection.");
            return new ControlClient(endpoint, connection, hello);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            await connection.DisposeAsync();
            return null; // something listens there but does not answer: treat as no agent
        }
    }

    /// <summary>Sends a request and returns its response; throws <see cref="ControlException"/> with the agent's error.</summary>
    public async Task<ControlResponse> SendAsync(ControlRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = Interlocked.Increment(ref _nextId);
            await _connection.WriteAsync(request with { Id = id }, ControlJsonContext.Default.ControlRequest, ct);
            var response = await _connection.ReadAsync(ControlJsonContext.Default.ControlResponse, ct)
                           ?? throw new ControlException("The agent closed the connection (did it stop?).");
            if (response.Id != id) throw new InvalidDataException($"The agent answered request {response.Id}, not {id}.");
            if (!response.Ok) throw new ControlException(response.Error ?? "The agent refused the request.", response.Refused);
            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentStatusDto> StatusAsync(CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Status }, ct)).Status ?? throw new InvalidDataException("No status in the answer.");

    /// <summary><paramref name="ignore"/>: the run conditions the run ignores (null: all).</summary>
    public async Task<List<FolderRunDto>> SyncAsync(int? folderId, bool allowMassDelete = false, CancellationToken ct = default, RunConditionsDto? ignore = null) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Sync, FolderId = folderId, AllowMassDelete = allowMassDelete, Ignore = ignore }, ct)).Results ?? [];

    public async Task<string> SetPausedAsync(int folderId, bool paused, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = paused ? ControlProtocol.Ops.Pause : ControlProtocol.Ops.Resume, FolderId = folderId }, ct)).Message ?? "";

    public async Task<string> SetPathAsync(int folderId, string path, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetPath, FolderId = folderId, Path = path }, ct)).Message ?? "";

    public async Task<string> UnlockAsync(int folderId, string secret, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Unlock, FolderId = folderId, Secret = secret }, ct)).Message ?? "";

    /// <summary>Enrolls this device with an add-device code; the agent keeps the identity. Returns its new status.</summary>
    public async Task<AgentStatusDto> EnrollAsync(string server, string code, string name, DevicePlatform platform, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Enroll, Server = server, Code = code, Name = name, Platform = platform }, ct)).Status
        ?? throw new InvalidDataException("No status in the answer.");

    /// <summary>Starts the device-code flow: show the code, open the link; the agent waits for the approval.</summary>
    public async Task<PendingEnrollmentDto> StartDeviceCodeAsync(string server, string name, DevicePlatform platform, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.DeviceCode, Server = server, Name = name, Platform = platform }, ct)).Enrollment
        ?? throw new InvalidDataException("No enrollment in the answer.");

    public async Task<string> SetConditionsAsync(int folderId, RunConditionsDto conditions, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetConditions, FolderId = folderId, Conditions = conditions }, ct)).Message ?? "";

    /// <summary>Sets up a new end-to-end folder; returns its recovery key.</summary>
    public async Task<string> InitEncryptionAsync(int folderId, string passphrase, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.InitEncryption, FolderId = folderId, Secret = passphrase }, ct)).RecoveryKey
        ?? throw new InvalidDataException("No recovery key in the answer.");

    public async Task<string> SetBrowsingAsync(bool enabled, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetBrowsing, Enabled = enabled }, ct)).Message ?? "";

    public async Task<DeviceFolderOptionsDto> FolderOptionsAsync(CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.FolderOptions }, ct)).FolderOptions
        ?? throw new InvalidDataException("No folder options in the answer.");

    public async Task<FolderAddedDto> CreateFolderAsync(DeviceCreateFolderRequest request, CancellationToken ct = default) =>
        Added(await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.CreateFolder, NewFolder = request }, ct));

    public async Task<FolderAddedDto> JoinFolderAsync(int folderId, string path, MirrorDirection? direction, string[]? excludes = null, CancellationToken ct = default) =>
        Added(await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.JoinFolder, FolderId = folderId, Path = path, Direction = direction, Excludes = excludes }, ct));

    public async Task<string> SetExcludesAsync(int folderId, string[] excludes, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetExcludes, FolderId = folderId, Excludes = excludes }, ct)).Message ?? "";

    public async Task<LogPageDto> LogsAsync(LogQueryDto query, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Logs, LogQuery = query }, ct)).Logs
        ?? throw new InvalidDataException("No log lines in the answer.");

    public async Task<DeviceLogReply> LogFileAsync(DeviceLogRequest request, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.LogFile, Levels = request.Levels }, ct)).LogFile
        ?? throw new InvalidDataException("No log in the answer.");

    public async Task<string> LeaveFolderAsync(int folderId, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.LeaveFolder, FolderId = folderId }, ct)).Message ?? "";

    public async Task<MediaLibraryDto> MediaLibraryAsync(CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.MediaLibrary }, ct)).MediaLibrary
        ?? throw new InvalidDataException("No photo library in the answer.");

    public async Task<string> SetMediaAsync(int folderId, MediaSelectionDto media, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetMedia, FolderId = folderId, Media = media }, ct)).Message ?? "";

    public async Task<FolderAddedDto> JoinPhotosAsync(int folderId, MediaSelectionDto media, CancellationToken ct = default) =>
        Added(await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.JoinFolder, FolderId = folderId, Media = media }, ct));

    public async Task<List<MediaSnapshotDto>> MediaSnapshotsAsync(int folderId, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.MediaSnapshots, FolderId = folderId }, ct)).MediaSnapshots ?? [];

    public async Task<string> RestoreMediaAsync(int folderId, string? snapshot, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.RestoreMedia, FolderId = folderId, Snapshot = snapshot }, ct)).Message ?? "";

    public async Task<CollectionListDto> CollectionListAsync(FolderKind kind, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.CollectionList, Kind = kind }, ct)).Collections
        ?? throw new InvalidDataException("No list in the answer.");

    public async Task<string> SetCollectionsAsync(int folderId, CollectionSelectionDto collections, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.SetCollections, FolderId = folderId, Collections = collections }, ct)).Message ?? "";

    public async Task<FolderAddedDto> JoinCollectionsAsync(int folderId, CollectionSelectionDto collections, CancellationToken ct = default) =>
        Added(await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.JoinFolder, FolderId = folderId, Collections = collections }, ct));

    public async Task<List<MediaSnapshotDto>> CollectionSnapshotsAsync(int folderId, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.CollectionSnapshots, FolderId = folderId }, ct)).MediaSnapshots ?? [];

    public async Task<string> RestoreCollectionsAsync(int folderId, string? snapshot, string? target, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.RestoreCollections, FolderId = folderId, Snapshot = snapshot, Target = target }, ct)).Message ?? "";

    private static FolderAddedDto Added(ControlResponse r) =>
        new(r.FolderId ?? throw new InvalidDataException("No folder in the answer."), r.Message ?? "", r.RecoveryKey);

    public async Task<string> CancelAsync(int? folderId, CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Cancel, FolderId = folderId }, ct)).Message ?? "";

    /// <summary>Forgets this device's identity (sign out of this device).</summary>
    public async Task<string> ForgetAsync(CancellationToken ct = default) =>
        (await SendAsync(new ControlRequest { Op = ControlProtocol.Ops.Forget }, ct)).Message ?? "";

    /// <summary>
    /// The agent's events on a connection of their own: a <see cref="ControlEventKinds.Status"/> event first, then every
    /// change, until <paramref name="ct"/> is cancelled or the agent stops.
    /// </summary>
    public async IAsyncEnumerable<ControlEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var stream = await ControlTransport.TryConnectAsync(Endpoint, TimeSpan.FromSeconds(2), ct)
                     ?? throw new ControlException("The agent is not running any more.");
        await using var connection = new ControlConnection(stream);
        await connection.WriteAsync(new ControlRequest { Id = 1, Op = ControlProtocol.Ops.Subscribe }, ControlJsonContext.Default.ControlRequest, ct);
        var ack = await connection.ReadAsync(ControlJsonContext.Default.ControlResponse, ct);
        if (ack is not { Ok: true }) throw new ControlException(ack?.Error ?? "The agent refused the subscription.");
        while (true)
        {
            ControlEventMessage? message;
            try { message = await connection.ReadAsync(ControlJsonContext.Default.ControlEventMessage, ct); }
            catch (IOException) { yield break; }
            if (message is null) yield break;
            yield return message.Event;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
