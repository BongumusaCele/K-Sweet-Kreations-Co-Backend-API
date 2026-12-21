
namespace K_Sweet_Kreations_Co_Backend_API.Observers
{
    public sealed record OrderStatusChangedEvent(
        int OrderId,
        int? CustomerId, // null for guest orders, which have no account to notify
        string PreviousStatus,
        string NewStatus,
        DateTime ChangedAt
    );
}
