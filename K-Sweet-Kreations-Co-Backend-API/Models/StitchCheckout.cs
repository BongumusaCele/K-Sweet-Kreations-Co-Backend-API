using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace K_Sweet_Kreations_Co_Backend_API.Models;
public class StitchCheckout
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public CustomerOrder Order { get; set; } = null!;
    [MaxLength(50)] public string Reference { get; set; } = "";
    [Column(TypeName = "decimal(10,2)")] public decimal Amount { get; set; }
    [MaxLength(100)] public string? LinkId { get; set; }
    [MaxLength(100)] public string? ProviderPaymentId { get; set; }
    [MaxLength(100)] public string? MessageId { get; set; }
    [MaxLength(500)] public string? Url { get; set; }
    [MaxLength(20)] public string State { get; set; } = "Creating";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
