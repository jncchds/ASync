using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace ASync.Infrastructure.Repositories;

public class FileHashRepository(AppDbContext db) : IFileHashRepository
{
    public Task<FileHash?> GetAsync(int folderId, string path)
    {
        var key = FileHash.KeyOf(path);
        return db.FileHashes.AsNoTracking().FirstOrDefaultAsync(h => h.FolderId == folderId && h.PathKey == key);
    }

    public Task<List<FileHash>> GetAllAsync(int folderId) => db.FileHashes.AsNoTracking().Where(h => h.FolderId == folderId).ToListAsync();

    public Task SaveAsync(FileHash h) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "FileHashes" ("FolderId", "PathKey", "Path", "Size", "Modified", "Sha256", "PartSize", "RecordedAt", "CheckedAt", "Damaged")
        VALUES ({h.FolderId}, {FileHash.KeyOf(h.Path)}, {h.Path}, {h.Size}, {h.Modified}, {h.Sha256}, {h.PartSize}, {h.RecordedAt}, {h.CheckedAt}, {h.Damaged})
        ON CONFLICT ("FolderId", "PathKey") DO UPDATE SET "Path" = excluded."Path", "Size" = excluded."Size", "Modified" = excluded."Modified",
            "Sha256" = excluded."Sha256", "PartSize" = excluded."PartSize", "RecordedAt" = excluded."RecordedAt", "CheckedAt" = excluded."CheckedAt",
            "Damaged" = excluded."Damaged"
        """);

    public Task DeleteAsync(int folderId, IReadOnlyCollection<string> paths)
    {
        var keys = paths.Select(FileHash.KeyOf).ToList();
        return db.FileHashes.Where(h => h.FolderId == folderId && keys.Contains(h.PathKey)).ExecuteDeleteAsync();
    }

    public Task ClearAsync(int folderId) => db.FileHashes.Where(h => h.FolderId == folderId).ExecuteDeleteAsync();
}
