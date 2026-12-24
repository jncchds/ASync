using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Api.Services.Push;
using ASync.Contracts;
using ASync.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Server;

/// <summary>A device's log for its owner: who gets it, when the device is asked, and what is said when it cannot be.</summary>
public class DeviceLogServiceTests
{
    private readonly FakeUserRepository _users = new();
    private readonly FakeDeviceRepository _devices;
    private readonly DeviceConnections _connections = new(NullLogger<DeviceConnections>.Instance);
    private readonly DeviceBrowseServiceTests.FakeChannel _channel = new();
    private readonly DeviceBrowseServiceTests.FakeWaker _waker = new();
    private readonly AppUser _alice, _bob;
    private readonly Device _phone;
    private readonly DeviceLogService _service;
    private int _asked;

    public DeviceLogServiceTests()
    {
        _devices = new FakeDeviceRepository(_users);
        _alice = _users.Add("alice");
        _bob = _users.Add("bob");
        _phone = new Device { Id = Guid.NewGuid(), UserId = _alice.Id, Name = "Phone", PublicKey = "k", CreatedAt = DateTime.UtcNow };
        _devices.Devices.Add(_phone);
        _service = new DeviceLogService(_devices, _connections, _channel, _waker, NullLogger<DeviceLogService>.Instance)
        {
            Timeout = TimeSpan.FromMilliseconds(200), WakeWait = TimeSpan.FromMilliseconds(500),
        };
        _channel.Log = (r, _) =>
        {
            _asked++;
            return Task.FromResult(new DeviceLogReply(DeviceLogLimits.Pack(string.Join(",", r.Levels)), Truncated: true));
        };
    }

    private void Online(DeviceBrowseState state) => _connections.Add(new DeviceConnection("c1", _phone.Id, _alice.Id, null, DateTime.UtcNow, state));

    private Task<DeviceLogOutcome> Read(int? user = null) => _service.ReadAsync(user ?? _alice.Id, _phone.Id, [LogSeverity.Warning, LogSeverity.Error], CancellationToken.None);

    [Fact]
    public async Task TheOwner_GetsIt_AlsoWithoutAllFilesAccess()
    {
        Online(new DeviceBrowseState(true, NeedsAllFilesAccess: true, Log: true));
        var outcome = await Read();
        Assert.Equal((200, "Warning,Error", true), (outcome.Status, outcome.Log!.Text, outcome.Log.Truncated));
        Assert.Equal((404, 1), ((await Read(_bob.Id)).Status, _asked));
    }

    [Fact]
    public async Task ItIsNotAsked_WhenOffline_TurnedOff_TooOld_OrRemoved()
    {
        async Task Refused(string says)
        {
            var outcome = await Read();
            Assert.Equal((409, 0), (outcome.Status, _asked));
            Assert.Contains(says, outcome.Message);
        }
        await Refused("is offline");
        Online(new DeviceBrowseState(true));
        await Refused("update it to 1.12");
        Online(new DeviceBrowseState(false, Log: true));
        await Refused("turned off");
        _phone.RevokedAt = DateTime.UtcNow;
        await Refused("was removed");
    }

    [Fact]
    public async Task AnAsleepPhone_IsWoken()
    {
        _waker.Can = true;
        Assert.Contains("did not wake up", (await Read()).Message);
        _waker.OnWake = () => Online(new DeviceBrowseState(true, Log: true));
        Assert.Equal((200, 2), ((await Read()).Status, _waker.Wakes));
    }

    [Fact]
    public async Task SilenceRefusalsAndErrors_AreSaid()
    {
        Online(new DeviceBrowseState(true, Log: true));
        _channel.Log = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new DeviceLogReply(); };
        Assert.Equal(504, (await Read()).Status);
        _channel.Log = (_, _) => Task.FromResult(new DeviceLogReply(Refusal: DeviceBrowseRefusal.TurnedOff, Message: "off"));
        Assert.Equal((409, "off"), ((await Read()).Status, (await Read()).Message));
        _channel.Log = (_, _) => Task.FromResult(new DeviceLogReply([1, 2, 3]));
        Assert.Equal(502, (await Read()).Status);
    }
}
