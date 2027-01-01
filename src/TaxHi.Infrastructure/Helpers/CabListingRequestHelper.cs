using TaxHi.Application.Models;

namespace TaxHi.Infrastructure.Helpers;

internal static class CabListingRequestHelper
{
    /// <summary>A copy of <paramref name="request"/> (its properties are init-only) with the given paging and filters.</summary>
    public static AvailableCabListingRequestDto Copy(
        this AvailableCabListingRequestDto request,
        int currentPage,
        int pageSize,
        int? vendorId,
        List<int>? vehicleType,
        int seats,
        IReadOnlyList<NearbyDrop>? nearbyDrops = null,
        ScheduleCheck? schedule = null) => new()
    {
        CurrentPage = currentPage,
        PageSize = pageSize,
        Keyword = request.Keyword,
        VendorId = vendorId,
        FromDate = request.FromDate,
        ToDate = request.ToDate,
        PickupTime = request.PickupTime,
        ReturnTime = request.ReturnTime,
        PickupPlaceId = request.PickupPlaceId,
        PickupLatitude = request.PickupLatitude,
        PickupLongitude = request.PickupLongitude,
        DropPlaceId = request.DropPlaceId,
        DropLatitude = request.DropLatitude,
        DropLongitude = request.DropLongitude,
        VehicleType = vehicleType,
        Seats = seats,
        Recommended = request.Recommended,
        FuelTypeId = request.FuelTypeId,
        IsAC = request.IsAC,
        VehicleDetailsId = request.VehicleDetailsId,
        Mode = request.Mode,
        LocalPackageId = request.LocalPackageId,
        Legs = request.Legs,
        SkipPackageRate = request.SkipPackageRate,
        IsMultiCity = request.IsMultiCity,
        NearbyDrops = nearbyDrops,
        Schedule = schedule
    };

    /// <summary>
    /// True when the request is a listing query: a pickup and a drop (place id or coordinates), or, for Local mode with a
    /// selected package, a pickup alone (the same rule availableCabListing applies).
    /// </summary>
    public static bool HasLocations(this AvailableCabListingRequestDto request)
    {
        var hasPickup = !string.IsNullOrWhiteSpace(request.PickupPlaceId) || request.PickupLatitude.HasValue || request.PickupLongitude.HasValue;
        var hasDrop = !string.IsNullOrWhiteSpace(request.DropPlaceId) || request.DropLatitude.HasValue || request.DropLongitude.HasValue;
        var localPackageSearch = TripModes.Normalize(request.Mode) == TripModes.Local && request.LocalPackageId.HasValue;
        return hasPickup && (hasDrop || localPackageSearch);
    }
}

internal static class MultiCityRequestHelper
{
    /// <summary>
    /// The Oneway request a MultiCity search is priced as: the journey runs from the first leg's pickup to the last leg's drop,
    /// from the first leg's date to the last leg's date. The legs and any package are not carried over.
    /// </summary>
    public static AvailableCabListingRequestDto ToOnewayJourney(this AvailableCabListingRequestDto request, MultiCityLegDto first, MultiCityLegDto last) => new()
    {
        CurrentPage = request.CurrentPage,
        PageSize = request.PageSize,
        Keyword = request.Keyword,
        VendorId = request.VendorId,
        FromDate = first.PickupDate,
        ToDate = last.PickupDate,
        PickupTime = first.PickupTime ?? request.PickupTime,
        PickupPlaceId = first.PickupPlaceId,
        PickupLatitude = first.PickupLatitude,
        PickupLongitude = first.PickupLongitude,
        DropPlaceId = last.DropPlaceId,
        DropLatitude = last.DropLatitude,
        DropLongitude = last.DropLongitude,
        VehicleType = request.VehicleType,
        Seats = request.Seats,
        Recommended = request.Recommended,
        FuelTypeId = request.FuelTypeId,
        IsAC = request.IsAC,
        VehicleDetailsId = request.VehicleDetailsId,
        Mode = TripModes.Oneway,
        // Package-wise rates apply to Oneway and RoundTrip only; MultiCity never gets a package.
        SkipPackageRate = true,
        // Full yard-to-yard loop with no rate algorithm, priced from each vehicle's own yard (USP_GetAvailableCabListing @IsMultiCity).
        IsMultiCity = true
    };
}
