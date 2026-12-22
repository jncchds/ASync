using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using ASync.Agent;
using ASync.Agent.Control;
using ASync.Client.Core;
using ASync.Contracts;
using ASync.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Client;

/// <summary>The server refuses an app that is too old (426): what the client keeps, how often it asks again, and that it recovers.</summary>
public class UpdateRequiredTests
{
    private sealed class Server : HttpMessageHandler
    {
        public string? Minimum = "2.0.0";
        public int SignIns;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("challenge", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(1))) });
            SignIns++;
            return Task.FromResult(Minimum is { } m
                ? new HttpResponseMessage(HttpStatusCode.UpgradeRequired) { Content = JsonContent.Create(new UpdateRequiredDto("Too old.", m)) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceTokenDto("token", DateTime.UtcNow.AddMinutes(15))) });
        }
    }

    [Fact]
    public async Task ARefusal_IsKept_AskedAgainOnlyAfterAWhile_AndClearedWhenItWorks()
    {
        var server = new Server();
        var clock = new Clock();
        var changes = 0;
        var (key, _) = SoftwareDeviceKeys.Instance.Create();
        using var api = new AsyncApiClient("https://server.example", new DeviceIdentity("https://server.example", Guid.NewGuid(), 1, "alice", "phone", key), server)
        {
            AppVersion = "1.10.0", Clock = clock, UpdateRequiredChanged = () => changes++,
        };
        var e = await Assert.ThrowsAsync<UpdateRequiredException>(() => api.GetTokenAsync());
        Assert.Equal(("Too old.", "2.0.0", HttpStatusCode.UpgradeRequired), (e.Message, e.MinimumVersion, e.Status));
        Assert.Equal("2.0.0", api.UpdateRequired?.MinimumVersion);
        await Assert.ThrowsAsync<UpdateRequiredException>(() => api.GetFoldersAsync()); // a run, right after
        await Assert.ThrowsAsync<UpdateRequiredException>(() => api.GetTokenAsync(forceRefresh: true)); // the live connection
        Assert.Equal((1, 1), (server.SignIns, changes));

        clock.Now += AsyncApiClient.UpdateRequiredRecheck;
        await Assert.ThrowsAsync<UpdateRequiredException>(() => api.GetTokenAsync());
        Assert.Equal((2, 1), (server.SignIns, changes)); // nothing new to tell

        server.Minimum = null; // the server's owner lowered it
        clock.Now += AsyncApiClient.UpdateRequiredRecheck;
        Assert.Equal("token", await api.GetTokenAsync());
        Assert.Equal((null, 2), (api.UpdateRequired, changes));
    }

    [Fact]
    public async Task TheAgent_SaysSoInItsStatus_AndNotifiesOnce_AlsoOverRestarts()
    {
        using var config = new TempDir();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url + "/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await listener.GetContextAsync();
                    var challenge = c.Request.Url!.AbsolutePath.EndsWith("challenge", StringComparison.Ordinal);
                    c.Response.StatusCode = challenge ? 200 : 426;
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes<object>(
                        challenge ? new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(1)) : new UpdateRequiredDto("Too old.", "2.0.0"), AsyncApiClient.Json));
                    c.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        });
        var (key, _) = SoftwareDeviceKeys.Instance.Create();
        new FileClientStore(config.Path).SaveIdentity(new DeviceIdentity(url, Guid.NewGuid(), 1, "alice", "phone", key));

        var told = new List<string>();
        for (var start = 0; start < 2; start++)
        {
            await using var runtime = new AgentRuntime(new AgentOptions
            {
                ConfigDirectory = config.Path, Mode = AgentMode.InApp, Version = "1.2.3", WaitForIdentity = true, ControlChannel = false,
            }, NullLoggerFactory.Instance);
            runtime.UpdateRequired += message => { lock (told) told.Add(message); };
            using var stop = new CancellationTokenSource();
            var running = runtime.RunAsync(stop.Token);
            AgentStatusDto status;
            for (var i = 0; (status = await runtime.StatusAsync(default)).RequiredVersion is null && i < 200; i++) await Task.Delay(50);
            Assert.Equal(("2.0.0", "Too old."), (status.RequiredVersion, status.Problem));
            await Task.Delay(200);
            await stop.CancelAsync();
            await running;
        }
        Assert.Equal(["Too old."], told);
        listener.Stop();
        await serving;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
