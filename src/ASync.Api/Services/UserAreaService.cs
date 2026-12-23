using System.Text;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// Each user's directory on a shared back-end, named as the back-end's <see cref="StorageBackend.UserFolders"/> says. A folder keeps
/// the area it was created in (<see cref="Folder.StorageArea"/>) until it is moved (<see cref="FolderMoveService"/>). Areas of two
/// users never overlap, whatever their names and also on storage that ignores case: the second one gets the user's id appended.
/// </summary>
public class UserAreaService(IUserAreaRepository areas, IUserRepository users)
{
    /// <summary>The user's area for new data ("" on a personal back-end). <paramref name="reserve"/>: record it as theirs.</summary>
    public async Task<string> ForAsync(StorageBackend backend, int userId, bool reserve = true)
    {
        if (!backend.IsShared) return "";
        var wanted = backend.UserFolders == UserFolderLayout.UserId
            ? $"users/{userId}"
            : DirectoryName(await users.GetByIdAsync(userId) is { } user ? user.Username : "", userId);
        var taken = await areas.GetOnBackendAsync(backend.Id);
        for (var attempt = 0; ; attempt++)
        {
            var path = attempt switch { 0 => wanted, 1 => $"{wanted}-{userId}", _ => $"{wanted}-{userId}-{attempt}" };
            if (taken.Any(a => a.UserId == userId && a.Path == path)) return path;
            if (taken.Any(a => a.UserId != userId && Overlap(a.Path, path))) continue;
            if (reserve) await areas.AddAsync(new UserArea { StorageBackendId = backend.Id, UserId = userId, Path = path });
            return path;
        }
    }

    /// <summary>Where each of the user's folders would be moved to: only those that are not in their back-end's current layout.</summary>
    public async Task<Dictionary<int, string>> MoveTargetsAsync(IEnumerable<Folder> folders)
    {
        var known = new Dictionary<(int, int), string>();
        var targets = new Dictionary<int, string>();
        foreach (var folder in folders)
        {
            if (folder.StorageBackend is not { IsShared: true } backend) continue;
            if (!known.TryGetValue((backend.Id, folder.UserId), out var area))
                known[(backend.Id, folder.UserId)] = area = await ForAsync(backend, folder.UserId, reserve: false);
            if (area != folder.StorageArea) targets[folder.Id] = $"{area}/{folder.RootPath}";
        }
        return targets;
    }

    /// <summary>A user name as one directory name every back-end accepts.</summary>
    public static string DirectoryName(string username, int userId)
    {
        var name = new StringBuilder();
        foreach (var c in username.Trim().Normalize(NormalizationForm.FormC))
            name.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '@' or '+' or ' ' ? c : '_');
        // No hidden, relative or (Windows) trailing-dot names.
        var clean = name.ToString().Trim('.', ' ');
        if (clean.Length == 0) return $"user-{userId}";
        var stem = clean.Split('.')[0].ToUpperInvariant();
        var device = stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
        return device ? $"_{clean}" : clean;
    }

    private static bool Overlap(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
}
