using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
namespace LedgerCoreAPI.Data;

public static class DbSeeder
{
    //Seed 1K SKUs across 5 locations (5K rows total) into stock_levels
    public static async Task SeedAsync(AppDbContext db)
    {
        //Wipe existing rows to prevent duplicate PK errors
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE stock_levels;");

        //Pre-allocate capacity for swiftness
        var stockLevels = new List<StockLevel>(5000);

        for (int skuNum = 1; skuNum <= 1000; skuNum++)
        {
            //Formats 1-> "SKU-001", 358 -> "SKU-358
            string sku = $"SKU-{skuNum:D3}";
            for (int locationNum = 1; locationNum <= 5; locationNum++)
            {
                stockLevels.Add(new StockLevel
                {
                    Sku = sku,
                    LocationId = locationNum,
                    OnHand = 100,
                    Reserved = 0
                });
            }
        }

        //Stage all rows in EF Core's change tracker, commit to DB in a single transaction
        await db.StockLevels.AddRangeAsync(stockLevels);
        await db.SaveChangesAsync();
    }

    //Directly bulk insert 1M+ rows into movements table using raw Postgres engine
    public static async Task BulkInsertAsync(AppDbContext db, int numRows = 1_000_000)
    {
        //Wipe existing rows
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE movements RESTART IDENTITY;");

        //insert rows 1..NumRows
        var sql = $"""
            INSERT INTO movements ("Sku", "LocationId", "Delta", "ReservedDelta", "Type", "CreatedAt")
            SELECT
                'SKU-' || LPAD(((gs % 1000) + 1)::text, 3, '0'),
                (gs % 5) + 1,
                10,
                0,
                'RECEIVE',
                NOW() - (({numRows} - gs) * interval '1 second')
            FROM generate_series(1, {numRows}) AS gs;
        """;
        await db.Database.ExecuteSqlRawAsync(sql);


    }
}