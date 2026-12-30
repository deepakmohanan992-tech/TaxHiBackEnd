namespace TaxHi.Application.Models;

/// <summary>An active vendor yard (TransportVendorYard).</summary>
public sealed class VendorYard
{
    public int YardId { get; set; }
    public int VendorId { get; set; }
    public string? YardName { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }

    /// <summary>The vendor's TaxhiBEVendorConfig.MaxPickupDistanceKm (yard -> pickup); null = no restriction. The procedure applies it.</summary>
    public int? MaxPickupDistanceKm { get; set; }
}

/// <summary>A restricted vendor's maximum pickup distance with the vehicle's own active yard (no coordinates when it has none).</summary>
public sealed class VehiclePickupLimit
{
    public int MaxPickupDistanceKm { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
}

/// <summary>
/// Road distances of one yard: ToPickupKm is yard -> pickup, ToDropKm is drop -> yard. The drop distance is measured only when the
/// trip charges part of the way back to the yard (Oneway / Airport with a rate algorithm above 100); otherwise it stays null.
/// A null distance means "could not be resolved": the procedure never treats it as 0 km.
/// NearDrop: the yard is within its vendor's MaxPickupDistanceKm of the drop, so its cabs are listed wherever the pickup is.
/// </summary>
public sealed record YardDistance(int YardId, decimal? ToPickupKm, decimal? ToDropKm = null, bool NearDrop = false);

/// <summary>One airport charge applied to a listed vehicle.</summary>
public sealed class AirportChargeItem
{
    public string ChargeName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}
