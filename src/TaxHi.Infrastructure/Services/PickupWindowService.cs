using TaxHi.Application.Models;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

public sealed class PickupWindowService(IYardDistanceService yardDistanceService) : IPickupWindowService
{
    public async Task<PickupWindow> GetPickupWindowAsync(
        int? vendorId, decimal pickupLatitude, decimal pickupLongitude, CancellationToken cancellationToken = default)
    {
        var request = new AvailableCabListingRequestDto
        {
            VendorId = vendorId,
            PickupLatitude = pickupLatitude,
            PickupLongitude = pickupLongitude
        };

        // RoundTrip never measures the drop -> yard leg, so only the yard -> pickup distance is looked up.
        var distances = await yardDistanceService.GetYardDistancesAsync(
            request, new TripContext(TripModes.RoundTrip, 0), cancellationToken);

        decimal? nearest = distances.Where(d => d.ToPickupKm is not null).Select(d => d.ToPickupKm).Min();
        return PickupWindowPolicy.Evaluate(nearest, DateTime.Now);
    }
}
