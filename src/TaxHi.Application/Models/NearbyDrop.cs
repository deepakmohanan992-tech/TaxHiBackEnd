namespace TaxHi.Application.Models;

/// <summary>
/// A vehicle whose latest journey ended at / near the requested pickup within the window (USP_GetNearbyDropVehicles).
/// DeadKm is the road distance from that drop to the pickup; null = could not be measured (no mileage is then reduced).
/// </summary>
public sealed class NearbyDrop
{
    public int VehicleDetailsId { get; set; }
    public int? TripId { get; set; }
    public int? BookingId { get; set; }
    public DateTime PriorDropTime { get; set; }
    public decimal? DropLatitude { get; set; }
    public decimal? DropLongitude { get; set; }
    public decimal? DeadKm { get; set; }
}
