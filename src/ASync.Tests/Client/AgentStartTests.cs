using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using ASync.Client.Core;
using ASync.Contracts;
using ASync.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Client;

/// <summary>
/// The agent's start on a phone that was woken for seconds: its folder list arrives though the live connection hangs, and
/// though the first request fails or is never answered.
/// </summary>
public sealed class AgentStartTests : IDisposable
{
    private readonly TempDir _dir = new();
    /// <summary>The live connection's server: it takes connections and never answers.</summary>
    private readonly TcpListener _silent = new(IPAddress.Loopback, 0);

    public AgentStartTests() => _silent.Start();

    public void Dispose()
    {
        _silent.Stop();
        _dir.Dispose();
    }

    private enum First { Answered, Failed, Unanswered }

    private sealed class FakeApi(First first) : HttpMessageHandler
    {
        private int _lists;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/sync/folders" && Interlocked.Increment(ref _lists) == 1)
            {
                if (first == First.Failed) throw new HttpRequestException("The network is not up yet.");
                if (first == First.Unanswered) await Task.Delay(Timeout.Infinite, ct);
            }
            object? body = path switch
            {
                "/api/device-auth/challenge" => new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(2)),
                "/api/device-auth/token" => new DeviceTokenDto("token", DateTime.UtcNow.AddMinutes(15)),
                "/api/sync/folders" => new List<DeviceFolderDto>(),
                _ => null,
            };
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType(), options: AsyncApiClient.Json) };
        }
    }

    [Theory]
    [InlineData(nameof(First.Answered))]
    [InlineData(nameof(First.Failed))]
    [InlineData(nameof(First.Unanswered))]
    public async Task The_folder_list_arrives_though_the_live_connection_hangs(string first)
    {
        var (key, _) = DeviceIdentity.NewKeyPair();
        var server = $"http://127.0.0.1:{((IPEndPoint)_silent.LocalEndpoint).Port}";
        using var api = new AsyncApiClient(server, new DeviceIdentity(server, Guid.NewGuid(), 1, "alice", "iphone", key), new FakeApi(Enum.Parse<First>(first)));
        await using var agent = new SyncAgent(api, new FileClientStore(_dir.Sub("store")), NullLogger.Instance)
        {
            RunAtStart = false, RunOnInterval = false, ConnectLimit = first == nameof(First.Unanswered) ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30),
        };
        using var stop = new CancellationTokenSource();
        var running = agent.RunAsync(stop.Token);

        var until = DateTime.UtcNow.AddSeconds(8);
        while (!agent.FoldersLoaded && DateTime.UtcNow < until) await Task.Delay(20);
        var loaded = agent.FoldersLoaded;
        await stop.CancelAsync();
        await running;

        Assert.True(loaded, "the folder list did not arrive");
    }
}
