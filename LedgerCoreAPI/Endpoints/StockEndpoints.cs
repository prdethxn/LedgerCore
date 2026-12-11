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
        Func<StockLevel, string?> validate)
    {
        if (request.Quantity <= 0)
        {
            return Results.BadRequest(new { error = "Quantity must be greater than zero."});
        }
        //Start DB transcation to make all operaitons atomic
        await using var transaction = await db.Database.BeginTransactionAsync();

        var stockLevel = await db.StockLevels.FindAsync(request.Sku, request.LocationId);

        if (stockLevel == null)
        {
            return Results.NotFound(new {error = $"SKU' {request.Sku}' not found at location {request.LocationId}."});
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
        
    }
    
}

