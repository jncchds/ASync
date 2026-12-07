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
}
