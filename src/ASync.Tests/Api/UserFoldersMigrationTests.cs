using ASync.Contracts;
using ASync.Core.Models;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ASync.Tests.Api;

/// <summary>The update to 1.11 on a database with folders: whatever is on shared storage stays at <c>users/&lt;id&gt;</c>.</summary>
[Trait("Category", "Api")]
public class UserFoldersMigrationTests
{
    [SkippableFact]
    public async Task ExistingFolders_KeepTheirPlace()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql($"{ApiWorld.Connection};Database=async_migrate_{Guid.NewGuid():N};Pooling=false").Options;
        try
        {
            int alice, shared, personal;
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                var user = new AppUser { Username = "alice", CreatedAt = DateTime.UtcNow };
                db.Users.Add(user);
                await db.SaveChangesAsync();
                var team = new StorageBackend { Name = "team", UserFolders = UserFolderLayout.UserName, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                var mine = new StorageBackend { Name = "mine", UserId = user.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                db.StorageBackends.AddRange(team, mine);
                await db.SaveChangesAsync();
                foreach (var (backend, root) in new[] { (team, "docs"), (team, "photos"), (mine, "docs") })
                    db.Folders.Add(new Folder { UserId = user.Id, Name = root, StorageBackendId = backend.Id, RootPath = root, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
                foreach (var isShared in new[] { true, false })
                    db.PurgeJobs.Add(new PurgeJob { Id = Guid.CreateVersion7(), OwnerUserId = user.Id, SharedStorage = isShared, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
                (alice, shared, personal) = (user.Id, team.Id, mine.Id);

                // Back to 1.10's tables, which have none of the new columns, then the update.
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("FileHashes");
                await migrator.MigrateAsync();
            }

            await using (var db = new AppDbContext(options))
            {
                Assert.All(await db.Folders.Where(f => f.StorageBackendId == shared).ToListAsync(), f => Assert.Equal($"users/{alice}", f.StorageArea));
                Assert.Equal("", (await db.Folders.SingleAsync(f => f.StorageBackendId == personal)).StorageArea);
                Assert.All(await db.StorageBackends.ToListAsync(), b => Assert.Equal(UserFolderLayout.UserId, b.UserFolders));
                Assert.All(await db.PurgeJobs.ToListAsync(), j => Assert.Equal(j.SharedStorage ? $"users/{alice}" : "", j.StorageArea));
                var area = Assert.Single(await db.UserAreas.ToListAsync());
                Assert.Equal((shared, alice, $"users/{alice}"), (area.StorageBackendId, area.UserId, area.Path));
            }
        }
        finally
        {
            await using var db = new AppDbContext(options);
            await db.Database.EnsureDeletedAsync();
        }
    }
}
