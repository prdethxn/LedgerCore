namespace LedgerCoreAPI.DTOs;
//JSON body sent by clients to receive stock
public record ReceiveStockRequest(
    string Sku,
    int LocationId,
    int Quantity,
    string? IdempotencyKey = null,
    string? Metadata = null);

//Request payload for RESERVE, RELEASE, and SHIP operations
public record StockOperationRequest(
    string Sku,
    int LocationId,
    int Quantity,
    string? IdempotencyKey = null,
    string? Metadata = null
);

//Request payload for signed inventory corrections
public record AdjustStockRequest(
    string Sku,
    int LocationId,
    int Delta,
    string Reason,
    string? IdempotencyKey = null
);

//Request payload for transferring stock from 1 location ot another
public record TransferStockRequest(
    string Sku,
    int FromLocationId,
    int ToLocationId,
    int Quantity,
    string? IdempotencyKey = null,
    string? Metadata = null
);