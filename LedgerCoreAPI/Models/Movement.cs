using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace LedgerCoreAPI.Models;

[Table("movements")]
public class Movement
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public int Delta { get; set; }
    public int ReservedDelta { get; set; }
    public MovementType Type { get; set; }
    public Guid? TransferId { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
     [Column(TypeName = "jsonb")]
    public string? Metadata { get; set; }
}