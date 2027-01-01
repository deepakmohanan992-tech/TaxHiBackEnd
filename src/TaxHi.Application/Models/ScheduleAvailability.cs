namespace TaxHi.Application.Models;

/// <summary>
/// The new trip whose neighbouring trips are looked at (USP_GetScheduleNeighbours). Either the trip itself (listing and
/// booking save), or <see cref="GatewayOrderId"/> alone for a booking whose payment is about to be confirmed.
/// </summary>
public sealed record ScheduleQuery
{
    public int? VendorId { get; init; }
    public int? VehicleDetailsId { get; init; }
    public DateTime? PickupDateTime { get; init; }
    /// <summary>When the new trip ends; null = unknown.</summary>
    public DateTime? EndDateTime { get; init; }
    public string? PickupPlaceId { get; init; }
    public decimal? PickupLatitude { get; init; }
    public decimal? PickupLongitude { get; init; }
    /// <summary>Where the vehicle is when the new trip ends (a round trip ends at its pickup); null = unknown.</summary>
    public string? EndPlaceId { get; init; }
    public decimal? EndLatitude { get; init; }
    public decimal? EndLongitude { get; init; }
    public string? GatewayOrderId { get; init; }
}

/// <summary>One drive the vehicle would have to make between the new trip and a neighbouring one.</summary>
public sealed class ScheduleDrive
{
    public int TripId { get; set; }
    public decimal FromLatitude { get; set; }
    public decimal FromLongitude { get; set; }
    public decimal ToLatitude { get; set; }
    public decimal ToLongitude { get; set; }
}

/// <summary>What the procedures need for the travel-time check: the measured drives and the new trip's end.</summary>
public sealed record ScheduleCheck(ScheduleQuery Trip, string TravelXml);
