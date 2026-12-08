using System.Security.Cryptography;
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
/// A folder's history: the repository behind a Backup folder of the repository layout, or the history store
/// (<c>.async/history</c>) of an open-layout folder (<c>docs/design/open-layout.md</c>). A Transport one is created (or taken over)
/// when the folder is, opened by a server-held key (<see cref="Folder.ProtectedRepositoryKey"/>) and by a recovery key shown to
/// the person once, so the history survives losing this server's database. An unencrypted open-layout folder's opens without a
/// secret. An end-to-end one is created by its first device with the user's passphrase.
/// </summary>
public class BackupRepositoryService(IFolderRepository folders, FolderBackendCache backendCache, IDataProtectionProvider dataProtection,
    ISyncNotifier notifier, TimeProvider clock, ILogger<BackupRepositoryService> logger)
{
    /// <summary>The Data Protection purpose of <see cref="Folder.ProtectedRepositoryKey"/>.</summary>
    public const string RepositoryKeyPurpose = "ASync.Folder.RepositoryKey.v1";

    private IDataProtector Protector => dataProtection.CreateProtector(RepositoryKeyPurpose);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public byte[] ServerKey(Folder folder) => ServerKey(folder, dataProtection);

    /// <summary>The key the server opens the folder's history with (for services that are not scoped).</summary>
    public static byte[] ServerKey(Folder folder, IDataProtectionProvider dataProtection) =>
        folder.ProtectedRepositoryKey is { } p
            ? Convert.FromBase64String(dataProtection.CreateProtector(RepositoryKeyPurpose).Unprotect(p))
            : throw new InvalidOperationException("This folder's repository is not opened by a server key.");

    /// <summary>Whether the server can read the folder's history and files: unencrypted, or encrypted with its key.</summary>
    public static bool ServerReadable(Folder folder) =>
        folder.Encryption == FolderEncryption.None || (folder.Encryption == FolderEncryption.Transport && folder.ProtectedRepositoryKey is not null);

    /// <summary>Where the folder's history is on its storage: the folder's root (repository layout) or <c>.async/history</c>.</summary>
    public static IStorageBackend HistoryOf(Folder folder, IStorageBackend backend) =>
        folder.Layout == FolderLayout.Open ? OpenFolder.HistoryBackend(backend) : backend;

    /// <summary>Opens the history of a folder the server can read (see <see cref="ServerReadable"/>) on <paramref name="backend"/>, the folder's root.</summary>
    public async Task<Repo> OpenHistoryAsync(Folder folder, IStorageBackend backend, CancellationToken ct) =>
        folder.Layout == FolderLayout.Open ? (await OpenFolderAsync(folder, backend, ct)).History
        : folder.Encryption == FolderEncryption.None ? await Repo.OpenWithSecretAsync(backend, "", ct)
        : await Repo.OpenAsync(backend, ServerKey(folder), ct);

    /// <summary>An open-layout folder the server can read: its live tree (decrypted) and its history store.</summary>
    public Task<OpenFolder> OpenFolderAsync(Folder folder, IStorageBackend backend, CancellationToken ct) =>
        OpenFolderAsync(folder, backend, dataProtection, ct);

    /// <inheritdoc cref="OpenFolderAsync(Folder, IStorageBackend, CancellationToken)"/>
    public static Task<OpenFolder> OpenFolderAsync(Folder folder, IStorageBackend backend, IDataProtectionProvider dataProtection, CancellationToken ct) =>
        OpenFolder.OpenAsync(backend, history => folder.Encryption == FolderEncryption.None
            ? Repo.OpenWithSecretAsync(history, "", ct)
            : Repo.OpenAsync(history, ServerKey(folder, dataProtection), ct), ct);

    /// <summary>
    /// Sets up a new open-layout folder that is not end-to-end: an unencrypted one needs no key (an existing tree, or an earlier
    /// unencrypted ASync folder there, is adopted as it is); an encrypted one is made like a Transport repository
    /// (<see cref="CreateOrAdoptAsync"/>).
    /// </summary>
    public async Task<(string? ProtectedKey, string? RecoveryKey, DateTime? RecoveryKeyCreatedAt)> SetUpAsync(Folder folder, string? adoptWith, CancellationToken ct)
    {
        await using var backend = await backendCache.OpenDedicatedAsync(folder);
        if (folder.Encryption != FolderEncryption.None)
        {
            // A repository of an earlier version there (a folder re-created after losing the server's database): taken over in
            // the repository layout; it can be converted to the open layout afterwards.
            if (folder.Mode == SyncMode.Backup && await Repo.ExistsAsync(backend, ct)) folder.Layout = FolderLayout.Repository;
            return await CreateOrAdoptAsync(folder, adoptWith, ct);
        }
        if (folder.Layout == FolderLayout.Repository)
        {
            // Photos, contacts and calendars (until their open layout): an unencrypted repository, opened without a secret.
            if (await Repo.ExistsAsync(backend, ct))
            {
                try { await Repo.OpenWithSecretAsync(backend, "", ct); }
                catch (WrongKeyException) { throw new RepositorySetupException("That directory holds an encrypted backup repository. Choose another directory."); }
                return (null, null, null);
            }
            var keys = RepositoryKeys.Generate();
            await Repo.InitAsync(backend, keys, [KeyFile.ForOpen(keys)], ct: ct);
            return (null, null, null);
        }
        if (await Repo.ExistsAsync(backend, ct))
            throw new RepositorySetupException("That directory holds a backup repository of an older ASync. Choose another directory, or create the " +
                                               "folder with standard encryption and its recovery key to keep using it.");
        switch ((await OpenFolder.ReadLayoutAsync(backend, ct))?.Encryption)
        {
            case null:
                await OpenFolder.CreateUnencryptedAsync(backend, ct);
                break;
            case LayoutFile.None:
                await OpenFolder.OpenUnencryptedAsync(backend, ct); // an ASync folder already: kept with its history
                break;
            default:
                throw new RepositorySetupException("That directory is an encrypted ASync folder. Create the folder encrypted, with its recovery key.");
        }
        return (null, null, null);
    }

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
        await using var root = await backendCache.OpenDedicatedAsync(folder);
        var backend = HistoryOf(folder, root);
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
        KeyFile[] newKeyFiles = [KeyFile.ForServerKey(keys, serverKey), KeyFile.ForRecoveryKey(keys, recoveryKey)];
        if (folder.Layout == FolderLayout.Open)
        {
            try { await OpenFolder.CreateAsync(root, encrypted: true, keys, newKeyFiles, ct); }
            catch (InvalidOperationException e) { throw new RepositorySetupException(e.Message); }
        }
        else
        {
            await Repo.InitAsync(backend, keys, newKeyFiles, ct: ct);
        }
        return (protectedKey, recoveryKey, Now);
    }

    public async Task<bool> ExistsAsync(Folder folder, CancellationToken ct)
    {
        try
        {
            await using var backend = await backendCache.OpenDedicatedAsync(folder);
            if (folder.Mode == SyncMode.Backup && await Repo.ExistsAsync(backend, ct))
            {
                folder.Layout = FolderLayout.Repository; // an earlier version's repository, see SetUpAsync
                return true;
            }
            return await Repo.ExistsAsync(HistoryOf(folder, backend), ct);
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
        if (folder.Encryption != FolderEncryption.Transport || folder.ProtectedRepositoryKey is null)
            return ServiceResult<RecoveryKeyDto>.Fail(folder.Encryption == FolderEncryption.EndToEnd
                ? "End-to-end folders have the recovery key that `async-cli init-encryption` printed; the server cannot make one."
                : "Only folders encrypted with the server's key have a recovery key.");
        var recoveryKey = RecoveryKey.Generate();
        try
        {
            await using var root = await backendCache.OpenDedicatedAsync(folder);
            var backend = HistoryOf(folder, root);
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
