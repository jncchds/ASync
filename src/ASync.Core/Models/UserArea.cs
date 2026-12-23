namespace ASync.Core.Models;

/// <summary>
/// A directory of a shared back-end that belongs to one user. Kept for good, also when the user or their folders are deleted
/// (their data may still be there), so nobody else is ever given it. No foreign key to the user for that reason.
/// </summary>
public class UserArea
{
    public int Id { get; set; }
    public int StorageBackendId { get; set; }
    public int UserId { get; set; }
    /// <summary>Relative to the back-end's root: <c>alice</c>, or <c>users/5</c>.</summary>
    public string Path { get; set; } = "";
}
