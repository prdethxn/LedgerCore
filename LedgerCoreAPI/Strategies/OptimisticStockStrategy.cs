using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace LedgerCoreAPI.Strategies;

public class OptimisticStockStrategy : IStockConcurrencyStrategy
{
    public string StrategyName => "Optimistic";

    // Thread-safe counter to measure total optimistic concurrency retries across requests
    public static long TotalRetries = 0;

    private static async Task<(T Result, int Retries)> ExecuteWithRetryAsync<T>(
        AppDbContext db,
        Func<Task<T>> operation,
        int maxRetries = 25)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation();
                return (result, attempt);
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
        MovementType type,
        int delta,
        int reservedDelta,
        Func<StockLevel, string?> validate,
        bool rowExists = false)
    {
        if (request.Quantity <= 0)
            throw new InvalidInputException("Quantity must be greater than zero.");

        var ((movement, stockLevel), retries) = await ExecuteWithRetryAsync(db, async () =>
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
                IdempotencyKey = request.IdempotencyKey,
                Metadata = request.Metadata
            };
            db.Movements.Add(newMovement);
            await db.SaveChangesAsync();

            await transaction.CommitAsync();
            return (newMovement, currentStock);
        });

        return Results.Ok(PessimisticStockStrategy.ToStockResponse(movement.Id, stockLevel, retries));
    }

    public async Task<IResult> TransferAsync(TransferStockRequest request, AppDbContext db)
    {
        if (request.Quantity <= 0)
            throw new InvalidInputException("Quantity must be greater than zero.");

        if (request.FromLocationId == request.ToLocationId)
            throw new InvalidInputException("Source and destination cannot be the same.");

        var ((transferId, outboundMovement, inboundMovement, sourceStock, destStock), retries) =
            await ExecuteWithRetryAsync(db, async () =>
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
                    IdempotencyKey = request.IdempotencyKey,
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
                    IdempotencyKey = request.IdempotencyKey,
                    Metadata = request.Metadata
                };

                db.Movements.AddRange(outbound, inbound);
                await db.SaveChangesAsync();
                await transaction.CommitAsync();

                return (id, outbound, inbound, source, dest);
            });

        return Results.Ok(new
        {
            transferId,
            sku = request.Sku,
            quantity = request.Quantity,
            retries,
            from = PessimisticStockStrategy.ToStockResponse(outboundMovement.Id, sourceStock),
            to = PessimisticStockStrategy.ToStockResponse(inboundMovement.Id, destStock)
        });
    }
}
