using LedgerCoreAPI.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace LedgerCoreAPI.Tests;

// Boots a real disposable Postgres container per test run and runs all EF Core migrations/triggers
public class LedgerCoreFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("led_test")
        .WithUsername("testuser")
        .WithPassword("testpass")
        .Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString()
                });
            });
        });

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    // Reusable helper. It proves ledger movements always align with with stock_levels balances
    public async Task AssertReconciledAsync(string sku)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var levels = await db.StockLevels
            .AsNoTracking()
            .Where(s => s.Sku == sku)
            .ToListAsync();

        var movementSums = await db.Movements
            .AsNoTracking()
            .Where(m => m.Sku == sku)
            .GroupBy(m => m.LocationId)
            .Select(g => new
            {
                LocationId = g.Key,
                SumDelta = g.Sum(m => m.Delta),
                SumReservedDelta = g.Sum(m => m.ReservedDelta)
            })
            .ToListAsync();

        foreach (var level in levels)
        {
            var sum = movementSums.SingleOrDefault(m => m.LocationId == level.LocationId);
            Assert.NotNull(sum);
            Assert.Equal(sum.SumDelta, level.OnHand);
            Assert.Equal(sum.SumReservedDelta, level.Reserved);
        }
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
