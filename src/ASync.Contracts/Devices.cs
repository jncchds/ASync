namespace ASync.Contracts;

// Device provisioning. A device owns an ECDSA P-256 key pair (hardware-backed where the OS allows: Secure Enclave,
// Android Keystore). The server stores only the public key and hands out short-lived access tokens to whoever can
// sign its challenge. See AGENTS.md "Device provisioning".

public record DeviceDto(
    Guid Id, string Name, DevicePlatform Platform, string? AppVersion,
    DateTime CreatedAt, DateTime? LastSeenAt, DateTime? RevokedAt, DevicePushDto? Push = null, BrowseAvailability? Browse = null,
    bool MayAddFolders = false, Guid? ReplacedById = null, DeviceStatusDto? Status = null, string? RequiredVersion = null);

/// <summary>
/// <c>POST /api/devices/{id}/reclaim</c>: device {id}, a reinstall of the app, takes the place of <paramref name="DeviceId"/> (same
/// system; active or removed). The earlier device gets the reinstall's key and comes back with its folders, snapshots and
/// settings; the reinstall's own entry is folded into it.
/// </summary>
public record ReclaimDeviceRequest(Guid DeviceId);

// ── Push (wake-ups) ──────────────────────────────────────────────────────────

/// <summary>
/// How the server can wake a device: UnifiedPush (an endpoint the device's distributor made) or APNs (the iOS app's device
/// token, sent by the server itself with <c>Push__Mode=Direct</c>). Stored by name.
/// </summary>
public enum PushTargetType { UnifiedPush, Apns }

/// <summary>
/// A device registering where it can be woken (<c>PUT /api/sync/push</c>, device token): for UnifiedPush the endpoint its
/// distributor gave it; for APNs the device token in hex and <paramref name="Environment"/>, the app's
/// <c>aps-environment</c> (<c>development</c> = Apple's sandbox, <c>production</c>; null = production).
/// <c>DELETE /api/sync/push</c> removes it.
/// </summary>
public record PushTargetRequest(PushTargetType Type, string Endpoint, string? Environment = null);

/// <summary>
/// A device's push registration as people see it: the endpoint's host only (the full URL can wake the device; for APNs
/// "APNs" or "APNs sandbox", never the token), and the last wake-up. <paramref name="Enabled"/>: the server's <c>Push__Mode</c> sends wake-ups of this type.
/// </summary>
public record DevicePushDto(PushTargetType Type, string Host, DateTime RegisteredAt, DateTime? LastWakeAt, bool? LastWakeOk, string? LastWakeError,
    bool Enabled);

/// <summary>
/// What a Sync now wake-up asks for (<see cref="PushWake.SyncNow"/>, since 1.8): the folder, and the run conditions the person
/// chose to ignore. In the push's body as <c>"folder":7,"ignore":"wifi,charging"</c> (no user data). Without it (an older server)
/// the app runs every folder as its conditions allow.
/// </summary>
public sealed record SyncNowWake(int FolderId, RunConditionsDto Ignore)
{
    public const string FolderField = "folder";
    public const string IgnoreField = "ignore";

    /// <summary>The ignored conditions as text: "wifi,charging,battery", or "" for none.</summary>
    public string IgnoreText => string.Join(',', new[]
    {
        Ignore.UnmeteredOnly ? "wifi" : null, Ignore.ChargingOnly ? "charging" : null, Ignore.BatteryNotLow ? "battery" : null,
    }.OfType<string>());

    /// <summary>From the two fields; null without a folder. Unknown or missing conditions are kept, not ignored.</summary>
    public static SyncNowWake? Parse(string? folder, string? ignore)
    {
        if (!int.TryParse(folder, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)) return null;
        var names = (ignore ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new SyncNowWake(id, new RunConditionsDto(names.Contains("wifi"), names.Contains("charging"), names.Contains("battery")));
    }
}

/// <summary>
/// The body of a wake-up (no user data): <c>{"async":"wake","reason":"changed"|"overdue"|"due"|"test"|"browse"|"sync"}</c>; "sync" with
/// the fields of <see cref="SyncNowWake"/>.
/// </summary>
public static class PushWake
{
    public const string Changed = "changed";
    public const string Overdue = "overdue";
    public const string Test = "test";
    /// <summary>Someone is browsing the device's folders in the web UI: connect to the hub now and stay a few minutes.</summary>
    public const string Browse = "browse";
    /// <summary>
    /// Sync now from the web UI for a device that is offline: run the folder in <see cref="SyncNowWake"/>, ignoring what it names.
    /// Apps before 1.8 know no folder and run every one as its conditions allow (Backup and upload-only ones too, which a change
    /// wake skips). Apps before 1.4 do not know it; the server sends them <see cref="Test"/> instead, which runs every folder there.
    /// </summary>
    public const string SyncNow = "sync";

