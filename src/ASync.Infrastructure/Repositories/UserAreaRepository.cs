using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace ASync.Infrastructure.Repositories;

public class UserAreaRepository(AppDbContext db) : IUserAreaRepository
{
    public Task<List<UserArea>> GetOnBackendAsync(int storageBackendId) =>
        db.UserAreas.AsNoTracking().Where(a => a.StorageBackendId == storageBackendId).ToListAsync();

    public async Task AddAsync(UserArea area)
    {
        db.UserAreas.Add(area);
        await db.SaveChangesAsync();
    }
}
