namespace ASync.Api.Options;

/// <summary>
/// Server-wide settings and limits of resumable uploads (<c>Uploads:*</c>). Parts are held in memory while they are
/// checked and stored, so at most <see cref="MaxParallelParts"/> × the part size (at most <see cref="MaxPartSize"/>) bytes are in use at once; no
/// part or file is written to the server's disk.
/// </summary>
public sealed class UploadLimits(IConfiguration configuration)
{
    public const int MinPartSize = 5 * 1024 * 1024;
    public const int MaxPartSize = 64 * 1024 * 1024;

    /// <summary><c>Uploads:PartSizeMB</c>, 5–64 (S3 needs 5 MiB parts), default 16. iPhones ask for 32 MB for what iOS uploads.</summary>
    public int PartSize { get; } = Math.Clamp(configuration.GetValue("Uploads:PartSizeMB", 16), 5, 64) * 1024 * 1024;

    /// <summary><c>Uploads:MaxParallelParts</c>, default 4: further parts wait their turn.</summary>
    public int MaxParallelParts { get; } = Math.Max(1, configuration.GetValue("Uploads:MaxParallelParts", 4));

    /// <summary><c>Uploads:AbandonAfterHours</c>, default 24: an upload without a new part for this long is aborted.</summary>
    public TimeSpan AbandonAfter { get; } = TimeSpan.FromHours(Math.Max(1, configuration.GetValue("Uploads:AbandonAfterHours", 24.0)));

    /// <summary>
    /// <c>Uploads:MaxSinglePutMB</c>, default 256: the largest plain PUT (which the server buffers, in memory up to 32 MB,
    /// otherwise in a temporary file). Larger files go in parts; clients send parts above 32 MB.
    /// </summary>
    public long MaxSinglePut { get; } = Math.Max(1, configuration.GetValue("Uploads:MaxSinglePutMB", 256L)) * 1024 * 1024;

    public SemaphoreSlim Parallel { get; } = new(Math.Max(1, configuration.GetValue("Uploads:MaxParallelParts", 4)));
}
