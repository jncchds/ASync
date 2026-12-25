using System.Net;
using System.Net.Http.Json;
using ASync.Client.Core;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Storage;
using ASync.Tests.Engine;
using static ASync.Tests.Client.RunGuardTests;

namespace ASync.Tests.Client;

/// <summary>
/// How a run gives its new files to the phone's system (<see cref="GatewayHandOff"/>), without a server: what is asked of it, in which order files
/// are read, and what is left when the run is stopped. The uploads themselves are in ApiTicketUploadTests.
/// </summary>
public sealed class GatewayHandOffTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private readonly TempDir _dir = new();
    private readonly Server _server = new();
    private readonly AsyncApiClient _api;

    public GatewayHandOffTests()
    {
        var identity = new DeviceIdentity("http://127.0.0.1:9", Guid.NewGuid(), 1, "me", "phone", DeviceIdentity.NewKeyPair().PrivateKey);
        _api = new AsyncApiClient(identity.ServerUrl, identity, _server);
    }

    public void Dispose()
    {
        _api.Dispose();
        _dir.Dispose();
    }

    /// <summary>Signs the device in and gives a ticket for whatever is asked; counts the uploads in parts that are started.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public int Started;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/ticket-uploads", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Started);
                return Json(new UploadSessionDto(Guid.NewGuid(), (int)(32 * MB), 4, []));
            }
            if (!path.EndsWith("/upload-tickets", StringComparison.Ordinal)) return SignIn(path) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            var asked = await request.Content!.ReadFromJsonAsync<UploadTicketsRequest>(AsyncApiClient.Json, ct);
            return Json(new UploadTicketsDto([.. asked!.Files.Select(f => f.Path)], DateTimeOffset.UtcNow.AddDays(1)));
        }
    }

    private sealed class Phone(string spool) : ISystemUploads
    {
        public List<SystemUpload> Queued { get; } = [];
        public long Space { get; set; } = 1024 * MB;
        public bool Busy { get; set; }
        public string SpoolDirectory => spool;
        public (int Files, long Bytes) Room() { lock (Queued) return (500 - Queued.Count, Space - Queued.Sum(q => q.BodySize)); }
        public bool HasRoom => true;
        public bool IsBusy => Busy || Queued.Count > 0;
        public bool IsPaused => false;
        public IReadOnlyCollection<int> PartsOf(int folderId, OfferedUpload file) => [];
        public IReadOnlyCollection<HandedUpload> Of(int folderId) => [.. Queued.Select(q => new HandedUpload(q.Path, q.Size, q.Modified, false))];
        public void Recorded(int folderId, IReadOnlyCollection<string> paths) { }
        public void Cancel(int? folderId) { }

        public bool Enqueue(SystemUpload upload)
        {
            lock (Queued) Queued.Add(upload);
            return true;
        }
    }

    private Phone NewPhone() => new(Path.Combine(_dir.Path, "spool"));

    private GatewayHandOff HandOff(Phone phone) =>
        new(_api, 7, new LocalBackend(Directory.CreateDirectory(Path.Combine(_dir.Path, "live")).FullName), phone, unmeteredOnly: false);

    private static OfferedUpload[] Files(int count, long size = 10) => [.. Enumerable.Range(1, count).Select(i => new OfferedUpload($"{i:000}.jpg", size, 1))];

    [Fact]
    public async Task WithoutRoomForAPart_LargeFilesOnlyWait_TheServerIsNotAsked_AndTheOfferSoonEnds()
    {
        var phone = NewPhone();
        (phone.Space, phone.Busy) = (5 * MB, true); // nearly full: enough for photos, not for a part
        var handOff = HandOff(phone);
        var offered = 0;
        OfferedUpload[] files = [new("first.jpg", 10, 1), .. Files(700, 100 * MB), new("last.jpg", 10, 1)];
        var taken = await handOff.OfferAsync(files, _ => { offered++; return new MemoryStream(new byte[10]); }, CancellationToken.None);

        Assert.Equal("first.jpg", Assert.Single(phone.Queued).Path);
        Assert.Equal((0, 1), (_server.Started, offered));
        Assert.Equal(50, handOff.Waiting.Count);
        Assert.Equal(["first.jpg", .. handOff.Waiting], taken); // the run leaves them alone, but does not take them for handed over

        // Nothing on its way that would make room: the run does them itself.
        phone.Queued.Clear();
        phone.Busy = false;
        Assert.Empty(await handOff.OfferAsync(Files(3, 100 * MB), _ => throw new InvalidOperationException("not read"), CancellationToken.None));
        Assert.Empty(handOff.Waiting);

        phone.Space = 1024 * MB; // with room they are started
        await handOff.OfferAsync(Files(1, 100 * MB), _ => new MemoryStream(new byte[1]), CancellationToken.None);
        Assert.Equal(1, _server.Started);
    }

    [Fact]
    public async Task AFileThatComesSlowly_DoesNotHoldUpTheOthers()
    {
        var phone = NewPhone();
        var slow = new TaskCompletionSource();
        var offer = HandOff(phone).OfferAsync(Files(30), path => path == "003.jpg" ? new SlowStream(slow.Task) : new MemoryStream(new byte[10]), CancellationToken.None);
        for (var i = 0; i < 500 && phone.Queued.Count < 24; i++) await Task.Delay(20);
        Assert.InRange(phone.Queued.Count, 24, 29);
        Assert.DoesNotContain(phone.Queued, q => q.Path == "003.jpg");
        Assert.Equal("001.jpg", phone.Queued[0].Path); // alone and first, so that something is on its way at once

        slow.SetResult();
        Assert.Equal(30, (await offer.WaitAsync(TimeSpan.FromSeconds(20))).Count);
        Assert.Equal(30, Directory.GetFiles(phone.SpoolDirectory).Length); // the bodies, nothing left of reading them
    }

    [Fact]
    public async Task AStoppedOffer_EndsSoon_AndLeavesOnlyWhatTheSystemHas()
    {
        var phone = NewPhone();
        using var stop = new CancellationTokenSource();
        var offer = HandOff(phone).OfferAsync(Files(30), path => path == "003.jpg" ? new SlowStream(new TaskCompletionSource().Task) : new MemoryStream(new byte[10]), stop.Token);
        for (var i = 0; i < 500 && phone.Queued.Count < 24; i++) await Task.Delay(20);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => offer.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(phone.Queued.Select(q => q.Body).Order(), Directory.GetFiles(phone.SpoolDirectory).Order());
    }

    /// <summary>Ten bytes that come once <paramref name="ready"/> is done.</summary>
    private sealed class SlowStream(Task ready) : MemoryStream(new byte[10])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await ready.WaitAsync(ct);
            return Read(buffer.Span);
        }
    }
}
