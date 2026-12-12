using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace ASync.Api;

public static class RateLimits
{
    /// <summary>
    /// Anonymous sign-in and device endpoints: 30 requests a minute per client IP. Behind a reverse proxy set
    /// <c>TrustForwardedHeaders=true</c> so the limit applies per real client rather than to the proxy as a whole.
    /// </summary>
    public const string Auth = "auth";
    public const int AuthPermitsPerMinute = 30;

    /// <summary>
    /// Device sign-in (challenge + signed token): 240 requests a minute per client IP. Guessing is pointless here
    /// (the device must sign with its private key), and many agents often share one address (containers on a NAS,
    /// devices behind one router), each signing in at start and every 15 minutes.
    /// </summary>
    public const string DeviceSignIn = "device-sign-in";
    public const int DeviceSignInPermitsPerMinute = 240;

    /// <summary>
    /// Browsing a device's folders from the web UI: 120 requests a minute per person (every click in the picker is one,
    /// and each makes the device list a directory).
    /// </summary>
    public const string Browse = "browse";
    public const int BrowsePermitsPerMinute = 120;

    /// <summary>The three policies above; a rejected request gets 429 with <c>{ message }</c>.</summary>
    public static IServiceCollection AddRateLimits(this IServiceCollection services) => services.AddRateLimiter(o =>
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        PerMinute(o, Auth, AuthPermitsPerMinute, ClientIp);
        PerMinute(o, DeviceSignIn, DeviceSignInPermitsPerMinute, ClientIp);
        PerMinute(o, Browse, BrowsePermitsPerMinute, http => http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? ClientIp(http));
        o.OnRejected = (context, ct) => new ValueTask(context.HttpContext.Response.WriteAsJsonAsync(
            new { message = "Too many requests: wait a minute and try again." }, cancellationToken: ct));
    });

    private static string ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>A fixed one-minute window of <paramref name="permits"/> requests per <paramref name="partition"/>.</summary>
    private static void PerMinute(RateLimiterOptions o, string policy, int permits, Func<HttpContext, string> partition) =>
        o.AddPolicy(policy, http => RateLimitPartition.GetFixedWindowLimiter(partition(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1) }));
}
