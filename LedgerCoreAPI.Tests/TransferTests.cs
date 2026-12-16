using System.Net;
using System.Net.Http.Json;
using LedgerCoreAPI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LedgerCoreAPI.Tests;

public class TransferTests(LedgerCoreFixture fixture) : IClassFixture<LedgerCoreFixture>
{
    [Fact]
    public async Task OpposingConcurrentTransfers_200Tasks_FinishWithNoDeadlocksAndConserveTotalStock()
    {
        const int initialPerLocation = 500;
        const int opposingTransfers = 200; // 100 Loc 1 -> 2, 100 Loc 2 -> 1
        var sku = $"TRANSFER-INT-{Guid.NewGuid():N}";

        var client = fixture.Factory.CreateClient();

        // 1. Seed 500 units at Location 1 and 500 units at Location 2
        foreach (var loc in new[] { 1, 2 })
        {
            using var seedMsg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/receive")
            {
                Content = JsonContent.Create(new { sku, locationId = loc, quantity = initialPerLocation })
            };
            seedMsg.Headers.Add("Idempotency-Key", $"{sku}-seed-{loc}");
            var resp = await client.SendAsync(seedMsg);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // 2. Launch 200 simultaneous opposing transfers behind a shared start signal
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCount = 0;

        var tasks = Enumerable.Range(0, opposingTransfers).Select(i => Task.Run(async () =>
        {
            var (fromLoc, toLoc) = i % 2 == 0 ? (1, 2) : (2, 1);

            using var workerClient = fixture.Factory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/transfer")
            {
                Content = JsonContent.Create(new { sku, fromLocationId = fromLoc, toLocationId = toLoc, quantity = 1 })
            };
            msg.Headers.Add("Idempotency-Key", $"{sku}-tx-{i}");

            if (Interlocked.Increment(ref readyCount) == opposingTransfers)
            {
                startGate.TrySetResult();
            }
            await startGate.Task;

            return await workerClient.SendAsync(msg);
        })).ToArray();

        var responses = await Task.WhenAll(tasks);

        // 3. Assert zero deadlock errors (all 200 return 200 OK)
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        // 4. Assert total stock across both locations is unchanged (exact 1,000)
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var levels = await db.StockLevels
                .AsNoTracking()
                .Where(s => s.Sku == sku)
                .ToListAsync();

            Assert.Equal(2, levels.Count);
            Assert.Equal(initialPerLocation * 2, levels.Sum(l => l.OnHand));
            Assert.All(levels, l => Assert.True(l.OnHand >= 0));
        }

        // 5. Verify ledger reconciles cleanly across both locations
        await fixture.AssertReconciledAsync(sku);
    }
}

