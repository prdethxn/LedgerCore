namespace LedgerCoreAPI.DTOs;
//JSON body sent by clients to receive stock
public record ReceiveStockRequest(
    string Sku,
    int LocationId,
    int Quantity,
    string? IdempotencyKey = null,
    string? Metadata = null);