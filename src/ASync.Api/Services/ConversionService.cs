using System.Security.Cryptography;
using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.DataProtection;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Api.Services;

/// <summary>
/// A folder's conversion jobs (<c>docs/design/open-layout.md</c>, section 9): a repository-layout folder to the open layout, and
/// an open-layout folder between encrypted and unencrypted. The server runs those it holds the key for
/// (<see cref="HostedServices.ConversionWorker"/>); an end-to-end folder's job runs on one of its devices
/// (<c>async-cli convert</c>), which reports here. While a job runs, the folder's devices pause it.
/// </summary>
public class ConversionService(IFolderRepository folders, FolderBackendCache backendCache, IDataProtectionProvider dataProtection,
    ISyncNotifier notifier, TimeProvider clock, ILogger<ConversionService> logger, IFileHashRepository hashes)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public static FolderConversionDto? Get(Folder folder) => FolderMapper.Conversion(folder);

    private static void Set(Folder folder, FolderConversionDto conversion) =>
        folder.ConversionJson = JsonSerializer.Serialize(conversion, JsonSerializerOptions.Web);

    /// <summary>What a request asks for, or why it cannot be done.</summary>
    public static (ConversionKind Kind, string RunBy)? Plan(Folder folder, FolderEncryption target, out string? problem)
    {
        problem = null;
        if (Get(folder) is { Running: true })
            problem = "A conversion of this folder is under way already.";
        else if (folder.Encryption == FolderEncryption.EndToEnd && !folder.RepositoryReady)
            problem = "This end-to-end folder is not set up yet: there is nothing to convert.";
        else if (folder.Layout == FolderLayout.Repository)
        {
            if (target != folder.Encryption && target != FolderEncryption.None)
                problem = "A backup repository becomes an open-layout folder with the same encryption, or without encryption.";
            else return (ConversionKind.OpenLayout, Runner(folder.Encryption, target));
        }
        else if (target == folder.Encryption)
            problem = "The folder has that encryption already.";
        else if (folder.Encryption != FolderEncryption.None && target != FolderEncryption.None)
            problem = "Convert the folder to no encryption first, then to the other encryption.";
        else return (ConversionKind.Encryption, Runner(folder.Encryption, target));
        return null;
    }

    private static string Runner(FolderEncryption from, FolderEncryption to) =>
        from == FolderEncryption.EndToEnd || to == FolderEncryption.EndToEnd ? FolderConversionDto.Device : FolderConversionDto.Server;

    /// <summary>
    /// Starts a conversion. A folder that gets the server's key gets its server and recovery key files now, and the recovery key
    /// is returned to be shown once. The job itself runs in the background (or waits for a device).
    /// </summary>
    public async Task<ServiceResult<ConvertFolderResultDto>> StartAsync(Folder folder, ConvertFolderRequest req, CancellationToken ct)
    {
        if (Plan(folder, req.Encryption, out var problem) is not var (kind, runBy)) return ServiceResult<ConvertFolderResultDto>.Fail(problem!);
        if (kind == ConversionKind.Encryption && req.Snapshot is not null)
            return ServiceResult<ConvertFolderResultDto>.Fail("Only a backup repository's conversion takes a snapshot.");
        string? recoveryKey = null;
        if (kind == ConversionKind.Encryption && folder.Encryption == FolderEncryption.None)
        {
            try
            {
                await EnsureLayoutAsync(folder, ct);
                if (req.Encryption == FolderEncryption.Transport) recoveryKey = await AddServerKeyAsync(folder, ct);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or WrongKeyException or HttpRequestException)
            {
                return ServiceResult<ConvertFolderResultDto>.Fail($"Could not prepare the folder's keys: {e.Message}");
            }
        }
        var conversion = new FolderConversionDto(kind, req.Encryption, req.Snapshot?.Trim() is { Length: > 0 } s ? s : null, runBy, Running: true,
            runBy == FolderConversionDto.Server ? "Starting" : $"Waiting for a device: run `async-cli convert --folder {folder.Id}` on one of the folder's devices",
            0, 0, null, Now, null);
        Set(folder, conversion);
        folder.Revision++;
        folder.UpdatedAt = Now;
        await folders.SaveAsync();
        logger.LogInformation("Conversion of folder {FolderId} ({Kind}, to {Encryption}) started, run by the {RunBy}.", folder.Id, kind, req.Encryption, runBy);
        await NotifyAsync(folder, configChanged: true);
        return ServiceResult<ConvertFolderResultDto>.Ok(new ConvertFolderResultDto(conversion, recoveryKey));
    }

    /// <summary>
    /// A Mirror or two-way folder of an earlier version is a plain tree without <c>.async/layout.json</c>: it is adopted as an
    /// unencrypted open-layout folder first, as creating it would.
    /// </summary>
    private async Task EnsureLayoutAsync(Folder folder, CancellationToken ct)
    {
        await using var root = await backendCache.OpenDedicatedAsync(folder);
        if (await OpenFolder.ReadLayoutAsync(root, ct) is null) await OpenFolder.CreateUnencryptedAsync(root, ct);
    }

    /// <summary>An unencrypted folder that will be encrypted with the server's key: its server and recovery key files.</summary>
    private async Task<string> AddServerKeyAsync(Folder folder, CancellationToken ct)
    {
        await using var root = await backendCache.OpenDedicatedAsync(folder);
        var open = await OpenFolder.OpenUnencryptedAsync(root, ct);
        var serverKey = RandomNumberGenerator.GetBytes(RepositoryKeys.KeySize);
        var recoveryKey = RecoveryKey.Generate();
        foreach (var (id, file) in await Repo.ListKeyFilesAsync(open.History.Backend, ct))
            if (file.Kind is KeyKind.Server or KeyKind.Recovery) await open.History.Backend.DeleteAsync($"keys/{id}", ct); // an earlier attempt's
        await open.History.AddKeyFileAsync(KeyFile.ForServerKey(open.History.Keys, serverKey), ct);
        await open.History.AddKeyFileAsync(KeyFile.ForRecoveryKey(open.History.Keys, recoveryKey), ct);
        folder.ProtectedRepositoryKey = dataProtection.CreateProtector(BackupRepositoryService.RepositoryKeyPurpose).Protect(Convert.ToBase64String(serverKey));
        folder.RecoveryKeyCreatedAt = Now;
        return recoveryKey;
    }

    /// <summary>Opens the folder's history with whatever the server holds: its key, or none (an open key file).</summary>
    private Func<IStorageBackend, Task<Repo>> Opener(Folder folder, CancellationToken ct) => async backend =>
    {
        if (folder.ProtectedRepositoryKey is not null)
        {
            try { return await Repo.OpenAsync(backend, BackupRepositoryService.ServerKey(folder, dataProtection), ct); }
            catch (WrongKeyException) { } // decrypted already: only the open key file is left
        }
        return await Repo.OpenWithSecretAsync(backend, "", ct);
    };

    /// <summary>Runs (or continues) a job the server runs, saving its progress as it goes; the worker calls it.</summary>
    public async Task RunAsync(Folder folder, Func<FolderConversionDto, Task> saveProgress, CancellationToken ct)
    {
        if (Get(folder) is not { Running: true, RunBy: FolderConversionDto.Server, Kind: not ConversionKind.Location } conversion) return;
        var latest = conversion;
        try
        {
            await using var reporter = new ProgressReporter<ConvertProgress>(p =>
            {
                latest = latest with { Step = p.Step, Done = p.Done, Total = p.Total, Error = null };
                return saveProgress(latest);
            }, logger, ct);
            await using var root = await backendCache.OpenDedicatedAsync(folder);
            if (!await IsConvertedAsync(root, conversion, ct)) await ConvertAsync(folder, conversion, root, reporter, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Converting folder {FolderId} failed; it will be tried again.", folder.Id);
            Set(folder, latest with { Error = e.Message.Length > 500 ? e.Message[..500] : e.Message });
            await folders.SaveAsync();
            await NotifyAsync(folder, configChanged: false);
            return;
        }
        await CompleteAsync(folder, latest);
    }

    /// <summary>
    /// Whether an earlier run converted the data already, and only saving that in the database failed: the job's own state
    /// file is gone (it goes last) and <c>layout.json</c> says what was asked for.
    /// </summary>
    private static async Task<bool> IsConvertedAsync(IStorageBackend root, FolderConversionDto conversion, CancellationToken ct) =>
        await OpenLayoutConverter.ReadStateAsync(root, ct) is null && await OpenFolder.ReadLayoutAsync(root, ct) is { } layout
        && layout.Encryption == (conversion.Encryption == FolderEncryption.None ? LayoutFile.None : LayoutFile.Encrypted);

    private async Task ConvertAsync(Folder folder, FolderConversionDto conversion, IStorageBackend root, IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        var open = Opener(folder, ct);
        var unencrypted = conversion.Encryption == FolderEncryption.None;
        if (conversion.Kind == ConversionKind.OpenLayout)
        {
            var moved = await OpenLayoutConverter.ReadStateAsync(root, ct) is { Moved: true } || !await Repo.ExistsAsync(root, ct);
            var keys = (await open(moved ? OpenFolder.HistoryBackend(root) : root)).Keys;
            await OpenLayoutConverter.FromRepositoryAsync(root, open, encrypted: !unencrypted, unencrypted ? [KeyFile.ForOpen(keys)] : [],
                conversion.Snapshot, progress, ct);
        }
        else
        {
            var folderNow = await OpenFolder.OpenAsync(root, open, ct);
            var keys = folderNow.History.Keys;
            await OpenLayoutConverter.ChangeEncryptionAsync(folderNow, encrypt: !unencrypted,
                unencrypted ? [KeyFile.ForOpen(keys)] : [KeyFile.ForServerKey(keys, BackupRepositoryService.ServerKey(folder, dataProtection))], progress, ct);
        }
    }

    /// <summary>
    /// A device's report on the job it runs (end-to-end folders): its progress, an error, or the end
    /// (<see cref="FolderConversionDto.Running"/> false and no error), which changes the folder's layout and encryption.
    /// </summary>
    public async Task<ServiceResult<bool>> ReportAsync(Folder folder, FolderConversionDto report)
    {
        if (Get(folder) is not { Running: true, RunBy: FolderConversionDto.Device } conversion)
            return ServiceResult<bool>.Fail("This folder has no conversion for a device to run.");
        var updated = conversion with
        {
            Step = report.Step.Length > 200 ? report.Step[..200] : report.Step, Done = report.Done, Total = report.Total,
            Error = report.Error is { Length: > 500 } e ? e[..500] : report.Error,
        };
        if (!report.Running && report.Error is null) await CompleteAsync(folder, updated);
        else
        {
            Set(folder, updated);
            await folders.SaveAsync();
            await NotifyAsync(folder, configChanged: false);
        }
        return ServiceResult<bool>.Ok(true);
    }

    private async Task CompleteAsync(Folder folder, FolderConversionDto conversion)
    {
        folder.Layout = FolderLayout.Open;
        folder.Encryption = conversion.Encryption;
        if (conversion.Encryption != FolderEncryption.Transport)
        {
            folder.ProtectedRepositoryKey = null;
            if (conversion.Encryption == FolderEncryption.None) folder.RecoveryKeyCreatedAt = null;
        }
        folder.RepositoryReady = true;
        // The server rewrote the files itself, some under the names and times they had before: their hashes are recorded anew by the next check.
        if (conversion.RunBy == FolderConversionDto.Server) await hashes.ClearAsync(folder.Id);
        folder.LastFileCheckAt = null;
        Set(folder, conversion with { Running = false, Step = "Done", Done = conversion.Total, Error = null, Finished = Now });
        folder.Revision++;
        folder.UpdatedAt = Now;
        await folders.SaveAsync();
        await backendCache.ForgetAsync(folder.Id);
        logger.LogInformation("Folder {FolderId} is converted: open layout, encryption {Encryption}.", folder.Id, folder.Encryption);
        await NotifyAsync(folder, configChanged: true);
    }

    private async Task NotifyAsync(Folder folder, bool configChanged)
    {
        if (configChanged) await notifier.ToDevicesAsync(folder.Devices.Select(d => d.DeviceId), SyncEvents.ConfigChanged);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.FolderStatus, folder.Id);
    }
}
