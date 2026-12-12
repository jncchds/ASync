using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ASync.Contracts;
using ASync.Engine.Storage;
using ASync.Storage;
using ASync.Tests.Engine;

namespace ASync.Tests.Storage;

// Each class runs the shared conformance suite against one remote back-end, inside a fresh random prefix.
// They skip unless the matching ASYNC_TEST_* variable is set (see docker-compose.test.yml).

internal static class TestServers
{
    public static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    public static string RunPrefix() => "conformance-" + Guid.NewGuid().ToString("N")[..10];
}

public sealed class S3BackendTests : BackendConformanceTests
{
    protected override async Task<IStorageBackend?> CreateAsync() => await CreateS3Async(s => new S3Backend(s));

    private static async Task<IStorageBackend?> CreateS3Async(Func<S3StorageSettings, S3Backend> create)
    {
        if (TestServers.Env("ASYNC_TEST_S3") is not { } endpoint) return null;
        var settings = Settings(endpoint);
        try { await Client(settings).PutBucketAsync(new PutBucketRequest { BucketName = settings.Bucket }); }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
        return new PrefixedBackend(create(settings), TestServers.RunPrefix());
    }

    private static S3StorageSettings Settings(string endpoint) => new(endpoint, "us-east-1", "async-test", null, "asynctest", "asynctest-secret");

    /// <summary>A plain SDK client on the test server, for what the backend does not expose (buckets, raw metadata).</summary>
    private static AmazonS3Client Client(S3StorageSettings s) =>
        new(new BasicAWSCredentials(s.AccessKeyId, s.SecretAccessKey), new AmazonS3Config { ServiceURL = s.Endpoint, AuthenticationRegion = s.Region, ForcePathStyle = true });

    /// <summary>Moves past CopyObject's 5 GB limit take the multipart copy; here with a threshold small enough for CI.</summary>
    [SkippableFact]
    public async Task Move_OverTheThreshold_CopiesInParts_KeepingMetadata()
    {
        await using var backend = await CreateS3Async(s => new S3Backend(s) { MultipartCopyThreshold = 6 * 1024 * 1024, CopyPartSize = 5 * 1024 * 1024 });
        Skip.If(backend is null, "S3 test server not configured.");
        var size = Math.Max(LargeSize, 12 * 1024 * 1024 + 5);
        var mtime = new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero);
        await using (var source = new GeneratedStream(size, seed: 11)) await backend.WriteAsync("c/src.bin", source, mtime);
        await backend.MoveAsync("c/src.bin", "c/dst.bin");
        Assert.Null(await backend.StatAsync("c/src.bin"));
        Assert.Equal(size, (await backend.StatAsync("c/dst.bin"))!.Size);
        await using (var read = await backend.OpenReadAsync("c/dst.bin"))
            Assert.Equal(GeneratedStream.Hash(size, 11), await GeneratedStream.HashAsync(read));
        var meta = await Client(Settings(TestServers.Env("ASYNC_TEST_S3")!)).GetObjectMetadataAsync("async-test", ((PrefixedBackend)backend).Prefix + "/c/dst.bin");
        Assert.Equal(mtime.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture), meta.Metadata["x-amz-meta-mtime"]);
        await backend.DeleteAsync("c/dst.bin");
    }

    /// <summary>ASync never creates buckets; a connection test names a missing one instead of S3's vague answer.</summary>
    [SkippableFact]
    public async Task ConnectionTest_NamesAMissingBucket()
    {
        await using var backend = await CreateS3Async(s => new S3Backend(s)); // makes sure the test bucket exists
        Skip.If(backend is null, "S3 test server not configured.");
        var settings = Settings(TestServers.Env("ASYNC_TEST_S3")!) with { Bucket = "async-missing-" + Guid.NewGuid().ToString("N")[..8] };
        var result = await StorageBackendFactory.TestAsync(settings);
        Assert.False(result.Ok);
        Assert.Contains($"The bucket '{settings.Bucket}' does not exist", result.Error);
        Assert.True((await StorageBackendFactory.TestAsync(Settings(TestServers.Env("ASYNC_TEST_S3")!))).Ok, "the existing test bucket passes");
    }

    /// <summary>Unfinished multipart uploads never show in a listing; clean-up aborts them by age.</summary>
    [SkippableFact]
    public async Task StaleMultipartUploads_AreAborted()
    {
        Skip.If(!Configured, "S3 test server not configured.");
        var parts = PartUploads.For(Backend);
        var handle = await parts.BeginPartsAsync("s/abandoned.bin", null);
        await parts.WritePartAsync("s/abandoned.bin", handle, 0, 0, new MemoryStream(new byte[1000]), 1000);
        Assert.Equal(0, await parts.AbortStalePartsAsync("s", DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Equal(1, await parts.AbortStalePartsAsync("s", DateTimeOffset.UtcNow.AddMinutes(5)));
        await Assert.ThrowsAsync<StorageNotFoundException>(() =>
            parts.WritePartAsync("s/abandoned.bin", handle, 1, 1000, new MemoryStream(new byte[10]), 10));
    }
}

public sealed class WebDavBackendTests : BackendConformanceTests
{
    protected override Task<IStorageBackend?> CreateAsync() => Task.FromResult<IStorageBackend?>(
        TestServers.Env("ASYNC_TEST_WEBDAV") is { } url
            ? new PrefixedBackend(new WebDavBackend(new WebDavStorageSettings(url, "test", "test")), TestServers.RunPrefix())
            : null);
}

public sealed class SftpBackendTests : BackendConformanceTests
{
    protected override Task<IStorageBackend?> CreateAsync()
    {
        if (TestServers.Env("ASYNC_TEST_SFTP") is not { } hostPort) return Task.FromResult<IStorageBackend?>(null);
        var (host, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1]));
        var settings = new SftpStorageSettings(host, port, "test", "test", null, null, $"upload/{TestServers.RunPrefix()}", null);
        return Task.FromResult<IStorageBackend?>(new SftpBackend(settings));
    }
}

