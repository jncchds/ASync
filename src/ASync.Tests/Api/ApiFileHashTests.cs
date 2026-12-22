using ASync.Core.Interfaces;
using ASync.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ASync.Tests.Api;

/// <summary>The hashes of stored files in PostgreSQL.</summary>
[Trait("Category", "Api")]
public class ApiFileHashTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    [SkippableFact]
    public async Task AHash_IsSaved_Replaced_AndDeleted_PerFolder()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        await using var scope = world.Server.Services.CreateAsyncScope();
        var hashes = scope.ServiceProvider.GetRequiredService<IFileHashRepository>();
        await hashes.ClearAsync(world.AliceFolder);
        var path = string.Join('/', Enumerable.Repeat(new string('ж', 100), 20)); // longer than an index entry may be
        var now = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var hash = new FileHash { FolderId = world.AliceFolder, Path = path, Size = 5, Modified = null, Sha256 = new byte[32], RecordedAt = now };
        await hashes.SaveAsync(hash);
        Assert.Null((await hashes.GetAsync(world.AliceFolder, path))!.Modified);

        (hash.Modified, hash.CheckedAt, hash.Damaged, hash.PartSize) = (1234567890123, now, true, 16);
        await hashes.SaveAsync(hash);
        var read = Assert.Single(await hashes.GetAllAsync(world.AliceFolder));
        Assert.Equal((path, 5L, 1234567890123L, now, true, 16), (read.Path, read.Size, read.Modified, read.CheckedAt, read.Damaged, read.PartSize));
        Assert.Equal(new byte[32], read.Sha256);

        await hashes.DeleteAsync(world.AliceFolder, ["other"]);
        Assert.NotNull(await hashes.GetAsync(world.AliceFolder, path));
        await hashes.DeleteAsync(world.AliceFolder, [path]);
        Assert.Empty(await hashes.GetAllAsync(world.AliceFolder));
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<IFolderRepository>().GetWithFileHashesAsync(), f => f.Id == world.AliceFolder);
    }
}
