namespace ASync.Core.Models;

/// <summary>Something that belongs to one person: only they see it, and to anyone else it does not exist.</summary>
public interface IUserOwned
{
    int UserId { get; }
}
