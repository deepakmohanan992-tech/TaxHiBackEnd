namespace TaxHi.Application.Models;

/// <summary>One state a vendor may operate in (TaxhiBEStatesForBookingEngine). Bounds are the state's viewport and may be null.</summary>
public sealed class BookingEngineState
{
    public int Id { get; set; }
    public int VendorId { get; set; }
    public string StateName { get; set; } = string.Empty;
    public decimal? MinLat { get; set; }
    public decimal? MinLng { get; set; }
    public decimal? MaxLat { get; set; }
    public decimal? MaxLng { get; set; }
    public bool IsActive { get; set; } = true;

    public bool HasBounds => MinLat.HasValue && MinLng.HasValue && MaxLat.HasValue && MaxLng.HasValue;

    public bool Contains(decimal latitude, decimal longitude) =>
        HasBounds && latitude >= MinLat!.Value && latitude <= MaxLat!.Value && longitude >= MinLng!.Value && longitude <= MaxLng!.Value;
}

/// <summary>A pickup, drop or waypoint to check against the vendor's allowed states.</summary>
public sealed record LocationToValidate(string? PlaceId, decimal? Latitude, decimal? Longitude, string Label);
