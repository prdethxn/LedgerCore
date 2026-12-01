using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Models;
namespace LedgerCoreAPI.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    //Map classes to tables
    public DbSet<Movement> Movements => Set<Movement>();
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();
    public DbSet<StockLevel> StockLevels => Set<StockLevel>();


    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        //Map Movement Enum to DB string and set CreatedAt to default now()
        modelBuilder.Entity<Movement>(entity =>
        {
            entity.Property(m => m.Type)
                .HasConversion<string>()
                .HasColumnType("text");

            entity.Property(m => m.CreatedAt)
                .HasDefaultValueSql("now()")
                .ValueGeneratedOnAdd();

            //Movement History (SKU + DateRange + ID) 
            entity.HasIndex(m => new { m.Sku, m.CreatedAt, m.Id });

            //Find -n and +n legs sharing a transfer ID
            entity.HasIndex(m => m.TransferId);
        });

        //Set movement createdAt to default and enforce [Timestamp] to map to Postgres xmin system column for optimistic concurrency control
        modelBuilder.Entity<StockLevel>(entity =>
        {

            entity.Property(s => s.Version)
                .IsRowVersion();
        });

        modelBuilder.Entity<IdempotencyKey>(entity =>
        {
            entity.Property(i => i.CreatedAt)
                .HasDefaultValueSql("now()")
                .ValueGeneratedOnAdd();
        });
    }
}