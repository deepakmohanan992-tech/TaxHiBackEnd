using System.ComponentModel.DataAnnotations;

namespace TaxHi.Application.Models;

/// <summary>
/// One leg of a MultiCity trip. Used by the listing request and by the booking request; legs are ordered by their position
/// in the list (Leg 1 first). PickupTime is only meaningful on Leg 1 and is ignored on every other leg.
/// </summary>
public sealed class MultiCityLegDto
{
    [StringLength(300)] public string? PickupCity { get; init; }
    [StringLength(300)] public string? PickupPlaceId { get; init; }
    [Range(-90, 90)] public decimal? PickupLatitude { get; init; }
    [Range(-180, 180)] public decimal? PickupLongitude { get; init; }

    [StringLength(300)] public string? DropoffCity { get; init; }
    [StringLength(300)] public string? DropPlaceId { get; init; }
    [Range(-90, 90)] public decimal? DropLatitude { get; init; }
    [Range(-180, 180)] public decimal? DropLongitude { get; init; }

    public DateOnly? PickupDate { get; init; }

    /// <summary>Leg 1 only.</summary>
    public TimeOnly? PickupTime { get; init; }

    /// <summary>
    /// Road distance of the leg (pickup -> drop-off). Filled by the API when pricing (availableCabListing returns it per leg);
    /// on a booking request it is the value the listing returned and is stored as sent, for display only.
    /// </summary>
    public decimal? DistanceKm { get; init; }
}

public static class MultiCityRules
{
    public const int MinLegs = 1;
    public const int MaxLegs = 6;

    /// <summary>
    /// Rate algorithm a MultiCity trip is priced with: the full yard-to-yard loop
    /// (Yard -> Leg 1 pickup -> every leg drop-off in order -> Yard), i.e. 100% of the last drop-off -> yard distance is billed.
    /// The vendor's ReturnTripRatePerc only applies to Oneway / Airport and is never used here.
    /// </summary>
    public const int FullReturnRateAlgorithm = 200;

    /// <summary>
    /// The legs as one continuous journey: every leg after Leg 1 starts at the previous leg's drop-off (city, place id and
    /// coordinates), whatever pickup was sent. Leg 1 is unchanged. The journey is therefore
    /// Leg 1 pickup -> Leg 1 drop-off -> Leg 2 drop-off -> ... -> last drop-off.
    /// </summary>
    public static List<MultiCityLegDto> Chain(IReadOnlyList<MultiCityLegDto> legs)
    {
        var chained = new List<MultiCityLegDto>(legs.Count);
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var previous = i == 0 ? null : legs[i - 1];
            if (leg is null || previous is null)
            {
                chained.Add(leg!);
                continue;
            }

            chained.Add(new MultiCityLegDto
            {
                PickupCity = previous.DropoffCity,
                PickupPlaceId = previous.DropPlaceId,
                PickupLatitude = previous.DropLatitude,
                PickupLongitude = previous.DropLongitude,
                DropoffCity = leg.DropoffCity,
                DropPlaceId = leg.DropPlaceId,
                DropLatitude = leg.DropLatitude,
                DropLongitude = leg.DropLongitude,
                PickupDate = leg.PickupDate,
                // Only Leg 1 has a pickup time.
                PickupTime = null,
                DistanceKm = leg.DistanceKm
            });
        }

        return chained;
    }

    /// <summary>A copy of <paramref name="leg"/> carrying the given road distance.</summary>
    public static MultiCityLegDto WithDistance(MultiCityLegDto leg, decimal? distanceKm) => new()
    {
        PickupCity = leg.PickupCity,
        PickupPlaceId = leg.PickupPlaceId,
        PickupLatitude = leg.PickupLatitude,
        PickupLongitude = leg.PickupLongitude,
        DropoffCity = leg.DropoffCity,
        DropPlaceId = leg.DropPlaceId,
        DropLatitude = leg.DropLatitude,
        DropLongitude = leg.DropLongitude,
        PickupDate = leg.PickupDate,
        PickupTime = leg.PickupTime,
        DistanceKm = distanceKm
    };

    /// <summary>Null when the legs are valid, otherwise (message, error code).</summary>
    public static (string Message, string Code)? Validate(IReadOnlyList<MultiCityLegDto>? legs, bool requireCoordinates)
    {
        if (legs is null || legs.Count < MinLegs)
            return ($"A MultiCity trip needs at least {MinLegs} leg.", "MULTICITY_LEGS_REQUIRED");
        if (legs.Count > MaxLegs)
            return ($"A MultiCity trip can have at most {MaxLegs} legs.", "MULTICITY_TOO_MANY_LEGS");

        DateOnly? previous = null;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var n = i + 1;
            if (leg is null || string.IsNullOrWhiteSpace(leg.PickupCity) || string.IsNullOrWhiteSpace(leg.DropoffCity))
                return ($"Leg {n}: pickup and drop-off cities are required.", "MULTICITY_LEG_LOCATION_REQUIRED");
            if (leg.PickupLatitude.HasValue != leg.PickupLongitude.HasValue || leg.DropLatitude.HasValue != leg.DropLongitude.HasValue)
                return ($"Leg {n}: latitude and longitude must be provided together.", "MULTICITY_LEG_INVALID_COORDINATES");
            if (requireCoordinates && (!leg.PickupLatitude.HasValue || !leg.DropLatitude.HasValue))
                return ($"Leg {n}: pickup and drop-off coordinates are required.", "MULTICITY_LEG_INVALID_COORDINATES");
            if (string.Equals(leg.PickupCity.Trim(), leg.DropoffCity.Trim(), StringComparison.OrdinalIgnoreCase))
                return ($"Leg {n}: pickup and drop-off must be different.", "MULTICITY_LEG_SAME_LOCATION");
            if (leg.PickupDate is not { } date)
                return ($"Leg {n}: pickup date is required.", "MULTICITY_LEG_DATE_REQUIRED");
            if (i == 0 && leg.PickupTime is null)
                return ("Leg 1: pickup time is required.", "MULTICITY_LEG_TIME_REQUIRED");
            if (previous is { } before && date < before)
                return ($"Leg {n}: pickup date cannot be before the previous leg.", "MULTICITY_LEG_DATE_ORDER");
            previous = date;
        }

        return null;
    }
}
