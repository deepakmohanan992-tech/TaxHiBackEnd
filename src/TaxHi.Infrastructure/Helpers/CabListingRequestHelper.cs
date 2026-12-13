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
        Mode = request.Mode
    };

    /// <summary>True when the request names both a pickup and a drop (place id or coordinates), i.e. it is a listing query.</summary>
    public static bool HasLocations(this AvailableCabListingRequestDto request) =>
        (!string.IsNullOrWhiteSpace(request.PickupPlaceId) || request.PickupLatitude.HasValue || request.PickupLongitude.HasValue)
        && (!string.IsNullOrWhiteSpace(request.DropPlaceId) || request.DropLatitude.HasValue || request.DropLongitude.HasValue);
}
