using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Models;
namespace LedgerCoreAPI.Data;

public class AppDbContext : DbContext {
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    //Map classes to tables
    public DbSet<Movement> Movements => Set<Movement>();
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();
    public DbSet<StockLevel> StockLevels => Set<StockLevel>();
}