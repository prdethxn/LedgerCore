using System.Net;
using System.Net.Http.Json;
using LedgerCoreAPI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LedgerCoreAPI.Tests;

public class AppendOnlyTests(LedgerCoreFixture fixture) : IClassFixture<LedgerCoreFixture>
{
    [Fact]
    public async Task MovementsTable_UpdateAndDelete_ThrowPostgresException()
    {
        var sku = $"APPEND-ONLY-{Guid.NewGuid():N}";
        var client = fixture.Factory.CreateClient();

        // 1. Insert a valid movement via the API
        using var seedMsg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/receive")
        {
            Content = JsonContent.Create(new { sku, locationId = 1, quantity = 10 })
        };
        seedMsg.Headers.Add("Idempotency-Key", $"{sku}-seed");
        var resp = await client.SendAsync(seedMsg);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // 2. Attempt direct SQL UPDATE and DELETE on movements -> both must throw PostgresException
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var movementId = await db.Movements
            .AsNoTracking()
            .Where(m => m.Sku == sku)
            .Select(m => m.Id)
            .SingleAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE movements SET \"Delta\" = 999 WHERE \"Id\" = {movementId}"));

        await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM movements WHERE \"Id\" = {movementId}"));

        // 3. Verify ledger reconciles cleanly
        await fixture.AssertReconciledAsync(sku);
    }
}

