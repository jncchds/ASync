using System.Security.Cryptography;
using ASync.Api.Hubs;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Crypto;
using Microsoft.AspNetCore.DataProtection;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Api.Services;

/// <summary>
/// The backup repository behind a Backup folder: a Transport one is created (or taken over) when the folder is, opened by a
/// server-held key (<see cref="Folder.ProtectedRepositoryKey"/>) and by a recovery key shown to the person once, so the backups
/// survive losing this server's database. An end-to-end one is created by its first device with the user's passphrase.
/// </summary>
public class BackupRepositoryService(IFolderRepository folders, FolderBackendCache backendCache, IDataProtectionProvider dataProtection,
    ISyncNotifier notifier, TimeProvider clock, ILogger<BackupRepositoryService> logger)
{
    /// <summary>The Data Protection purpose of <see cref="Folder.ProtectedRepositoryKey"/>.</summary>
    public const string RepositoryKeyPurpose = "ASync.Folder.RepositoryKey.v1";

    private IDataProtector Protector => dataProtection.CreateProtector(RepositoryKeyPurpose);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public byte[] ServerKey(Folder folder) =>
        folder.ProtectedRepositoryKey is { } p
            ? Convert.FromBase64String(Protector.Unprotect(p))
            : throw new InvalidOperationException("This folder's repository is not opened by a server key.");

    /// <summary>
    /// Creates a repository opened by a random server key and by a new recovery key, or, given
    /// <paramref name="adoptWith"/>, takes over the one already there. Returns the server key (protected), the new
    /// recovery key (null when adopting: the person already has theirs) and when the recovery key was made.
    /// </summary>
    public async Task<(string ProtectedKey, string? RecoveryKey, DateTime RecoveryKeyCreatedAt)> CreateOrAdoptAsync(
        Folder folder, string? adoptWith, CancellationToken ct)
    {
        // Not the cached connection: the cache is keyed by folder id, and a folder being created has none yet (0),
        // so a second new folder would get the first one's directory.
        await using var backend = await backendCache.OpenDedicatedAsync(folder);
        var serverKey = RandomNumberGenerator.GetBytes(RepositoryKeys.KeySize);
        var protectedKey = Protector.Protect(Convert.ToBase64String(serverKey));

        if (await Repo.ExistsAsync(backend, ct))
        {
            if (adoptWith is null)
                throw new RepositorySetupException("There is already a backup repository in that directory. To take it over with its snapshots, " +
                                                   "enter its recovery key; otherwise choose another directory.");
            var keyFiles = await Repo.ListKeyFilesAsync(backend, ct);
            if (keyFiles.Any(k => k.File.Kind == KeyKind.Passphrase))
                throw new RepositorySetupException("That directory holds an end-to-end encrypted repository. Create an end-to-end folder on it " +
                                                   "instead; its devices unlock it with `async-cli unlock`.");
            var opened = keyFiles.Where(k => k.File.Kind == KeyKind.Recovery)
                .Select(k => (k.File, Keys: k.File.TryOpen(adoptWith))).FirstOrDefault(k => k.Keys is not null);
            if (opened.Keys is null) throw new RepositorySetupException("That recovery key does not open the repository in that directory.");
            await Repo.OpenWithKeysAsync(backend, opened.Keys, ct); // reads the config: refuses a format this version cannot read

            await Repo.AddKeyFileAsync(backend, KeyFile.ForServerKey(opened.Keys, serverKey), ct);
            // The previous server's key files: that key went with its database, and a stray copy of that database
            // must not keep opening the repository.
            foreach (var (id, _) in keyFiles.Where(k => k.File.Kind == KeyKind.Server)) await backend.DeleteAsync($"keys/{id}", ct);
            return (protectedKey, null, opened.File.Created.UtcDateTime);
        }

        if (adoptWith is not null)
            throw new RepositorySetupException("There is no backup repository in that directory to take over. Check the storage and the directory, " +
                                               "or leave the recovery key empty to start a new one.");
        var keys = RepositoryKeys.Generate();
        var recoveryKey = RecoveryKey.Generate();
        await Repo.InitAsync(backend, keys, [KeyFile.ForServerKey(keys, serverKey), KeyFile.ForRecoveryKey(keys, recoveryKey)], ct: ct);
        return (protectedKey, recoveryKey, Now);
    }

    public async Task<bool> ExistsAsync(Folder folder, CancellationToken ct)
    {
        try
        {
            await using var backend = await backendCache.OpenDedicatedAsync(folder);
            return await Repo.ExistsAsync(backend, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not fatal: the first device then finds out (init-encryption refuses an existing repository).
            logger.LogWarning("Could not look for an existing repository for folder \"{Name}\": {Message}", folder.Name, e.Message);
            return false;
        }
    }

    /// <summary>
    /// Makes a new recovery key for a Transport Backup folder: adds its key file to the repository, then removes the
    /// previous recovery key files, so only the newest key works. Folders from before recovery keys get their first
    /// one this way. The key is returned to be shown once and is never stored or logged.
    /// </summary>
    public async Task<ServiceResult<RecoveryKeyDto>> IssueRecoveryKeyAsync(Folder folder, CancellationToken ct)
    {
        if (folder.Mode != SyncMode.Backup || folder.Encryption != FolderEncryption.Transport || folder.ProtectedRepositoryKey is null)
            return ServiceResult<RecoveryKeyDto>.Fail(folder.Encryption == FolderEncryption.EndToEnd
                ? "End-to-end folders have the recovery key that `async-cli init-encryption` printed; the server cannot make one."
                : "Only standard-encryption Backup folders have a recovery key.");
        var recoveryKey = RecoveryKey.Generate();
        try
        {
            await using var backend = await backendCache.OpenDedicatedAsync(folder);
            var repo = await Repo.OpenAsync(backend, ServerKey(folder), ct);
            var previous = await Repo.ListKeyFilesAsync(backend, ct);
            await repo.AddKeyFileAsync(KeyFile.ForRecoveryKey(repo.Keys, recoveryKey), ct);
            foreach (var (id, _) in previous.Where(k => k.File.Kind == KeyKind.Recovery)) await backend.DeleteAsync($"keys/{id}", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ServiceResult<RecoveryKeyDto>.Fail($"Could not add the recovery key to the repository: {e.Message}");
        }
        folder.RecoveryKeyCreatedAt = Now;
        await folders.SaveAsync();
        logger.LogInformation("A new recovery key was made for folder {FolderId}.", folder.Id);
        await notifier.ToUserAsync(folder.UserId, SyncEvents.FolderStatus, folder.Id);
        return ServiceResult<RecoveryKeyDto>.Ok(new RecoveryKeyDto(recoveryKey, folder.RecoveryKeyCreatedAt.Value, FolderMapper.StorageLocation(folder)));
    }
}

    /// <summary>A problem with what the person asked for (wrong key, nothing to take over…), shown as it is.</summary>
    public sealed class RepositorySetupException(string message) : Exception(message);
