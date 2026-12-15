using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Idempotency;

namespace LedgerCoreAPI.Strategies;

public class PessimisticStockStrategy : IStockConcurrencyStrategy
{
    public string StrategyName => "Pessimistic";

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

        await using var transaction = await db.Database.BeginTransactionAsync();

        var stockLevel = await db.StockLevels
            .FromSqlInterpolated($"""
                SELECT *, xmin FROM stock_levels
                WHERE "Sku" = {request.Sku} AND "LocationId" = {request.LocationId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync();

        if (stockLevel == null)
        {
            if (!rowExists)
                throw new ResourceNotFoundException($"Stock level for SKU '{request.Sku}' at location {request.LocationId} does not exist.");

            stockLevel = new StockLevel
            {
                Sku = request.Sku,
                LocationId = request.LocationId,
                OnHand = 0,
                Reserved = 0
            };
            db.StockLevels.Add(stockLevel);
        }

        var validationError = validate(stockLevel);
        if (validationError != null)
            throw new InsufficientStockException(validationError);

        stockLevel.OnHand += delta;
        stockLevel.Reserved += reservedDelta;
        await db.SaveChangesAsync();

        var movement = new Movement
        {
            Sku = request.Sku,
            LocationId = request.LocationId,
            Delta = delta,
            ReservedDelta = reservedDelta,
            Type = type,
            IdempotencyKey = idempotency.Key,
            Metadata = request.Metadata
        };
        db.Movements.Add(movement);
        await db.SaveChangesAsync();

        return await IdempotencyHelper.CommitWithIdempotencyAsync(
            db,
            transaction,
            idempotency,
            ToResponse(movement.Id, stockLevel));
    }

    public async Task<IResult> TransferAsync(TransferStockRequest request, AppDbContext db, IdempotencyContext idempotency)
    {
        if (request.Quantity <= 0)
            throw new InvalidInputException("Quantity must be greater than zero.");

        if (request.FromLocationId == request.ToLocationId)
            throw new InvalidInputException("Source and destination cannot be the same.");

        await using var transaction = await db.Database.BeginTransactionAsync();

        var firstLocationId = Math.Min(request.FromLocationId, request.ToLocationId);
        var secondLocationId = Math.Max(request.FromLocationId, request.ToLocationId);

        var firstLocked = await db.StockLevels
            .FromSqlInterpolated($"""
                SELECT *, xmin FROM stock_levels
                WHERE "Sku" = {request.Sku} AND "LocationId" = {firstLocationId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync();

        var secondLocked = await db.StockLevels
            .FromSqlInterpolated($"""
                SELECT *, xmin FROM stock_levels
                WHERE "Sku" = {request.Sku} AND "LocationId" = {secondLocationId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync();

        var sourceStock = request.FromLocationId == firstLocationId ? firstLocked : secondLocked;
        var destStock = request.ToLocationId == firstLocationId ? firstLocked : secondLocked;

        if (sourceStock == null)
            throw new ResourceNotFoundException($"Source stock for SKU '{request.Sku}' at location {request.FromLocationId} does not exist.");

        var sourceAvailable = sourceStock.OnHand - sourceStock.Reserved;
        if (sourceAvailable < request.Quantity)
            throw new InsufficientStockException($"Insufficient available stock at source location {request.FromLocationId}. Available: {sourceAvailable}, Requested: {request.Quantity}.");

        if (destStock == null)
        {
            destStock = new StockLevel
            {
                Sku = request.Sku,
                LocationId = request.ToLocationId,
                OnHand = 0,
                Reserved = 0
            };
            db.StockLevels.Add(destStock);
        }

        sourceStock.OnHand -= request.Quantity;
        destStock.OnHand += request.Quantity;
        await db.SaveChangesAsync();

        var transferId = Guid.NewGuid();
        var outboundMovement = new Movement
        {
            Sku = request.Sku,
            LocationId = request.FromLocationId,
            Delta = -request.Quantity,
            ReservedDelta = 0,
            Type = MovementType.TRANSFER,
            TransferId = transferId,
            IdempotencyKey = idempotency.Key,
            Metadata = request.Metadata
        };

        var inboundMovement = new Movement
        {
            Sku = request.Sku,
            LocationId = request.ToLocationId,
            Delta = request.Quantity,
            ReservedDelta = 0,
            Type = MovementType.TRANSFER,
            TransferId = transferId,
            IdempotencyKey = idempotency.Key,
            Metadata = request.Metadata
        };

        db.Movements.AddRange(outboundMovement, inboundMovement);
        await db.SaveChangesAsync();
        
        var responsePayload = new
        {
            transferId,
            sku = request.Sku,
            quantity = request.Quantity,
            from = ToResponse(outboundMovement.Id, sourceStock),
            to = ToResponse(inboundMovement.Id, destStock)
        };

        return await IdempotencyHelper.CommitWithIdempotencyAsync(
            db,
            transaction,
            idempotency,
            responsePayload);
    }

    internal static object ToResponse(long movementId, StockLevel stockLevel, int retries = 0) => new
    {
        MovementId = movementId,
        stockLevel.Sku,
        stockLevel.LocationId,
        stockLevel.OnHand,
        stockLevel.Reserved,
        Available = stockLevel.OnHand - stockLevel.Reserved,
        Retries = retries
    };
}
