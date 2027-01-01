using System.Text.Json.Serialization;

namespace TaxHi.Application.Models;

public sealed class AvailableCabListing
{
    public int? VendorId { get; set; }
    public int? VehicleId { get; set; }
    public string? VehicleName { get; init; }
    public int? VehicleDetailsId { get; set; }
    public int? VehicleCategoryId { get; set; }
    public int? VehicleBrandId { get; set; }
    public string? FuelType { get; init; }

    /// <summary>The listed vehicle's fuel type (FuelTypeMaster.FuelTypeId) and AC configuration.</summary>
    public int? FuelTypeId { get; init; }
    public bool? IsAC { get; init; }

    /// <summary>Fuel types available for this vendor + category (the card's "Select Fuel Type" options). Id = FuelTypeId.</summary>
    public List<SelectedItems>? FuelTypeOptions { get; set; }

    /// <summary>AC configurations available for this vendor + category. Id 1 = AC, 0 = Non-AC.</summary>
    public List<SelectedItems>? ACOptions { get; set; }

    /// <summary>Raw procedure columns ('Id:Name|...' and '1|0'); turned into the option lists by the repository.</summary>
    [JsonIgnore] public string? FuelTypeOptionList { get; set; }
    [JsonIgnore] public string? ACOptionList { get; set; }
    /// <summary>Raw procedure column: distinct passenger seat counts (NoOfPassengerSeats) of this vendor + category, e.g. "5|12". Not serialised.</summary>
    [JsonIgnore] public string? SeatOptionList { get; set; }
    public string? VehicleImageURL { get; set; }
    public string? VehicleDescription { get; init; }
    public decimal? DiscountPercentage { get; init; }
    public decimal? OriginalAmount { get; init; }
    public decimal? DiscountedAmount { get; init; }
    public decimal? GSTPercentage { get; init; }
    public decimal? GSTAmount { get; init; }
    /// <summary>Platform fee: OriginalAmount x RazorpayPlatformPercentage / 100, rounded to 2 places. Already included in FinalFare; null when there is no fare.</summary>
    public decimal? PlatformAmount { get; init; }
    public decimal? IncludedKilometres { get; init; }
    public decimal? PostLimitChargePerKM { get; init; }
    public string? Inclusions { get; init; }
    public string? AvailabilityStatus { get; init; }
    public string? AvailableFrom { get; set; }

    // Trip-mode fields (Oneway / RoundTrip / Airport). Null, and left out of the JSON, for the legacy km-based listing.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TripMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RateAlgorithm { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YardId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? YardName { get; set; }
    /// <summary>Yard -> pickup road distance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? YardToPickupKm { get; set; }
    /// <summary>OK, or YardDistanceMissing when no usable yard distance exists (the vehicle is then Unavailable).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? YardDistanceStatus { get; set; }
    /// <summary>Customer journey, pickup -> drop.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? CustomerJourneyKm { get; set; }
    /// <summary>Total billed distance including yard movement.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? TotalCalculatedKm { get; set; }
    /// <summary>
    /// MultiCity only: last drop-off -> yard road distance (the return leg of the yard-to-yard loop), so
    /// TotalCalculatedKm = YardToPickupKm + CustomerJourneyKm + YardReturnKm.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? YardReturnKm { get; set; }
    /// <summary>MultiCity only: the ordered legs the fare was calculated for, each with its road distance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<MultiCityLegDto>? Legs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? BilledDays { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? ExtraKm { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? ExtraKmAmount { get; set; }
    /// <summary>Airport mode: sum of the applicable airport charges (0 when none). Not part of OriginalAmount.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? AirportCharges { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AirportChargeItem>? AirportChargeItems { get; set; }
    /// <summary>OriginalAmount + GSTAmount + AirportCharges + PlatformAmount (the platform fee is included exactly once).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? FinalFare { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? HalfPayAmount { get; set; }

    /// <summary>
    /// Local mode: reports the pickup -> drop road distance the request was measured with (the same distance Oneway uses)
    /// as CustomerJourneyKm and TotalCalculatedKm, so a Local listing carries both fields like the other trip modes. A Local
    /// trip has no yard movement, so the two are equal. 0 means the pickup and drop are the same point or the distance
    /// could not be measured. Informational only: the package fare does not depend on it. Rows of every other mode are
    /// left untouched, and a value the procedure already returned is kept.
    /// </summary>
    public static void ApplyLocalJourneyKm(IEnumerable<AvailableCabListing> rows, string? mode, decimal km)
    {
        if (TripModes.Normalize(mode) != TripModes.Local || km < 0) return;
        foreach (var row in rows)
        {
            row.CustomerJourneyKm ??= km;
            row.TotalCalculatedKm ??= km;
        }
    }

    // Nearby drop-off auto-selection. Null, and left out of the JSON, unless this vehicle was picked for that reason.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AutoSelected { get; set; }
    /// <summary>NEARBY_DROP_WITHIN_6H.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AutoSelectedReason { get; set; }
    /// <summary>The booking whose drop-off the vehicle is coming from; null for a trip not booked through TaxHi.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ReferenceBookingId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ReferenceTripId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? PriorDropTime { get; set; }
    /// <summary>Yard -> pickup km minus prior drop -> pickup km (never negative). YardToPickupKm is then the shorter of the two.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? EstimatedDeadKmSaved { get; set; }

    // Local-mode package fields. Null, and left out of the JSON, for every other listing.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LocalPackageId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PackageName { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? PackageHours { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? PackageKms { get; set; }
    /// <summary>Package rate excluding GST.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? PackageRate { get; set; }
    /// <summary>Oneway / RoundTrip with a package: Applied | NotConfigured | KmsExceeded | RateExceeded | Unavailable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PackageStatus { get; set; }
}
