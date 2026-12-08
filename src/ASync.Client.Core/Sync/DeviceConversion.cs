using ASync.Contracts;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Client.Core.Sync;

/// <summary>
/// Runs an end-to-end folder's conversion on this device (<c>async-cli convert</c>; <c>docs/design/open-layout.md</c>,
/// section 9): the server started it and cannot run it without the folder's keys. Progress goes to the server, which changes
/// the folder's layout and encryption when the device reports the end. Running it again continues an interrupted job.
/// </summary>
public static class DeviceConversion
{
    /// <summary>The recovery key of a folder that became end-to-end (shown once), else null.</summary>
    /// <param name="passphrase">For a folder that becomes end-to-end: the passphrase that will open it.</param>
    public static async Task<string?> RunAsync(AsyncApiClient api, IClientStore store, DeviceFolderDto folder, IStorageBackend backend,
        string? passphrase, Action<ConvertProgress>? onProgress = null, CancellationToken ct = default)
    {
        if (folder.Conversion is not { Running: true, RunBy: FolderConversionDto.Device } conversion)
            throw new SyncRefusedException($"\"{folder.Name}\" has no conversion for a device to run: start one in the web UI (Convert… on the folder).");
        var toEndToEnd = conversion.Encryption == FolderEncryption.EndToEnd && folder.Encryption != FolderEncryption.EndToEnd;
        if (toEndToEnd && string.IsNullOrEmpty(passphrase)) throw new ArgumentException("A folder that becomes end-to-end needs a passphrase.", nameof(passphrase));
        var saved = store.LoadRepositoryKeys(folder.FolderId) is { } k ? RepositoryKeys.Deserialize(k) : null;
        if (!toEndToEnd && saved is null)
            throw new SyncRefusedException($"\"{folder.Name}\" is end-to-end encrypted: unlock it on this device first with `async-cli unlock --folder {folder.FolderId}`.");
        Task<Repo> Open(IStorageBackend b) => saved is not null ? Repo.OpenWithKeysAsync(b, saved, ct) : Repo.OpenWithSecretAsync(b, "", ct);

        var last = DateTimeOffset.MinValue;
        var latest = conversion;
        var progress = new Reporter(p =>
        {
            onProgress?.Invoke(p);
            latest = latest with { Step = p.Step, Done = p.Done, Total = p.Total };
            if (DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(2)) return;
            last = DateTimeOffset.UtcNow;
            _ = api.ReportConversionAsync(folder.FolderId, latest, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        });
        string? recovery = null;
        try
        {
            var unencrypted = conversion.Encryption == FolderEncryption.None;
            if (conversion.Kind == ConversionKind.OpenLayout)
            {
                var keys = saved!;
                await OpenLayoutConverter.FromRepositoryAsync(backend, Open, encrypted: !unencrypted, unencrypted ? [KeyFile.ForOpen(keys)] : [],
                    conversion.Snapshot, progress, ct);
            }
            else
            {
                var open = await OpenFolder.OpenAsync(backend, Open, ct);
                var keys = open.History.Keys;
                KeyFile[] keyFiles;
                if (toEndToEnd)
                {
                    // Continuing a job whose recovery key was made (and shown) already: that one stays.
                    var existing = await Repo.ListKeyFilesAsync(open.History.Backend, ct);
                    recovery = existing.Any(f => f.File.Kind == KeyKind.Recovery) ? null : RecoveryKey.Generate();
                    keyFiles = recovery is null
                        ? [KeyFile.ForPassphrase(keys, passphrase!)]
                        : [KeyFile.ForPassphrase(keys, passphrase!), KeyFile.ForRecoveryKey(keys, recovery)];
                    store.SaveRepositoryKeys(folder.FolderId, keys.Serialize()); // this device keeps working with the folder
                }
                else keyFiles = [KeyFile.ForOpen(keys)];
                await OpenLayoutConverter.ChangeEncryptionAsync(open, encrypt: !unencrypted, keyFiles, progress, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await api.ReportConversionAsync(folder.FolderId, latest with { Error = e.Message }, CancellationToken.None);
            throw;
        }
        await api.ReportConversionAsync(folder.FolderId, latest with { Running = false, Step = "Done", Error = null }, ct);
        return recovery;
    }

    /// <summary>Reports on the caller's thread (<see cref="Progress{T}"/> would post to the thread pool).</summary>
    private sealed class Reporter(Action<ConvertProgress> report) : IProgress<ConvertProgress>
    {
        public void Report(ConvertProgress value) => report(value);
    }
}
