using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASync.Contracts;

namespace ASync.Client.Core;

/// <summary>An API call the server refused, with its <c>{ message }</c>.</summary>
public class ApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>The server refused this device's signed sign-in: it was removed from the account (or never existed there).</summary>
public sealed class DeviceRevokedException(string message) : ApiException(HttpStatusCode.Unauthorized, message);

/// <summary>The server does not work with this version of the app any more (426): it has to be updated.</summary>
public sealed class UpdateRequiredException(string message, string? minimumVersion) : ApiException(HttpStatusCode.UpgradeRequired, message)
{
    public string? MinimumVersion { get; } = minimumVersion;
}

/// <summary>
/// The device side of the ASync API. Signs in by signing a server challenge with the device key and keeps the
/// resulting 15-minute access token, renewing it a minute before it expires (or after a 401).
/// </summary>
public sealed class AsyncApiClient : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        AllowOutOfOrderMetadataProperties = true,
    };

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTime _tokenExpires;

    public DeviceIdentity? Identity { get; private set; }
    public Uri Server { get; }
    public string? AppVersion { get; init; }

    /// <summary>Set while the server refuses this version of the app; null again once a sign-in works (the server's minimum was lowered).</summary>
    public UpdateRequiredException? UpdateRequired { get; private set; }

    /// <summary><see cref="UpdateRequired"/> was set or cleared.</summary>
    public Action? UpdateRequiredChanged { get; init; }

    /// <summary>After such a refusal the server is not asked again for this long: every run and reconnect would.</summary>
    public static readonly TimeSpan UpdateRequiredRecheck = TimeSpan.FromMinutes(5);

    public TimeProvider Clock { get; init; } = TimeProvider.System;
    private DateTimeOffset _refusedAt;

    /// <summary>Optional: where the access token is kept between processes (the CLI's config directory).</summary>
    public ITokenCache? TokenCache { get; init; }

    /// <summary>
    /// Called when signing in showed that this installation now is another device (it reclaimed an earlier one after a
    /// reinstall): <see cref="Identity"/> already has the new id and name; the host stores it so later starts use it.
    /// </summary>
    public Action<DeviceIdentity>? IdentityReplaced { get; init; }

    /// <summary>Makes the key of a new enrollment and signs the challenges (a keystore on mobile; in memory elsewhere).</summary>
    public IDeviceKeyStore DeviceKeys { get; init; } = SoftwareDeviceKeys.Instance;

    public AsyncApiClient(string serverUrl, DeviceIdentity? identity = null, HttpMessageHandler? handler = null)
    {
        Server = new Uri(serverUrl.TrimEnd('/') + "/");
        Identity = identity;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = Server;
        _http.Timeout = Timeout.InfiniteTimeSpan; // uploads can be long; callers pass cancellation tokens
    }

    public HttpClient Http => _http;

    // ── Enrollment (anonymous) ────────────────────────────────────────────────

    /// <summary>Joins an account with a code from the web UI. Returns the identity to store.</summary>
    public async Task<DeviceIdentity> EnrollAsync(string code, string name, DevicePlatform platform, CancellationToken ct = default)
    {
        var (privateKey, publicKey) = DeviceKeys.Create();
        try
        {
            var enrolled = await SendAsync<EnrolledDto>(HttpMethod.Post, "api/device-auth/enroll",
                new EnrollRequest(code, name, platform, publicKey, AppVersion), auth: false, ct);
            Identity = new DeviceIdentity(Server.ToString().TrimEnd('/'), enrolled.DeviceId, enrolled.UserId, enrolled.Username, name, privateKey);
            return Identity;
        }
        catch
        {
            ForgetKey(privateKey); // a keystore key nobody will use
            throw;
        }
    }

    private void ForgetKey(string key)
    {
        try { DeviceKeys.Delete(key); }
        catch (Exception) { /* best effort: an unused key does no harm */ }
    }

    /// <summary>
    /// The device-code flow: <paramref name="show"/> is called with the code and link for the user, then this polls
    /// until the request is approved (returns the identity), denied or expired (throws).
    /// </summary>
    public async Task<DeviceIdentity> EnrollWithDeviceCodeAsync(string name, DevicePlatform platform, Action<DeviceCodeDto> show,
        CancellationToken ct = default)
    {
        var (privateKey, publicKey) = DeviceKeys.Create();
        try
        {
            var started = await SendAsync<DeviceCodeDto>(HttpMethod.Post, "api/device-auth/device-code",
                new DeviceCodeRequest(name, platform, publicKey, AppVersion), auth: false, ct);
            show(started);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(started.IntervalSeconds), ct);
                var poll = await SendAsync<DeviceCodePollDto>(HttpMethod.Post, "api/device-auth/device-code/poll",
                    new DeviceCodePollRequest(started.DeviceCode), auth: false, ct);
                switch (poll.Status)
                {
                    case DeviceCodeStatus.Approved when poll.Device is { } d:
                        Identity = new DeviceIdentity(Server.ToString().TrimEnd('/'), d.DeviceId, d.UserId, d.Username, name, privateKey);
                        return Identity;
                    case DeviceCodeStatus.Denied:
                        throw new ApiException(HttpStatusCode.Forbidden, "The request was denied in the web UI.");
                    case DeviceCodeStatus.Expired:
                        throw new ApiException(HttpStatusCode.Gone, "The code expired before it was approved. Start again.");
                }
            }
        }
        catch
        {
            ForgetKey(privateKey);
            throw;
        }
    }

    // ── Device sign-in ────────────────────────────────────────────────────────

    public async Task<string> GetTokenAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        if (!forceRefresh && _token is not null && _tokenExpires - DateTime.UtcNow > TimeSpan.FromMinutes(1)) return _token;
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _token is not null && _tokenExpires - DateTime.UtcNow > TimeSpan.FromMinutes(1)) return _token;
            var identity = Identity ?? throw new InvalidOperationException("This device is not enrolled.");
            if (!forceRefresh && TokenCache?.LoadToken() is { } cached && cached.DeviceId == identity.DeviceId
                && cached.ExpiresAt.ToUniversalTime() - DateTime.UtcNow > TimeSpan.FromMinutes(1))
            {
                _token = cached.AccessToken;
                _tokenExpires = cached.ExpiresAt.ToUniversalTime();
                return _token;
            }
            if (UpdateRequired is { } tooOld && Clock.GetUtcNow() - _refusedAt < UpdateRequiredRecheck)
                throw new UpdateRequiredException(tooOld.Message, tooOld.MinimumVersion);
            var challenge = await SendAsync<DeviceChallengeDto>(HttpMethod.Post, "api/device-auth/challenge",
                new DeviceChallengeRequest(identity.DeviceId), auth: false, ct);
            DeviceTokenDto token;
            try
            {
                token = await SendAsync<DeviceTokenDto>(HttpMethod.Post, "api/device-auth/token",
                    new DeviceTokenRequest(identity.DeviceId, challenge.Nonce, identity.Sign(challenge.Nonce, DeviceKeys), AppVersion), auth: false, ct);
            }
            catch (UpdateRequiredException e)
            {
                _refusedAt = Clock.GetUtcNow();
                SetUpdateRequired(e);
                throw;
            }
            catch (ApiException e) when (e.Status == HttpStatusCode.Unauthorized)
            {
                throw new DeviceRevokedException(
                    $"This device ({identity.DeviceName}) was removed from {identity.Username}'s account on {Server.Host}, or the server does not know it. " +
                    "Enroll it again (`async-cli forget`, then `async-cli enroll`) to keep syncing.");
            }
            if (token.DeviceId is Guid signedInAs && signedInAs != identity.DeviceId)
            {
                // Reclaimed: this installation took the place of an earlier device (same key, its id from now on).
                identity = identity with { DeviceId = signedInAs, DeviceName = token.DeviceName ?? identity.DeviceName };
                Identity = identity;
                IdentityReplaced?.Invoke(identity);
            }
            SetUpdateRequired(null);
            _token = token.AccessToken;
            _tokenExpires = token.ExpiresAt.ToUniversalTime();
            TokenCache?.SaveToken(new CachedToken(identity.DeviceId, _token, _tokenExpires));
            return _token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void SetUpdateRequired(UpdateRequiredException? e)
    {
        var changed = UpdateRequired?.MinimumVersion != e?.MinimumVersion || UpdateRequired is null != e is null;
        UpdateRequired = e;
        if (changed) UpdateRequiredChanged?.Invoke();
    }

    public Task<DeviceDto> SelfAsync(CancellationToken ct = default) => SendAsync<DeviceDto>(HttpMethod.Get, "api/device-auth/self", null, true, ct);

    // ── Folders ───────────────────────────────────────────────────────────────

    public Task<List<DeviceFolderDto>> GetFoldersAsync(CancellationToken ct = default) =>
        SendAsync<List<DeviceFolderDto>>(HttpMethod.Get, "api/sync/folders", null, true, ct);

    /// <summary>Open problems the server sees with this device's folders (overdue, failing, failed check or prune).</summary>
    public Task<List<DeviceFolderAlertDto>> GetFolderAlertsAsync(CancellationToken ct = default) =>
        SendAsync<List<DeviceFolderAlertDto>>(HttpMethod.Get, "api/sync/folders/alerts", null, true, ct);

    public Task<DeviceFolderDto> UpdateOwnSettingsAsync(int folderId, UpdateDeviceFolderRequest req, CancellationToken ct = default) =>
        SendAsync<DeviceFolderDto>(HttpMethod.Patch, $"api/sync/folders/{folderId}", req, true, ct);

    // ── Adding folders from the device (task 18; the device's "May add folders") ──

    /// <summary>The storage back-ends this device may create folders on and the owner's folders it could join.</summary>
    public Task<DeviceFolderOptionsDto> GetFolderOptionsAsync(CancellationToken ct = default) =>
        SendAsync<DeviceFolderOptionsDto>(HttpMethod.Get, "api/sync/folders/options", null, true, ct);

    /// <summary>Creates a folder of the owner with this device attached. 403 when the device may not add folders.</summary>
    public Task<DeviceFolderCreatedDto> CreateFolderAsync(DeviceCreateFolderRequest req, CancellationToken ct = default) =>
        SendAsync<DeviceFolderCreatedDto>(HttpMethod.Post, "api/sync/folders", req, true, ct);

    public Task<DeviceFolderDto> JoinFolderAsync(int folderId, DeviceJoinFolderRequest req, CancellationToken ct = default) =>
        SendAsync<DeviceFolderDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/join", req, true, ct);

    public Task LeaveFolderAsync(int folderId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/leave", null, ct);

    /// <summary>Where the server can wake this device (a UnifiedPush endpoint).</summary>
    public Task<DevicePushDto> RegisterPushAsync(PushTargetRequest req, CancellationToken ct = default) =>
        SendAsync<DevicePushDto>(HttpMethod.Put, "api/sync/push", req, true, ct);

    public Task UnregisterPushAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Delete, "api/sync/push", null, ct);

    public Task ReportAsync(int folderId, SyncReportRequest report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/report", report, ct);

    /// <summary>Sync attempts (also those that did not start) and wake-ups, with this device's network and battery.</summary>
    public Task ReportAttemptsAsync(RunAttemptsRequest report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/sync/attempts", report, ct);

    /// <summary>Tells the server this device's photo albums (names and counts), for the web UI while the device is offline.</summary>
    public Task ReportAlbumsAsync(ReportAlbumsRequest report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, "api/sync/media/albums", report, ct);

    public Task ReportCollectionsAsync(ReportCollectionsRequest report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, "api/sync/collections", report, ct);

    /// <summary>A plain folder's change log after <paramref name="since"/> (task 26); null: only where it is now.</summary>
    public Task<FolderChangesDto> GetChangesAsync(int folderId, long? since, CancellationToken ct = default) =>
        SendAsync<FolderChangesDto>(HttpMethod.Get,
            $"api/sync/folders/{folderId}/changes{(since is long s ? $"?since={s.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "")}",
            null, true, ct);

    public Task NotifyChangedAsync(int folderId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/changed", null, ct);

    /// <summary>Null when another device is syncing the folder.</summary>
    public async Task<LeaseDto?> AcquireLeaseAsync(int folderId, CancellationToken ct = default)
    {
        try { return await SendAsync<LeaseDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/lease", null, true, ct); }
        catch (ApiException e) when (e.Status == HttpStatusCode.Conflict) { return null; }
    }

    public async Task<LeaseDto?> RenewLeaseAsync(int folderId, string leaseId, CancellationToken ct = default)
    {
        try { return await SendAsync<LeaseDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/lease/{leaseId}/renew", null, true, ct); }
        catch (ApiException e) when (e.Status == HttpStatusCode.Conflict) { return null; }
    }

    /// <summary>Permissions for uploads the system carries out while the app is suspended (Backup folders of the open layout).</summary>
    public Task<UploadTicketsDto> GetUploadTicketsAsync(int folderId, UploadTicketsRequest req, CancellationToken ct = default) =>
        SendAsync<UploadTicketsDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/storage/upload-tickets", req, true, ct);

    public Task<DownloadTicketsDto> GetDownloadTicketsAsync(int folderId, DownloadTicketsRequest req, CancellationToken ct = default) =>
        SendAsync<DownloadTicketsDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/storage/download-tickets", req, true, ct);

    /// <summary>Starts (or continues) an upload in parts whose tickets the system uses; <see cref="StartTicketUploadRequest"/>.</summary>
    public Task<UploadSessionDto> StartTicketUploadAsync(int folderId, StartTicketUploadRequest req, CancellationToken ct = default) =>
        SendAsync<UploadSessionDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/storage/ticket-uploads", req, true, ct);

    public Task<UploadTicketsDto> GetPartTicketsAsync(int folderId, Guid uploadId, UploadPartTicketsRequest req, CancellationToken ct = default) =>
        SendAsync<UploadTicketsDto>(HttpMethod.Post, $"api/sync/folders/{folderId}/storage/ticket-uploads/{uploadId}/tickets", req, true, ct);

    public Task CompleteTicketUploadAsync(int folderId, Guid uploadId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/storage/ticket-uploads/{uploadId}/complete", null, ct);

    public Task ReleaseLeaseAsync(int folderId, string leaseId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/sync/folders/{folderId}/lease/{leaseId}", null, ct);

    public async Task<byte[]> GetRepositoryKeyAsync(int folderId, CancellationToken ct = default) =>
        Convert.FromBase64String((await SendAsync<RepositoryKeyDto>(HttpMethod.Get, $"api/sync/folders/{folderId}/repository-key", null, true, ct)).ServerKey);

    public Task MarkRepositoryReadyAsync(int folderId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/repository-ready", null, ct);

    /// <summary>The progress, error or end of the conversion this device runs (end-to-end folders).</summary>
    public Task ReportConversionAsync(int folderId, FolderConversionDto report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/sync/folders/{folderId}/conversion", report, ct);

    /// <summary>Which prune or check the server wants this device to run now (end-to-end folders).</summary>
    /// <param name="manual">Claim this job for a run by hand (due or not); the report releases it.</param>
    public Task<MaintenanceClaimDto> ClaimMaintenanceAsync(int folderId, CancellationToken ct = default, MaintenanceKind? manual = null) =>
        SendAsync<MaintenanceClaimDto>(HttpMethod.Post,
            $"api/sync/folders/{folderId}/maintenance/claim{(manual is { } kind ? $"?manual={kind}" : "")}", null, true, ct);

    public Task ReportMaintenanceAsync(int folderId, MaintenanceReportRequest report, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/sync/folders/{folderId}/maintenance/report", report, ct);

    // ── Plumbing ──────────────────────────────────────────────────────────────

    /// <summary>Sends an authenticated request (retrying once with a fresh token after a 401). The caller disposes the response.</summary>
    public async Task<HttpResponseMessage> SendRawAsync(Func<HttpRequestMessage> build, CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = build();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct, forceRefresh: attempt > 0));
            var response = await _http.SendAsync(request, completion, ct);
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return response;
            response.Dispose();
        }
    }

    private async Task SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendRawAsync(() => Request(method, path, body), ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, bool auth, CancellationToken ct)
    {
        using var response = auth
            ? await SendRawAsync(() => Request(method, path, body), ct)
            : await _http.SendAsync(Request(method, path, body), ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new ApiException(response.StatusCode, "The server sent an empty answer.");
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body) =>
        new(method, path) { Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Json) };

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? message = null, minimum = null;
        try
        {
            if (response.Content.Headers.ContentType?.MediaType?.Contains("json") == true)
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                message = body.TryGetProperty("message", out var m) ? m.GetString() : null;
                minimum = body.TryGetProperty("minimumVersion", out var v) ? v.GetString() : null;
            }
        }
        catch (JsonException) { }
        if (response.StatusCode == HttpStatusCode.UpgradeRequired && minimum is not null)
            throw new UpdateRequiredException(message ?? $"This server needs ASync {minimum} or newer.", minimum);
        throw new ApiException(response.StatusCode, message ?? $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenGate.Dispose();
    }
}
