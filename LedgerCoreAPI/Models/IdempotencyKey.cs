using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace LedgerCoreAPI.Models;

[Table("idempotency_keys")]
public class IdempotencyKey
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public string Key { get; set; } = string.Empty;

    public string RequestHash { get; set; } = string.Empty;

    public int ResponseStatus { get; set; }

    public string ResponseBody { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
