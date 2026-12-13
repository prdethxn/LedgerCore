using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
namespace LedgerCoreAPI.Strategies;

//Allow Swapping between Pessimistic & Optimistic concurrency strategies
public interface IStockConcurrencyStrategy
{
    string StrategyName { get; }

    Task<IResult> ExecuteOperationAsync(
        StockOperationRequest request,
        AppDbContext db,
        MovementType type,
        int delta,
        int reservedDelta,
        Func<StockLevel, string?> validate,
        bool rowExists = false
    );

    Task<IResult> TransferAsync(
        TransferStockRequest request,
        AppDbContext db);
    
}