using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Text.Json;
namespace LedgerCoreAPI.Endpoints;

public static class StockEndpoints
{

    private static async Task<IResult> ExecuteStockOperationAsync(
        StockOperationRequest request,
        AppDbContext db,
        MovementType type,
        int delta,
        int reservedDelta,
        Func<StockLevel, string?> validate,
        bool rowExists = false)
    {
        if (request.Quantity <= 0)
        {
            return Results.BadRequest(new { error = "Quantity must be greater than zero."});
        }
        //Start DB transcation to make all operaitons atomic
        await using var transaction = await db.Database.BeginTransactionAsync();

        var stockLevel = await db.StockLevels.FindAsync(request.Sku, request.LocationId);

        //Recive has to make a new row if it does not exist, other operations should return 404
        if (stockLevel == null)
        {   if (!rowExists)
            {
                return Results.NotFound(new {error = $"Stock level for SKU '{request.Sku}' at location {request.LocationId} does not exist."});
            }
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
        {
            return Results.BadRequest(new { error = validationError });
        }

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
            IdempotencyKey = request.IdempotencyKey,
            Metadata = request.Metadata
        };
        db.Movements.Add(movement);
        await db.SaveChangesAsync();
        
        await transaction.CommitAsync();
        return Results.Ok(ToStockResponse(movement.Id, stockLevel));
    }

    //Allow all endpoints to return same JSON format
    private static object ToStockResponse(long movementId, StockLevel stockLevel) => new
    {
        MovementId = movementId,
        Sku = stockLevel.Sku,
        LocationId = stockLevel.LocationId,
        OnHand = stockLevel.OnHand,
        Reserved = stockLevel.Reserved,
        Available = stockLevel.OnHand - stockLevel.Reserved 
    };


    public static void MapStockEndpoints(this WebApplication app)
    {
        app.MapPost("/api/stock/receive", async (ReceiveStockRequest request, AppDbContext db) =>
        {
            return await ExecuteStockOperationAsync(
                new StockOperationRequest(request.Sku, request.LocationId, request.Quantity, request.IdempotencyKey, request.Metadata),
                db,
                MovementType.RECEIVE,
                delta: request.Quantity,
                reservedDelta: 0,
                validate: stockLevel => null,
                rowExists: true);
        });
        

        app.MapPost("/api/stock/reserve", async (StockOperationRequest request, AppDbContext db) =>
        {
            return await ExecuteStockOperationAsync(
                request,
                db,
                MovementType.RESERVE,
                delta: 0,
                reservedDelta: request.Quantity,
                validate: stockLevel => (stockLevel.OnHand - stockLevel.Reserved) < request.Quantity ? $"Not enough avaliable stock to reserve. Avaliable: {stockLevel.OnHand - stockLevel.Reserved}, Requested: {request.Quantity}" : 
               (null) 
            );
        });

        app.MapPost("/api/stock/release", async (StockOperationRequest request, AppDbContext db) =>
        {
            return await ExecuteStockOperationAsync(
                request,
                db,
                MovementType.RELEASE,
                delta: 0,
                reservedDelta: -request.Quantity,
                validate: stockLevel => (stockLevel.Reserved < request.Quantity ? $"Not enough reserved stock to release. Reserved: {stockLevel.Reserved}, Requested: {request.Quantity}" : null)
            );
        });

        app.MapPost("/api/stock/ship", async( StockOperationRequest request, AppDbContext db) =>
        {
            return await ExecuteStockOperationAsync(
                request,
                db,
                MovementType.SHIP,
                delta: -request.Quantity,
                reservedDelta: -request.Quantity,
                validate: stockLevel => (stockLevel.Reserved < request.Quantity ? $"Not enough reserved stock to ship. Reserved: {stockLevel.Reserved}, Requested: {request.Quantity}" : null)); 
        });

        //Adjust applies signed correct (+n/-n) with a mandatory reason
        app.MapPost("/api/stock/adjust", async (AdjustStockRequest request, AppDbContext db) =>
        {
            if (request.Delta == 0)
            {
                return Results.BadRequest(new {error = "Delta cannot be zero. "});
            }

            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return Results.BadRequest(new { error = "A reason is required for stock adjustments."});
            }

            //Serialise as valid JSON, as Movement.Metadata is mapped to Postgres jsonb
            var metadataJson = JsonSerializer.Serialize(new {reason = request.Reason.Trim()});

            return await ExecuteStockOperationAsync(
                new StockOperationRequest(
                    request.Sku,
                    request.LocationId,
                    Math.Abs(request.Delta), //passes the > 0 guard in ExecuteStockOperation Helper Function
                    request.IdempotencyKey,
                    metadataJson
                ),
                db,
                MovementType.ADJUST,
                delta: request.Delta,
                reservedDelta: 0,
                validate: stockLevel => (stockLevel.OnHand + request.Delta) < stockLevel.Reserved ? $"Adjustment would take OnHand ({stockLevel.OnHand + request.Delta}) below Reserved ({stockLevel.Reserved})" : null);
        });

