using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Idempotency;

namespace LedgerCoreAPI.Strategies;

public class OptimisticStockStrategy : IStockConcurrencyStrategy
{
    public string StrategyName => "Optimistic";

    // Thread-safe counter to measure total optimistic concurrency retries across requests
    public static long TotalRetries = 0;

    private static async Task<T> ExecuteWithRetryAsync<T>(
        AppDbContext db,
        Func<int, Task<T>> operation,
        int maxRetries = 25)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(attempt);
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxRetries)
            {
                // Clear stale StockLevel and duplicate Movement entities before re-reading
                db.ChangeTracker.Clear();
                Interlocked.Increment(ref TotalRetries);

                // Small random delay (jitter) prevents colliding threads from waking up in lockstep
                var delayMs = Random.Shared.Next(2, 10) * Math.Min(attempt + 1, 10);
                await Task.Delay(delayMs);
            }
        }
    }

    public async Task<IResult> ExecuteOperationAsync(
        StockOperationRequest request,
        AppDbContext db,
        IdempotencyContext idempotency,
        MovementType type,
        int delta,
        int reservedDelta,
        Func<StockLevel, string?> validate,
        bool rowExists = false)
    {
        if (request.Quantity <= 0)
            throw new InvalidInputException("Quantity must be greater than zero.");

        return await ExecuteWithRetryAsync(db, async attempt =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            var currentStock = await db.StockLevels.FindAsync(request.Sku, request.LocationId);
            if (currentStock == null)
            {
                if (!rowExists)
                    throw new ResourceNotFoundException($"Stock level for SKU '{request.Sku}' at location {request.LocationId} does not exist.");

                currentStock = new StockLevel
                {
                    Sku = request.Sku,
                    LocationId = request.LocationId,
                    OnHand = 0,
                    Reserved = 0
                };
                db.StockLevels.Add(currentStock);
            }

            var validationError = validate(currentStock);
            if (validationError != null)
                throw new InsufficientStockException(validationError);

            currentStock.OnHand += delta;
            currentStock.Reserved += reservedDelta;
            await db.SaveChangesAsync();

            var newMovement = new Movement
            {
                Sku = request.Sku,
                LocationId = request.LocationId,
                Delta = delta,
                ReservedDelta = reservedDelta,
                Type = type,
                IdempotencyKey = idempotency.Key,
                Metadata = request.Metadata
            };
            db.Movements.Add(newMovement);
            await db.SaveChangesAsync();

            return await IdempotencyHelper.CommitWithIdempotencyAsync(
                db,
                transaction,
                idempotency,
                PessimisticStockStrategy.ToResponse(newMovement.Id, currentStock, attempt));
        });
    }

    public async Task<IResult> TransferAsync(TransferStockRequest request, AppDbContext db, IdempotencyContext idempotency)
    {
        if (request.Quantity <= 0)
            throw new InvalidInputException("Quantity must be greater than zero.");

        if (request.FromLocationId == request.ToLocationId)
            throw new InvalidInputException("Source and destination cannot be the same.");

        return await ExecuteWithRetryAsync(db, async attempt =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            var source = await db.StockLevels.FindAsync(request.Sku, request.FromLocationId);
            if (source == null)
                throw new ResourceNotFoundException($"Source stock for SKU '{request.Sku}' at location {request.FromLocationId} does not exist.");

            var sourceAvailable = source.OnHand - source.Reserved;
            if (sourceAvailable < request.Quantity)
                throw new InsufficientStockException($"Insufficient available stock at source location {request.FromLocationId}. Available: {sourceAvailable}, Requested: {request.Quantity}.");

            var dest = await db.StockLevels.FindAsync(request.Sku, request.ToLocationId);
            if (dest == null)
            {
                dest = new StockLevel
                {
                    Sku = request.Sku,
                    LocationId = request.ToLocationId,
                    OnHand = 0,
                    Reserved = 0
                };
                db.StockLevels.Add(dest);
            }

            source.OnHand -= request.Quantity;
            dest.OnHand += request.Quantity;
            await db.SaveChangesAsync();

            var id = Guid.NewGuid();
            var outbound = new Movement
            {
                Sku = request.Sku,
                LocationId = request.FromLocationId,
                Delta = -request.Quantity,
                ReservedDelta = 0,
                Type = MovementType.TRANSFER,
                TransferId = id,
                IdempotencyKey = idempotency.Key,
                Metadata = request.Metadata
            };
            var inbound = new Movement
            {
                Sku = request.Sku,
                LocationId = request.ToLocationId,
                Delta = request.Quantity,
                ReservedDelta = 0,
                Type = MovementType.TRANSFER,
                TransferId = id,
                IdempotencyKey = idempotency.Key,
                Metadata = request.Metadata
            };

            db.Movements.AddRange(outbound, inbound);
            await db.SaveChangesAsync();

            var responsePayload = new
            {
                transferId = id,
                sku = request.Sku,
                quantity = request.Quantity,
                retries = attempt,
                from = PessimisticStockStrategy.ToResponse(outbound.Id, source),
                to = PessimisticStockStrategy.ToResponse(inbound.Id, dest)
            };

            return await IdempotencyHelper.CommitWithIdempotencyAsync(
                db,
                transaction,
                idempotency,
                responsePayload);
        });
    }
}
