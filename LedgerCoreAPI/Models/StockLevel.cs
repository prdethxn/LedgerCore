using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
namespace LedgerCoreAPI.Models;

[Table("stock_levels")]
[PrimaryKey(nameof(Sku), nameof(LocationId))]
public class StockLevel{
    public string Sku { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public int OnHand { get; set; }
    public int Reserved {get ; set; }
    [Timestamp]
    public uint Version { get; set;}
    
}