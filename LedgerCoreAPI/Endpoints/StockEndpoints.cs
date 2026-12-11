using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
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
    }
    
}

