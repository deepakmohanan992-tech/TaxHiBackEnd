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
        int seats) => new()
    {
        CurrentPage = currentPage,
        PageSize = pageSize,
        Keyword = request.Keyword,
        VendorId = vendorId,
        FromDate = request.FromDate,
        ToDate = request.ToDate,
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
        LocalPackageId = request.LocalPackageId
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
