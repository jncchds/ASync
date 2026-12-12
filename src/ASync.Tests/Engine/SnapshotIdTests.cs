using ASync.Engine.Repository;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Tests.Engine;

public class SnapshotIdTests
{
    private static Snapshot Make(string id, string source = "test") => new() { Id = id, Time = DateTimeOffset.UtcNow, Tree = default, Source = source };

    [Fact]
    public void ARestore_TakesTheNewestOfThisDeviceOrTheFolder()
    {
        var mine = Make("1", "device-a");
        var other = Make("2", "device-b");
        Assert.Equal(mine, Repo.DefaultSnapshot([mine, other], "device-a"));
        Assert.Equal(other, Repo.DefaultSnapshot([mine, other], "device-c")); // none of its own: the newest
        // A converted folder: its devices' older snapshots, then the folder's own since the conversion.
        var folder = Make("3", ASync.Engine.Open.OpenFolder.SnapshotSource);
        Assert.Equal(folder, Repo.DefaultSnapshot([mine, other, folder], "device-a"));
        Assert.Null(Repo.DefaultSnapshot([], "device-a"));
    }

    [Fact]
    public void MadeBy_IsTheSource_OrInTheOpenLayout_TheDeviceId()
    {
        var device = Guid.NewGuid();
        Assert.True(Repo.MadeBy(Make("1", device.ToString("N")), device));
        var open = Make("2", ASync.Engine.Open.OpenFolder.SnapshotSource);
        Assert.True(Repo.MadeBy(open with { DeviceId = device.ToString() }, device));
        Assert.False(Repo.MadeBy(open with { DeviceId = Guid.NewGuid().ToString() }, device));
        Assert.False(Repo.MadeBy(open, device));
    }

    [Fact]
    public void Short_ids_of_snapshots_made_together_differ()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => Repo.NewSnapshotId()).ToList();
        Assert.Equal(50, ids.Select(Repo.ShortSnapshotId).Distinct().Count());
        Assert.All(ids, id => Assert.Equal(8, Repo.ShortSnapshotId(id).Length));
    }

    [Fact]
    public void Find_matches_prefix_suffix_and_full_id()
    {
        var a = Make("0195aaaa0000700080000000deadbeef");
        var b = Make("0195aaaa0000700080000000cafef00d");
        Snapshot[] all = [a, b];

        Assert.Equal([a], Repo.FindSnapshots(all, "deadbeef"));
        Assert.Equal([b], Repo.FindSnapshots(all, "CAFEF00D"));
        Assert.Equal([a], Repo.FindSnapshots(all, a.Id));
        Assert.Equal([a], Repo.FindSnapshots(all, "0195aaaa-0000-7000-8000-0000deadbeef"));
        Assert.Equal(2, Repo.FindSnapshots(all, "0195aaaa").Count);
        Assert.Empty(Repo.FindSnapshots(all, "12345678"));
        Assert.Empty(Repo.FindSnapshots(all, " "));
    }
}
