using System.Collections.Concurrent;
using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Idempotency;
using LedgerCoreAPI.Models;
using LedgerCoreAPI.Strategies;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LedgerCoreAPI.Tests;

public class OversellTests(LedgerCoreFixture fixture) : IClassFixture<LedgerCoreFixture>
{
    [Fact]
    public async Task ConcurrentReserves_500TasksAcross20Runs_NeverOversellsAndAlwaysReconciles()
    {
        const int initialStock = 100;
        const int parallelRequests = 500;
        const int iterations = 20;
        const int locationId = 1;

        for (int iteration = 1; iteration <= iterations; iteration++)
        {
            var sku = $"OVERSELL-TEST-{iteration}-{Guid.NewGuid():N}";

            // 1. Seed SKU with exact 100 units
            using (var seedScope = fixture.Factory.Services.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var strategy = seedScope.ServiceProvider.GetRequiredService<IStockConcurrencyStrategy>();
                var idem = new IdempotencyContext($"{sku}-seed", "seed-hash");

                await strategy.ExecuteOperationAsync(
                    new StockOperationRequest(sku, locationId, initialStock, idem.Key, null),
                    db,
                    idem,
                    MovementType.RECEIVE,
                    delta: initialStock,
                    reservedDelta: 0,
                    validate: _ => null,
                    rowExists: true);
            }

            // 2. Prepare 500 parallel tasks, each with its OWN DI scope and DbContext,
            //    waiting on a shared start signal so they collide simultaneously
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyCount = 0;
            var succeededCount = 0;
            var conflictCount = 0;
            var unexpectedErrors = new ConcurrentBag<Exception>();

            var tasks = Enumerable.Range(0, parallelRequests).Select(i => Task.Run(async () =>
            {
                await using var scope = fixture.Factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var strategy = scope.ServiceProvider.GetRequiredService<IStockConcurrencyStrategy>();
                var idem = new IdempotencyContext($"{sku}-res-{i}", $"hash-{i}");

                // Signal this worker is initialized and wait for the shared starter
                if (Interlocked.Increment(ref readyCount) == parallelRequests)
                {
                    startGate.TrySetResult();
                }
                await startGate.Task;

                try
                {
                    await strategy.ExecuteOperationAsync(
                        new StockOperationRequest(sku, locationId, 1, idem.Key, null),
                        db,
                        idem,
                        MovementType.RESERVE,
                        delta: 0,
                        reservedDelta: 1,
                        validate: stock => (stock.OnHand - stock.Reserved) < 1
                            ? "Insufficient stock"
                            : null);

                    Interlocked.Increment(ref succeededCount);
                }
                catch (InsufficientStockException)
                {
                    Interlocked.Increment(ref conflictCount);
                }
                catch (Exception ex)
                {
                    unexpectedErrors.Add(ex);
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            // 3. Assert exact 100 sold, 400 rejected with 409 conflict, 0 errors, and 0 available
            Assert.Empty(unexpectedErrors);
            Assert.Equal(initialStock, succeededCount);
            Assert.Equal(parallelRequests - initialStock, conflictCount);

            using (var verifyScope = fixture.Factory.Services.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var finalLevel = await db.StockLevels
                    .AsNoTracking()
                    .SingleAsync(s => s.Sku == sku && s.LocationId == locationId);

                Assert.Equal(initialStock, finalLevel.OnHand);
                Assert.Equal(initialStock, finalLevel.Reserved);
                Assert.Equal(0, finalLevel.OnHand - finalLevel.Reserved);
            }

            // Run reconciliation helper after every single iteration
            await fixture.AssertReconciledAsync(sku);
        }
    }
}

