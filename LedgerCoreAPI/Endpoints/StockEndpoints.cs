using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
namespace LedgerCoreAPI.Endpoints;

public static class StockEndpoints
{
    public static void MapStockEndpoints(this WebApplication app)
    {
        //Record incoming inventory by automatically updating current stock summary
        app.MapPost("/api/stock/receive", async (ReceiveStockRequest request, AppDbContext db) =>
        {
            if (request.Quantity <= 0)
            {
                return Results.BadRequest("Quantity must be greater than 0.");
            }

            //Wrap both writes into a single transaction for atomicity
            await using var tx = await db.Database.BeginTransactionAsync();

            //read stock summary (creating SKU/location row if not already exists)
            var stockLevel = await db.StockLevels.FindAsync(request.Sku, request.LocationId);

            if (stockLevel == null)
            {
                stockLevel = new StockLevel
                {
                    Sku = request.Sku,
                    LocationId = request.LocationId,
                    OnHand = request.Quantity,
                    Reserved = 0
                };
                db.StockLevels.Add(stockLevel);
            }
            else
            {
                stockLevel.OnHand += request.Quantity;
            }

            await db.SaveChangesAsync();

            //Append immutable movement record so ledger can be reconstructed from history
            var movement = new Movement
            {
                Sku = request.Sku,
                LocationId = request.LocationId,
                Delta = request.Quantity,
                ReservedDelta = 0,
                Type = MovementType.RECEIVE,
                Metadata = request.Metadata,
                IdempotencyKey = request.IdempotencyKey
            };
            db.Movements.Add(movement);

            await db.SaveChangesAsync();

            //Make both writes permanent together
            await tx.CommitAsync();

            //Derive available stock on the fly rather than storing in DB
            return Results.Ok(new
            {
                movementId = movement.Id,
                sku = stockLevel.Sku,
                locationId = stockLevel.LocationId,
                onHand = stockLevel.OnHand,
                reserved = stockLevel.Reserved,
                available = stockLevel.OnHand - stockLevel.Reserved
            });
        });  
    }
    
}

