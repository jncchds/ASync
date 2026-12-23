using ASync.Contracts;

namespace ASync.Api.Options;

/// <summary>
/// Defaults for storage back-ends (<c>Storage:*</c>; <c>Storage:LocalRoots</c> is read by <c>StorageBackendService</c>).
/// <list type="bullet">
/// <item><c>Storage:UserFolders</c> (UserName): how a new shared back-end names each user's directory: <c>UserName</c>
///   (<c>&lt;root&gt;/alice</c>) or <c>UserId</c> (<c>&lt;root&gt;/users/5</c>). Existing back-ends keep their own setting.</item>
/// </list>
/// </summary>
public static class StorageOptions
{
    public static UserFolderLayout UserFolders(IConfiguration configuration) => configuration["Storage:UserFolders"]?.Trim() switch
    {
        null or "" => UserFolderLayout.UserName,
        var s when s.Equals(nameof(UserFolderLayout.UserName), StringComparison.OrdinalIgnoreCase) => UserFolderLayout.UserName,
        var s when s.Equals(nameof(UserFolderLayout.UserId), StringComparison.OrdinalIgnoreCase) => UserFolderLayout.UserId,
        var s => throw new InvalidOperationException($"Storage__UserFolders is \"{s}\": use UserName or UserId."),
    };
}
