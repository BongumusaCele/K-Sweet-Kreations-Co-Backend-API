using System.ComponentModel.DataAnnotations;

namespace K_Sweet_Kreations_Co_Backend_API.Models;

// Transactional outbox: saved with the business change, sent independently afterwards.
public class EmailDelivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(200)] public string EventKey { get; set; } = "";
    [MaxLength(150)] public string Recipient { get; set; } = "";
    [MaxLength(200)] public string Subject { get; set; } = "";
    public string TextBody { get; set; } = "";
    [MaxLength(20)] public string State { get; set; } = "Pending";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime NextAttemptAt { get; set; } = DateTime.UtcNow;
    public DateTime? FirstAttemptAt { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public int Attempts { get; set; }
    [MaxLength(300)] public string? ProviderMessageId { get; set; }
    [MaxLength(100)] public string? LastError { get; set; }
}
