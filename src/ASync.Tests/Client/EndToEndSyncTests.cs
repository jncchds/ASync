using System.Net;
using System.Net.Http.Json;
using System.Text;
using ASync.Client.Core;
using ASync.Client.Core.Secrets;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using ASync.Tests.Engine;

namespace ASync.Tests.Client;

/// <summary>
/// End-to-end encrypted Mirror and two-way folders: one device sets the folder up with a passphrase, another unlocks it with
/// the recovery key, and both sync through the encrypted tree; the storage holds neither names nor contents in the clear.
/// </summary>
public sealed class EndToEndSyncTests : IDisposable
{
    private readonly TempDir _storage = new(), _a = new(), _b = new(), _storeA = new(), _storeB = new();

    public void Dispose()
    {
        foreach (var d in new[] { _storage, _a, _b, _storeA, _storeB }) d.Dispose();
    }

    /// <summary>Sign-in, and 204 for the rest (the device marks the folder set up).</summary>
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Calls = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add($"{request.Method.Method} {path}");
            object? body = path switch
            {
                "/api/device-auth/challenge" => new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(2)),
                "/api/device-auth/token" => new DeviceTokenDto("token", DateTime.UtcNow.AddMinutes(15)),
                _ => null,
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType(), options: AsyncApiClient.Json) });
        }
    }

    private static DeviceFolderDto Folder(SyncMode mode, bool ready, MirrorDirection direction = MirrorDirection.Upload) => new(
        7, "Private", mode, FolderEncryption.EndToEnd, FolderKind.Files, 60, [], new RetentionDto(0, 0, 0, 0, 0, 0, null), 30, 30, 1,
        ready, "", null, false, Layout: FolderLayout.Open) { Direction = direction };

    private static AsyncApiClient Api(Server server)
    {
        var (key, _) = DeviceIdentity.NewKeyPair();
        return new AsyncApiClient("http://server", new DeviceIdentity("http://server", Guid.NewGuid(), 1, "me", "laptop", key), server);
    }

    private async Task<SyncResult> SyncAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder, TempDir local, TempDir state)
    {
        // As the agent does: the decrypting view of the folder, with the keys this device unlocked.
        var open = await RepositoryAccess.OpenFolderAsync(api, store, folder, new LocalBackend(_storage.Path));
        return await new FolderSyncer(open.Live, local.Path, state.Path,
            new SyncOptions { Mode = folder.Mode, Direction = folder.Direction ?? MirrorDirection.Upload, DeviceName = "device" }).RunAsync();
    }

    private string StoredText() => string.Join("\n", Directory.EnumerateFiles(_storage.Path, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_storage.Path, f) + ":" + Encoding.Latin1.GetString(File.ReadAllBytes(f))));

    [Theory]
    [InlineData(SyncMode.TwoWay)]
    [InlineData(SyncMode.Mirror)]
    public async Task OneDeviceSetsUp_AnotherUnlocks_AndFilesTravelEncrypted(SyncMode mode)
    {
        var server = new Server();
        var api = Api(server);
        var storeA = new FileClientStore(_storeA.Path, PlainSecretProtector.Instance);
        var storeB = new FileClientStore(_storeB.Path, PlainSecretProtector.Instance);
        using var stateA = new TempDir();
        using var stateB = new TempDir();

        // Before its set-up, a device refuses to sync it.
        await Assert.ThrowsAsync<SyncRefusedException>(() => SyncAsync(api, storeA, Folder(mode, ready: false), _a, stateA));
        var recovery = await RepositoryAccess.InitializeEndToEndAsync(api, storeA, Folder(mode, ready: false), new LocalBackend(_storage.Path), "correct horse");
        Assert.Contains("POST /api/sync/folders/7/repository-ready", server.Calls);
        // Not unlocked on B yet: refused there too.
        await Assert.ThrowsAsync<SyncRefusedException>(() => SyncAsync(api, storeB, Folder(mode, ready: true), _b, stateB));
        await Assert.ThrowsAsync<WrongKeyException>(() =>
            RepositoryAccess.UnlockAsync(storeB, Folder(mode, ready: true), new LocalBackend(_storage.Path), "wrong horse"));
        await RepositoryAccess.UnlockAsync(storeB, Folder(mode, ready: true), new LocalBackend(_storage.Path), recovery);

        _a.File("plans/secret-plan.txt", "meet at noon"u8.ToArray());
        Assert.Equal(1, (await SyncAsync(api, storeA, Folder(mode, ready: true), _a, stateA)).Uploaded);
        var stored = StoredText();
        Assert.DoesNotContain("secret-plan", stored);
        Assert.DoesNotContain("meet at noon", stored);

        var down = Folder(mode, ready: true, MirrorDirection.Download);
        Assert.Equal(1, (await SyncAsync(api, storeB, down, _b, stateB)).Downloaded);
        Assert.Equal("meet at noon", File.ReadAllText(Path.Combine(_b.Path, "plans", "secret-plan.txt")));
        if (mode != SyncMode.TwoWay) return;

        // Two-way: B's change comes back to A.
        _b.File("plans/secret-plan.txt", "meet at one!"u8.ToArray(), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(1, (await SyncAsync(api, storeB, down, _b, stateB)).Uploaded);
        Assert.Equal(1, (await SyncAsync(api, storeA, Folder(mode, ready: true), _a, stateA)).Downloaded);
        Assert.Equal("meet at one!", File.ReadAllText(Path.Combine(_a.Path, "plans", "secret-plan.txt")));
    }
}
