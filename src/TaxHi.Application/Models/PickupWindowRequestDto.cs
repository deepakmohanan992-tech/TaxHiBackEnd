namespace TaxHi.Application.Models;

/// <summary>
/// Body of POST /api/search/pickupWindow: a pickup plus every later stop of the trip, in order. MultiCity sends each leg's
/// drop-off as a stop (a leg's pickup is the previous leg's drop-off), so the pickup rules (local radius, within state,
/// interstate) see the whole journey, not just Leg 1.
/// </summary>
public sealed class PickupWindowRequestDto
{
    public decimal? PickupLatitude { get; set; }
    public decimal? PickupLongitude { get; set; }
    public string? PickupPlaceId { get; set; }
    public List<PickupWindowStopDto>? Stops { get; set; }
}

/// <summary>One stop of a <see cref="PickupWindowRequestDto"/>: coordinates (both or neither) and/or a place id.</summary>
public sealed class PickupWindowStopDto
{
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public string? PlaceId { get; set; }
}
