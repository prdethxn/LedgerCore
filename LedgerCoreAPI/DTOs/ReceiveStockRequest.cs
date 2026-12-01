namespace LedgerCoreAPI.DTOs;
//JSON body sent by clients to recieve stock
public record ReceiveStockRequest(
    string Sku, 
    int LocationId, 
    int Quantity, 
    string? IdempotencyKey = null, 
    string? Metadata = null);