    /// <summary>
    /// A folder's interval is over and the iPhone has not synced it: run what is due. Sent before the folder is overdue, silently.
    /// </summary>
    public const string Due = "due";

    /// <summary>The first app version that understands <see cref="Due"/> (older ones take it for a change).</summary>
    public static readonly Version DueSince = new(1, 10);

    /// <summary>The first app version that understands <see cref="SyncNow"/>.</summary>
    public static readonly Version SyncNowSince = new(1, 4);

    /// <summary>The first app version that reads the folder and the ignored conditions (<see cref="SyncNowWake"/>).</summary>
    public static readonly Version SyncNowFolderSince = new(1, 8);
}

/// <summary>
/// A person changing one of their devices (<c>PATCH /api/devices/{id}</c>): its name, and whether it may add folders
/// itself (<see cref="DeviceDto.MayAddFolders"/>). Null = unchanged.
/// </summary>
public record UpdateDeviceRequest(string? Name = null, bool? MayAddFolders = null);

// ── Enrollment codes (QR / typed code), made by a signed-in user ─────────────
public record CreateEnrollmentRequest(bool Reusable = false, int? ValidMinutes = null, string? Label = null);

/// <summary>
/// <paramref name="Code"/> is shown once. <paramref name="PairUri"/> is what the QR code holds and
/// the apps open: see <see cref="PairingLink"/>.
/// </summary>
public record EnrollmentCreatedDto(int Id, string Code, string PairUri, DateTime ExpiresAt, bool Reusable);

public record EnrollmentDto(int Id, string? Label, bool Reusable, int UsedCount, DateTime CreatedAt, DateTime ExpiresAt);

/// <summary>Sent by a new device with a code it scanned or was given.</summary>
public record EnrollRequest(string Code, string Name, DevicePlatform Platform, string PublicKey, string? AppVersion = null);

public record EnrolledDto(Guid DeviceId, int UserId, string Username);

// ── Device-code flow (headless devices, RFC 8628 style) ──────────────────────
public record DeviceCodeRequest(string Name, DevicePlatform Platform, string PublicKey, string? AppVersion = null);

/// <summary>
/// The device shows <paramref name="UserCode"/> and <paramref name="VerificationUri"/>, then polls
/// <c>POST /api/device-auth/device-code/poll</c> with <paramref name="DeviceCode"/> every <paramref name="IntervalSeconds"/>.
/// </summary>
public record DeviceCodeDto(string DeviceCode, string UserCode, string VerificationUri, int IntervalSeconds, DateTime ExpiresAt);

public record DeviceCodePollRequest(string DeviceCode);

public enum DeviceCodeStatus { Pending, Approved, Denied, Expired }

public record DeviceCodePollDto(DeviceCodeStatus Status, EnrolledDto? Device);

/// <summary>What the approval page shows before the user approves a device code.</summary>
public record PendingDeviceDto(string UserCode, string Name, DevicePlatform Platform, DateTime ExpiresAt);

public record ApproveDeviceCodeRequest(string UserCode, bool Approve = true);

// ── Device sign-in (challenge / response) ────────────────────────────────────
public record DeviceChallengeRequest(Guid DeviceId);

public record DeviceChallengeDto(string Nonce, DateTime ExpiresAt);

/// <summary>
/// <paramref name="Signature"/> is the base64 ECDSA P-256 / SHA-256 signature (IEEE P1363, 64 bytes) of
/// <c>DeviceAuthMessage.Build(deviceId, nonce)</c>.
/// </summary>
/// <summary>
/// The body of 426 Upgrade Required (enrolling, signing in): the app is older than the server works with. <paramref name="Message"/> is for people;
/// apps before 1.10 show it as the reason of a failed sync.
/// </summary>
public record UpdateRequiredDto(string Message, string MinimumVersion);

public record DeviceTokenRequest(Guid DeviceId, string Nonce, string Signature, string? AppVersion = null);

/// <summary>
/// The access token, and who it is for: after a reclaim the device that signed in with its own id is the reclaimed device
/// (<paramref name="DeviceId"/> differs from the request's), and the client keeps that id and name from then on.
/// </summary>
public record DeviceTokenDto(string AccessToken, DateTime ExpiresAt, Guid? DeviceId = null, string? DeviceName = null);

public static class DeviceAuthMessage
{
    /// <summary>The exact bytes a device signs to prove it holds its key. Shared by server and clients.</summary>
    public static byte[] Build(Guid deviceId, string nonce) =>
        System.Text.Encoding.UTF8.GetBytes($"async-device-auth:v1:{deviceId:D}:{nonce}");
}
