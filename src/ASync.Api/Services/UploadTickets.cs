using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ASync.Api.Services;

/// <summary>What one upload ticket allows: this content (size and SHA-256) at this path of this folder, for this device. With an
/// <paramref name="UploadId"/> it is one part of that upload, and <paramref name="FileSize"/> the size of the whole file.</summary>
public sealed record UploadGrant(int FolderId, Guid DeviceId, string Path, long Size, long Mtime, string Sha256,
    Guid? UploadId = null, int Part = 0, long FileSize = 0);

/// <summary>
/// Upload tickets: an <see cref="UploadGrant"/> sealed with the server's key ring, for uploads a phone's system carries out while
/// the app is suspended and cannot sign the device in. They live for days because the system chooses when to send (Wi-Fi only,
/// say), which is why each names one file's exact content, and the membership and the device are checked again when it is used.
/// Nothing is stored: a ticket that was used only finds its own file there.
/// </summary>
public sealed class UploadTickets(IDataProtectionProvider dataProtection, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private readonly ITimeLimitedDataProtector _protector = dataProtection.CreateProtector("ASync.Upload.v1").ToTimeLimitedDataProtector();

    public DateTimeOffset NewExpiry() => clock.GetUtcNow() + Lifetime;

    public string Issue(UploadGrant grant, DateTimeOffset expires) => _protector.Protect(JsonSerializer.Serialize(grant, JsonSerializerOptions.Web), expires);

    /// <summary>The ticket's grant, or null when it is forged or expired.</summary>
    public UploadGrant? Read(string ticket)
    {
        try
        {
            var json = _protector.Unprotect(ticket, out var expires);
            return expires < clock.GetUtcNow() ? null : JsonSerializer.Deserialize<UploadGrant>(json, JsonSerializerOptions.Web);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { return null; }
    }
}