public sealed class SmbBackendTests : BackendConformanceTests
{
    protected override Task<IStorageBackend?> CreateAsync() => Task.FromResult<IStorageBackend?>(
        TestServers.Env("ASYNC_TEST_SMB") is { } host
            ? new SmbBackend(new SmbStorageSettings(host, "share", TestServers.RunPrefix(), null, "test", "test"))
            : null);
}

/// <summary>The repository format works unchanged on every back-end: a backup/restore round trip on each.</summary>
public sealed class RepositoryOnRemoteBackendTests
{
    public static TheoryData<string> Backends => ["S3", "WebDav", "Sftp", "Smb"];

    private static async Task<IStorageBackend?> CreateAsync(string kind) => kind switch
    {
        "S3" => await new S3BackendTests().CreateForRepositoryAsync(),
        "WebDav" => await new WebDavBackendTests().CreateForRepositoryAsync(),
        "Sftp" => await new SftpBackendTests().CreateForRepositoryAsync(),
        "Smb" => await new SmbBackendTests().CreateForRepositoryAsync(),
        _ => null,
    };

    [SkippableTheory]
    [MemberData(nameof(Backends))]
    public async Task BackupAndRestore(string kind)
    {
        await using var backend = await CreateAsync(kind);
        Skip.If(backend is null, $"{kind} test server not configured.");

        using var source = new TempDir();
        using var target = new TempDir();
        source.File("a.txt", "hello"u8.ToArray());
        source.File("dir/big.bin", TestData.Random(300_000, seed: 5));

        var repo = await TestData.NewRepositoryAsync(backend);
        var snapshot = await new ASync.Engine.Backup.BackupRunner(repo).RunAsync(source.Path);
        var reopened = await ASync.Engine.Repository.Repository.OpenAsync(backend, TestData.Passphrase);
        await new ASync.Engine.Backup.RestoreRunner(reopened).RunAsync(snapshot, target.Path);
        TestData.AssertSameTree(source.Path, target.Path);

        var check = await new ASync.Engine.Maintenance.RepositoryMaintenance(reopened).CheckAsync(readDataFraction: 1);
        Assert.True(check.Ok, string.Join("; ", check.Errors));
    }
}

/// <summary>An encrypted open-layout tree on each remote back-end passes the same conformance suite.</summary>
public abstract class EncryptedRemoteBackendTests(Func<BackendConformanceTests> plain) : BackendConformanceTests
{
    protected override async Task<IStorageBackend?> CreateAsync() =>
        await plain().CreateForRepositoryAsync() is { } inner
            ? new ASync.Engine.Open.EncryptedTreeBackend(inner, new ASync.Engine.Open.OpenKeys(ASync.Engine.Crypto.RepositoryKeys.Generate()))
            : null;
}

public sealed class EncryptedS3BackendTests() : EncryptedRemoteBackendTests(() => new S3BackendTests());
public sealed class EncryptedWebDavBackendTests() : EncryptedRemoteBackendTests(() => new WebDavBackendTests());
public sealed class EncryptedSftpBackendTests() : EncryptedRemoteBackendTests(() => new SftpBackendTests());
public sealed class EncryptedSmbBackendTests() : EncryptedRemoteBackendTests(() => new SmbBackendTests());
