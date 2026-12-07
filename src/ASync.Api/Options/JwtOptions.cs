namespace ASync.Api.Options;

/// <summary>
/// Token lifetimes (<c>Jwt__*</c>): <c>AccessTokenMinutes</c> (15) for people, <c>DeviceAccessTokenMinutes</c> (15) for
/// devices, and <c>RefreshTokenDays</c> (30) for the web UI's sign-in cookie. Zero or less keeps the default.
/// </summary>
public sealed class JwtOptions(IConfiguration configuration)
{
    public TimeSpan AccessTokenLifetime { get; } = TimeSpan.FromMinutes(Positive(configuration, "Jwt:AccessTokenMinutes", 15));
    public TimeSpan DeviceAccessTokenLifetime { get; } = TimeSpan.FromMinutes(Positive(configuration, "Jwt:DeviceAccessTokenMinutes", 15));
    public TimeSpan RefreshTokenLifetime { get; } = TimeSpan.FromDays(Positive(configuration, "Jwt:RefreshTokenDays", 30));

    private static int Positive(IConfiguration c, string key, int fallback) => c.GetValue<int?>(key) is int v and > 0 ? v : fallback;
}
