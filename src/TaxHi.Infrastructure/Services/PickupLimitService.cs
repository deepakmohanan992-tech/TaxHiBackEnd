using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// The vendor's maximum pickup distance (TaxhiBEVendorConfig.MaxPickupDistanceKm) checked again when a booking is saved, by the
/// same rule as the cab listing: the road distance from the vehicle's own yard to the pickup or the drop, unknown distances rejected.
/// </summary>
public sealed class PickupLimitService(IPickupLimitRepository repository, IRouteDistanceService routeDistanceService) : IPickupLimitService
{
    public async Task<(string Message, string Code)?> ValidateAsync(
        int vehicleDetailsId, decimal? pickupLatitude, decimal? pickupLongitude, CancellationToken cancellationToken = default,
        decimal? dropLatitude = null, decimal? dropLongitude = null)
    {
        var limit = await repository.GetVehiclePickupLimitAsync(vehicleDetailsId, cancellationToken);
        if (limit is null)
            return null;

        if (pickupLatitude is null || pickupLongitude is null)
            return ("Please select the pickup location from the suggestions so this vehicle's pickup distance can be checked.",
                "PICKUP_LOCATION_REQUIRED");

        var km = await routeDistanceService.CalculateKmBetweenAsync(
            limit.Latitude, limit.Longitude, pickupLatitude, pickupLongitude, cancellationToken);
        if (km <= limit.MaxPickupDistanceKm)
            return null;

        // The same rule as the listing: a yard near the drop also serves the booking.
        if (dropLatitude is not null && dropLongitude is not null
            && await routeDistanceService.CalculateKmBetweenAsync(
                limit.Latitude, limit.Longitude, dropLatitude, dropLongitude, cancellationToken) <= limit.MaxPickupDistanceKm)
            return null;

        return ("This vehicle does not serve the selected pickup location. Please choose another pickup location or search again for other vehicles.",
                "PICKUP_DISTANCE_EXCEEDED");
    }
}