        //Transfer moves avaliable stock for a single SKU between two locations (atomic transaction)
        app.MapPost("/api/stock/transfer", async (TransferStockRequest request, AppDbContext db) =>
        {
            if (request.Quantity <= 0)
            {
                return Results.BadRequest(new {error = "Quantity must be greater than zero."});
            }

            if (request.FromLocationId == request.ToLocationId)
            {
                return Results.BadRequest(new {error = "Source and destination cannot be the same"});
            }

            await using var transaction = await db.Database.BeginTransactionAsync();

            //Verify source location exists and has enough stock
            var sourceStock = await db.StockLevels.FindAsync(request.Sku, request.FromLocationId);

            if (sourceStock == null)
            {
             return Results.NotFound(new { error = $"Source stock for SKU '{request.Sku}' at location {request.FromLocationId} does not exist." });
            }

            var sourceAvailable = sourceStock.OnHand - sourceStock.Reserved;
            if (sourceAvailable < request.Quantity)
            {
            return Results.BadRequest(new { error = $"Insufficient available stock at source location {request.FromLocationId}. Available: {sourceAvailable}, Requested: {request.Quantity}." });
            }

            //Find/create destination location stock row
            var destStock = await db.StockLevels.FindAsync(request.Sku, request.ToLocationId);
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

            //Apply balance chnages across locations
            sourceStock.OnHand -= request.Quantity;
            destStock.OnHand += request.Quantity;
            await db.SaveChangesAsync();
            //write double-entry movement rows linked by a dshared id
            var transferId = Guid.NewGuid();

            var outboundMovement = new Movement
            {
                Sku = request.Sku,
                LocationId = request.FromLocationId,
                Delta = -request.Quantity,
                ReservedDelta = 0,
                Type = MovementType.TRANSFER,
                TransferId = transferId,
                IdempotencyKey = request.IdempotencyKey,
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
                IdempotencyKey = request.IdempotencyKey,
                Metadata = request.Metadata
            };

            db.Movements.AddRange(outboundMovement, inboundMovement);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            return Results.Ok(new
            {
                transferId,
                sku = request.Sku,
                quantity = request.Quantity,
                from = ToStockResponse(outboundMovement.Id, sourceStock),
                to = ToStockResponse(inboundMovement.Id, destStock)
            });

        });

        //Get stock across all locations for a single SKU
        app.MapGet("/api/stock/{sku}", async(string sku, AppDbContext db) =>
        {
            var levels = await db.StockLevels
                .AsNoTracking()
                .Where(s => s.Sku == sku)
                .OrderBy(s => s.LocationId)
                .Select( s=> new
                {
                    locationId = s.LocationId,
                    onHand = s.OnHand,
                    reserved = s.Reserved,
                    avaliable = s.OnHand - s.Reserved
                })
                .ToListAsync();
            
            if (levels.Count == 0)
            {
                return Results.NotFound(new { error = $"No stock records found for SKU '{sku}'." });
            }

            return Results.Ok(new
            {
                sku,
                totalOnHand = levels.Sum(l => l.onHand),
                totalReserved = levels.Sum(l => l.reserved),
                totalAvaliable = levels.Sum(l => l.avaliable),
                locations = levels
            });
    
        });

        //Using keyset pagination for effeicency, filter movement history bgy SKY and date range.
        app.MapGet("/api/movements", async(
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
                return Results.BadRequest(new {error = "Query parameter 'sku' is required."});
            }
            //calmp page size to prevent overly large requests or errors from negative numebrs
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
                return Results.BadRequest(new {error = "Both 'afterCreatedAt' and 'afterId' must be provided together for keyset pagination."});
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
                nextCursor = hasMore && last is not null ? new {afterCreatedAt = last.createdAt, afterId = last.id} : null
            });
        }); 

        
    } 
}

