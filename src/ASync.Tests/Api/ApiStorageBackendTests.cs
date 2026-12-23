using System.Net;
using System.Net.Http.Json;
using ASync.Contracts;

namespace ASync.Tests.Api;

/// <summary>
/// Storage back-ends over HTTP: what an admin may create, testing settings before and after saving, and the saved check's
/// outcome in the list. Who may create what and secret handling have unit tests (StorageBackendServiceTests); other people's
/// back-ends are covered by ApiSecurityTests.
/// </summary>
[Trait("Category", "Api")]
public class ApiStorageBackendTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    [SkippableFact]
    public async Task ALocalBackend_IsTestedBeforeAndAfterSaving_AndTheListShowsTheCheck()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using (var options = await world.SendAsync(HttpMethod.Get, "api/storage-backends/options", world.AliceToken))
        {
            var body = await options.Content.ReadAsStringAsync();
            Assert.Contains("\"canCreateLocal\":true", body);
            Assert.Contains(System.Text.Json.JsonSerializer.Serialize(world.StorageRoot), body);
        }
        using (var options = await world.SendAsync(HttpMethod.Get, "api/storage-backends/options", world.BobToken))
            Assert.Contains("\"canCreateLocal\":false", await options.Content.ReadAsStringAsync());

        var settings = new LocalStorageSettings(Path.Combine(world.StorageRoot, "checked"));
        Assert.True((await world.PostAsync<StorageTestResultDto>("api/storage-backends/test", new StorageTestRequest(settings), world.AliceToken)).Ok);

        var saved = await world.PostAsync<StorageBackendDto>("api/storage-backends", new SaveStorageBackendRequest("Checked disk", settings), world.AliceToken);
        Assert.Null(saved.LastCheckOk);
        using (var test = await world.SendAsync(HttpMethod.Post, $"api/storage-backends/{saved.Id}/test", world.AliceToken))
            Assert.True((await test.Content.ReadFromJsonAsync<StorageTestResultDto>(ApiWorld.Json))!.Ok);
        using (var list = await world.SendAsync(HttpMethod.Get, "api/storage-backends", world.AliceToken))
        {
            var listed = (await list.Content.ReadFromJsonAsync<List<StorageBackendDto>>(ApiWorld.Json))!.Single(b => b.Id == saved.Id);
            Assert.True(listed.LastCheckOk);
            Assert.NotNull(listed.LastCheckedAt);
        }

        using (var delete = await world.SendAsync(HttpMethod.Delete, $"api/storage-backends/{saved.Id}", world.AliceToken))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [SkippableFact]
    public async Task SharedStorage_NamesDirectoriesByUser_AndAFolderIsMovedWhenThatChanges()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var root = Path.Combine(world.StorageRoot, "team");
        var save = new SaveStorageBackendRequest("Team disk", new LocalStorageSettings(root), Shared: true, UserFolders: UserFolderLayout.UserId);
        var disk = await world.PostAsync<StorageBackendDto>("api/storage-backends", save, world.AliceToken);
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Move me", SyncMode.TwoWay, FolderEncryption.None, FolderKind.Files, disk.Id, "moved"), world.BobToken);
        Assert.Equal($"users/{world.BobId}/moved", folder.Location);
        await File.WriteAllTextAsync(Path.Combine(root, folder.Location, "a.txt"), "hello");

        // Another path needs a confirmation while folders are there; another layout does not.
        using (var elsewhere = await world.SendAsync(HttpMethod.Put, $"api/storage-backends/{disk.Id}", world.AliceToken, save with { Settings = new LocalStorageSettings(root + "2") }))
            Assert.Equal(HttpStatusCode.Conflict, elsewhere.StatusCode);
        using (var renamed = await world.SendAsync(HttpMethod.Put, $"api/storage-backends/{disk.Id}", world.AliceToken, save with { UserFolders = UserFolderLayout.UserName }))
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("bob/moved", (await FolderAsync(folder.Id)).MoveTo);
        using (var notTheirs = await world.SendAsync(HttpMethod.Post, $"api/folders/{folder.Id}/move", world.AliceToken))
            Assert.Equal(HttpStatusCode.NotFound, notTheirs.StatusCode);

        using (var move = await world.SendAsync(HttpMethod.Post, $"api/folders/{folder.Id}/move", world.BobToken))
            Assert.Equal(HttpStatusCode.OK, move.StatusCode);
        var now = await FolderAsync(folder.Id);
        for (var i = 0; i < 100 && now.Conversion is { Running: true }; i++)
        {
            await Task.Delay(200);
            now = await FolderAsync(folder.Id);
        }

        Assert.Equal((false, "bob/moved", null), (now.Conversion!.Running, now.Location, now.MoveTo));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(root, "bob/moved/a.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "users")));
        using (var files = await world.SendAsync(HttpMethod.Delete, $"api/folders/{folder.Id}", world.BobToken))
            Assert.Equal(HttpStatusCode.NoContent, files.StatusCode);
    }

    private async Task<FolderDto> FolderAsync(int id)
    {
        using var list = await world.SendAsync(HttpMethod.Get, "api/folders", world.BobToken);
        return (await list.Content.ReadFromJsonAsync<List<FolderDto>>(ApiWorld.Json))!.Single(f => f.Id == id);
    }
}
