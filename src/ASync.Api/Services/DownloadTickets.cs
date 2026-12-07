using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ASync.Api.Services;

/// <summary>
/// Download links: a grant (<typeparamref name="T"/>, what one link may download) sealed with the server's key ring and
/// valid for <see cref="Lifetime"/>, so the browser can stream a download to disk without an Authorization header.
/// </summary>
public sealed class DownloadTickets<T>(IDataProtectionProvider dataProtection, TimeProvider clock) where T : class
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector =
        dataProtection.CreateProtector($"ASync.Download.{typeof(T).Name}.v1").ToTimeLimitedDataProtector();

    public (string Ticket, DateTimeOffset ExpiresAt) Issue(T grant)
    {
        var expires = clock.GetUtcNow() + Lifetime;
        return (_protector.Protect(JsonSerializer.Serialize(grant, JsonSerializerOptions.Web), expires), expires);
    }

    /// <summary>The ticket's grant, or null when it is forged or expired.</summary>
    public T? Read(string ticket)
    {
        try
        {
            var json = _protector.Unprotect(ticket, out var expires);
            return expires < clock.GetUtcNow() ? null : JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { return null; }
    }
}
