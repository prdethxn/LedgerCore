namespace LedgerCoreAPI.DTOs;
//Request payload for transferring stock from 1 location ot another
public record TransferStockRequest(
    string Sku,
    int FromLocationId,
    int ToLocationId,
    int Quantity,
    string? IdempotencyKey = null,
    string? Metadata = null
);