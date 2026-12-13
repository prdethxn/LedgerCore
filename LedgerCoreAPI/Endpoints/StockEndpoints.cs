using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Text.Json;
using LedgerCoreAPI.Exceptions;
namespace LedgerCoreAPI.Endpoints;

public static class StockEndpoints
{
    //wrapper 
    private static Task<IResult> ExecuteStockOperationAsync(
        StockOperationRequest request,
        AppDbContext db,
        MovementType type,
        int delta,
        int reservedDelta,
        Func<StockLevel, string?> validate,
        bool rowExists = false) =>
        ExecuteOptimisticAsync(request, db, type, delta, reservedDelta, validate, rowExists);

    //counter to measure how many reties occur under load
    private static long _totalOptimisticRetries = 0;
    //Retries an atomic DB operation with backoff and jitter (optimistic concurrency)
    private static async Task<(T Result, int Retries)> ExecuteWithOptimisticRetryAsync<T>(
        AppDbContext db,
        Func<Task<T>> operation,
        int maxRetires = 25)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation();
                return (result, attempt);
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxRetires)
            {
                //Clear stale stockLevel and movement entities before re-reading to prevent future failures
                db.ChangeTracker.Clear();
                Interlocked.Increment(ref _totalOptimisticRetries);

                //Jitter, small random delay, prevents colliding threads from waking up at the same time
                var delayMs = Random.Shared.Next(2,10) * Math.Min(attempt + 1, 10);
                await Task.Delay(delayMs);
            }
        }
    }

    //optimistic version of transfer (findAsync + xmin loop)
    private static async Task<IResult> TransferOptimisticAsync(TransferStockRequest request, AppDbContext db)
    {
        if (request.Quantity <= 0)
        {
            throw new InvalidInputException("Quantity must be greather than 0.");
        }

        if (request.FromLocationId == request.ToLocationId)
        {
            throw new InvalidInputException("Source and destination cannot be the same.");
        }

        var ((transferId, outboundMovement, inboundMovement, sourceStock, destStock), retries) =
            await ExecuteWithOptimisticRetryAsync(db, async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();

                var source = await db.StockLevels.FindAsync(request.Sku, request.FromLocationId);
                if (source == null)
                {
                    throw new ResourceNotFoundException($"Source stock for SKU '{request.Sku}' at location {request.FromLocationId} does not exist.");
                }

                var sourceAvailable = source.OnHand - source.Reserved;
                if (sourceAvailable < request.Quantity)
                {
                    throw new InsufficientStockException($"Insufficient available stock at source location {request.FromLocationId}. Available: {sourceAvailable}, Requested: {request.Quantity}.");
                }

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
            from = ToStockResponse(outboundMovement.Id, sourceStock),
            to = ToStockResponse(inboundMovement.Id, destStock)
        });
    }

    //Optimistic version of single-location operations (FindAsync + xmin loop)
    private static async Task<IResult> ExecuteOptimisticAsync(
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
            throw new InvalidInputException("Quantity must be greater than zero");
        }

        var ((movement, stockLevel), retries) = await ExecuteWithOptimisticRetryAsync(db, async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            //EF core will auotmatically track the xmin concurrency token
            var currentStock = await db.StockLevels.FindAsync(request.Sku, request.LocationId);
            if (currentStock == null)
            {
                if (!rowExists)
                {
                    throw new ResourceNotFoundException($"Stock level for SKU '{request.Sku}' at location {request.LocationId} does not exist.");
                }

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
            {
                throw new InsufficientStockException(validationError);
            }

            currentStock.OnHand += delta;
            currentStock.Reserved += reservedDelta;

            //Will throw concurrency exception if another transaction modified this row's xmin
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

        return Results.Ok(ToStockResponse(movement.Id, stockLevel, retries));
    }
    

    private static async Task<IResult> ExecutePessimisticAsync(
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
            throw new InvalidInputException("Quantity must be greater than zero.");
        }
        //Start DB transaction to make all operations atomic
        await using var transaction = await db.Database.BeginTransactionAsync();
        
        //Use SELECT FOR UPDATE for each thread to aquire a row mutex lock, elimianting race conditions
        var stockLevel = await db.StockLevels
            .FromSqlInterpolated($"""
                SELECT *, xmin FROM stock_levels
                WHERE "Sku" = {request.Sku} AND "LocationId" = {request.LocationId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync();

        //Receive has to make a new row if it does not exist, other operations should return 404
        if (stockLevel == null)
        {
            if (!rowExists)
            {
                throw new ResourceNotFoundException($"Stock level for SKU '{request.Sku}' at location {request.LocationId} does not exist.");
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
            throw new InsufficientStockException(validationError);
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

    // Pessimistic version of transfer 
    private static async Task<IResult> TransferPessimisticAsync(TransferStockRequest request, AppDbContext db)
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
    }


    //Allow all endpoints to return same JSON format
    private static object ToStockResponse(long movementId, StockLevel stockLevel, int retries = 0) => new
    {
        MovementId = movementId,
        stockLevel.Sku,
        stockLevel.LocationId,
        stockLevel.OnHand,
        stockLevel.Reserved,
        Available = stockLevel.OnHand - stockLevel.Reserved,
        Retries = retries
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
                validate: stockLevel => (stockLevel.OnHand - stockLevel.Reserved) < request.Quantity ? $"Not enough available stock to reserve. Available: {stockLevel.OnHand - stockLevel.Reserved}, Requested: {request.Quantity}" :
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

        app.MapPost("/api/stock/ship", async (StockOperationRequest request, AppDbContext db) =>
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
                throw new InvalidInputException("Delta cannot be zero.");
            }

            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                throw new InvalidInputException("A reason is required for stock adjustments.");
            }

            //Serialise as valid JSON, as Movement.Metadata is mapped to Postgres jsonb
            var metadataJson = JsonSerializer.Serialize(new { reason = request.Reason.Trim() });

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

        //Transfer moves available stock for a single SKU between two locations (atomic transaction)
        app.MapPost("/api/stock/transfer", (TransferStockRequest request, AppDbContext db) => TransferOptimisticAsync(request, db));

        //endpoint to read number of retires
        app.MapGet("/api/debug/retries", () => Results.Ok(new { totalRetries = Interlocked.Read(ref _totalOptimisticRetries) }));
 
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

