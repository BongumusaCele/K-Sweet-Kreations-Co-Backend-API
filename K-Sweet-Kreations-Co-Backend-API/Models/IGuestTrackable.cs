namespace K_Sweet_Kreations_Co_Backend_API.Models;

// An order or quote request that a guest can place without an account and reach with a tracking code.
public interface IGuestTrackable
{
    int? CustomerId { get; set; }
    string? GuestEmail { get; set; }
    string? TrackingCodeHash { get; set; }
}
