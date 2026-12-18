using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Text.Json;
using LedgerCoreAPI.Strategies;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Idempotency;
namespace LedgerCoreAPI.Endpoints;

public static class StockEndpoints
{
    
    public static void MapStockEndpoints(this WebApplication app)
    {
        app.MapPost("/api/stock/receive", async (ReceiveStockRequest request, HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) =>
        {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;

            return await  strategy.ExecuteOperationAsync(
                new StockOperationRequest(request.Sku, request.LocationId, request.Quantity, request.IdempotencyKey, request.Metadata),
                db,
                idempotency,
                MovementType.RECEIVE,
                delta: request.Quantity,
                reservedDelta: 0,
                validate: stockLevel => null,
                rowExists: true);
        });


        app.MapPost("/api/stock/reserve", async (StockOperationRequest request, HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) =>
        {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;
 
            return await  strategy.ExecuteOperationAsync(
                request,
                db,
                idempotency,
                MovementType.RESERVE,
                delta: 0,
                reservedDelta: request.Quantity,
                validate: stockLevel => (stockLevel.OnHand - stockLevel.Reserved) < request.Quantity ? $"Not enough available stock to reserve. Available: {stockLevel.OnHand - stockLevel.Reserved}, Requested: {request.Quantity}" :
               (null)
            );
        });

        app.MapPost("/api/stock/release", async (StockOperationRequest request, HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) =>
        {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;

            return await  strategy.ExecuteOperationAsync(
                request,
                db,
                idempotency,
                MovementType.RELEASE,
                delta: 0,
                reservedDelta: -request.Quantity,
                validate: stockLevel => (stockLevel.Reserved < request.Quantity ? $"Not enough reserved stock to release. Reserved: {stockLevel.Reserved}, Requested: {request.Quantity}" : null)
            );
        });

        app.MapPost("/api/stock/ship", async (StockOperationRequest request, HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) =>
        {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;

            return await  strategy.ExecuteOperationAsync(
                request,
                db,
                idempotency,
                MovementType.SHIP,
                delta: -request.Quantity,
                reservedDelta: -request.Quantity,
                validate: stockLevel => (stockLevel.Reserved < request.Quantity ? $"Not enough reserved stock to ship. Reserved: {stockLevel.Reserved}, Requested: {request.Quantity}" : null));
        });

        //Adjust applies signed correct (+n/-n) with a mandatory reason
        app.MapPost("/api/stock/adjust", async (AdjustStockRequest request,HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) =>
        {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;

            if (request.Delta == 0)
            {
                throw new InvalidInputException("Delta cannot be zero.");
            }

            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                throw new InvalidInputException("A reason is required for stock adjustments.");
            }

            //Serialise as valid JSON, as Movement.Metadata is mapped to Postgres jsonb
            var metadataJson = JsonSerializer.Serialize(new { reason = request.Reason.Trim() });

            return await  strategy.ExecuteOperationAsync(
                new StockOperationRequest(
                    request.Sku,
                    request.LocationId,
                    Math.Abs(request.Delta), //passes the > 0 guard in ExecuteStockOperation Helper Function
                    request.IdempotencyKey,
                    metadataJson
                ),
                db,
                idempotency,
                MovementType.ADJUST,
                delta: request.Delta,
                reservedDelta: 0,
                validate: stockLevel => (stockLevel.OnHand + request.Delta) < stockLevel.Reserved ? $"Adjustment would take OnHand ({stockLevel.OnHand + request.Delta}) below Reserved ({stockLevel.Reserved})" : null);
        });

        //Transfer moves available stock for a single SKU between two locations (atomic transaction)
        app.MapPost("/api/stock/transfer", async (TransferStockRequest request, HttpRequest httpRequest, AppDbContext db, IStockConcurrencyStrategy strategy) => {
            var (idempotency, cached) = await IdempotencyHelper.BeginAsync(httpRequest, request, db);
            if (cached != null) return cached;

            return await strategy.TransferAsync(request, db, idempotency);
        });


        //endpoint to read number of retires
        app.MapGet("/api/debug/retries", (IStockConcurrencyStrategy strategy) => Results.Ok(new
        {
            activeStrategy = strategy.StrategyName,
            totalRetries = Interlocked.Read(ref OptimisticStockStrategy.TotalRetries)
        }));

 
         // Get stock across all locations for a single SKU
        app.MapGet("/api/stock/{sku}", async (string sku, AppDbContext db) =>
        {
            var levels = await db.StockLevels
                .AsNoTracking()
                .Where(s => s.Sku == sku)
                .OrderBy(s => s.LocationId)
                .Select(s => new
                {
                    locationId = s.LocationId,
                    onHand = s.OnHand,
                    reserved = s.Reserved,
                    available = s.OnHand - s.Reserved
                })
                .ToListAsync();

            if (levels.Count == 0)
            {
                throw new ResourceNotFoundException($"No stock records found for SKU '{sku}'.");
            }

            return Results.Ok(new
            {
                sku,
                totalOnHand = levels.Sum(l => l.onHand),
                totalReserved = levels.Sum(l => l.reserved),
                totalAvailable = levels.Sum(l => l.available),
                locations = levels
            });
        });

    
        //Using keyset pagination for effeicency, filter movement history bgy SKY and date range.
        app.MapGet("/api/movements", async (
            string sku,
            DateTimeOffset? from,
            DateTimeOffset? to,
            DateTimeOffset? afterCreatedAt,
            long? afterId,
            AppDbContext db,
            int limit = 50) =>
        {
            if (string.IsNullOrWhiteSpace(sku))
            {
                throw new InvalidInputException("Query parameter 'sku' is required.");
            }
            //clamp page size to prevent overly large requests or errors from negative numbers
            var pageSize = limit <= 0 ? 50 : Math.Min(limit, 200);

            var query = db.Movements
                .AsNoTracking()
                .Where(m => m.Sku == sku);

            if (from.HasValue)
            {
                query = query.Where(m => m.CreatedAt >= from.Value);
            }

            if (to.HasValue)
            {
                query = query.Where(m => m.CreatedAt <= to.Value);
            }

            //Jump past past (CreatedAt, id) seen using the composite index
            if (afterCreatedAt.HasValue && afterId.HasValue)
            {
                query = query.Where(m =>
                m.CreatedAt > afterCreatedAt.Value ||
                (m.CreatedAt == afterCreatedAt.Value && m.Id > afterId.Value));
            }

            else if (afterCreatedAt.HasValue || afterId.HasValue)
            {
                throw new InvalidInputException("Both 'afterCreatedAt' and 'afterId' must be provided together for keyset pagination.");
            }

            //Attempt to fetch one extra row to check if another page existd without a slow COUNT(*)
            var items = await query
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Take(pageSize + 1)
                .Select(m => new
                {
                    id = m.Id,
                    sku = m.Sku,
                    locationId = m.LocationId,
                    delta = m.Delta,
                    reservedDelta = m.ReservedDelta,
                    type = m.Type.ToString(),
                    transferId = m.TransferId,
                    idempotencyKey = m.IdempotencyKey,
                    createdAt = m.CreatedAt,
                    metadata = m.Metadata
                })
                .ToListAsync();

            var hasMore = items.Count > pageSize;
            if (hasMore)
            {
                items.RemoveAt(items.Count - 1);
            }

            var last = items.LastOrDefault();

            return Results.Ok(new
            {
                items,
                hasMore,
                nextCursor = hasMore && last is not null ? new { afterCreatedAt = last.createdAt, afterId = last.id } : null
            });
        });


    }
}

