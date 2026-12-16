using System.Net;
using System.Net.Http.Json;
using LedgerCoreAPI.Data;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LedgerCoreAPI.Tests;

public class IdempotencyTests(LedgerCoreFixture fixture) : IClassFixture<LedgerCoreFixture>
{
    [Fact]
    public async Task ParallelIdenticalRequests_CreateSingleMovement_AndDifferentBodyWithSameKeyIsRejected()
    {
        const int parallelRequests = 50;
        var sku = $"IDEM-INT-{Guid.NewGuid():N}";
        const int locationId = 1;

        var client = fixture.Factory.CreateClient();

        //Seed SKU with 50 units
        using var seedMsg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/receive")
        {
            Content = JsonContent.Create(new { sku, locationId, quantity = 50 })
        };
        seedMsg.Headers.Add("Idempotency-Key", $"{sku}-seed");
        var seedResp = await client.SendAsync(seedMsg);
        Assert.Equal(HttpStatusCode.OK, seedResp.StatusCode);

        // 2. Fire 50 parallel identical reserve requests (same Idempotency-Key and body)
        var sharedKey = $"{sku}-reserve-50x";
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCount = 0;

        var tasks = Enumerable.Range(0, parallelRequests).Select(_ => Task.Run(async () =>
        {
            using var workerClient = fixture.Factory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/reserve")
            {
                Content = JsonContent.Create(new { sku, locationId, quantity = 3 })
            };
            msg.Headers.Add("Idempotency-Key", sharedKey);

            if (Interlocked.Increment(ref readyCount) == parallelRequests)
            {
                startGate.TrySetResult();
            }
            await startGate.Task;

            var resp = await workerClient.SendAsync(msg);
            var body = await resp.Content.ReadAsStringAsync();
            return (resp.StatusCode, body);
        })).ToArray();

        var results = await Task.WhenAll(tasks);

        // All 50 must succeed with 200 OK and return the exact same stored response
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var distinctBodies = results.Select(r => r.body).Distinct().ToList();
        Assert.Single(distinctBodies);

        // Assert exact 1 RESERVE movement row exists in PostgreSQL
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var reserveCount = await db.Movements
                .AsNoTracking()
                .CountAsync(m => m.Sku == sku && m.Type == MovementType.RESERVE);

            Assert.Equal(1, reserveCount);
        }

        // 3. Reusing the SAME Idempotency-Key with a DIFFERENT body must be rejected (422)
        using var mismatchMsg = new HttpRequestMessage(HttpMethod.Post, "/api/stock/reserve")
        {
            Content = JsonContent.Create(new { sku, locationId, quantity = 9 }) // Different quantity
        };
        mismatchMsg.Headers.Add("Idempotency-Key", sharedKey);

        var mismatchResp = await client.SendAsync(mismatchMsg);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatchResp.StatusCode);

        // 4. Verify ledger reconciles cleanly
        await fixture.AssertReconciledAsync(sku);
    }
}

