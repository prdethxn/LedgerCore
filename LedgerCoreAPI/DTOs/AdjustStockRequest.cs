namespace LedgerCoreAPI.DTOs;
//Request payload for signed inventory corrections
public record AdjustStockRequest(
    string Sku,
    int LocationId,
    int Delta,
    string Reason,
    string? IdempotencyKey = null
);