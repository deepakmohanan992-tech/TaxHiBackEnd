using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

public sealed class YardDistanceService(
    ISearchRepository searchRepository,
    IRouteDistanceService routeDistanceService,
    ILogger<YardDistanceService> logger) : IYardDistanceService
{
    private const int MaxParallelLookups = 4;

    /// <summary>Rate algorithm that charges none of the drop -> yard leg; above it the drop distance is needed.</summary>
    internal const int NoReturnLegAlgorithm = TripContextService.DefaultRateAlgorithm;

    public async Task<IReadOnlyList<YardDistance>> GetYardDistancesAsync(
        AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default) =>
        await MeasureAsync(await searchRepository.GetVendorYardsAsync(request.VendorId, cancellationToken), request, trip, cancellationToken);

    public async Task<IReadOnlyList<YardDistance>> GetVehicleYardDistancesAsync(
        AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default) =>
        await MeasureAsync(await searchRepository.GetVendorYardsAsync(request.VendorId, cancellationToken, onlyYardsWithVehicles: true), request, trip, cancellationToken);

    public async Task<IReadOnlyList<YardDistance>?> GetPickupLimitDistancesAsync(
        AvailableCabListingRequestDto request, CancellationToken cancellationToken = default)
    {
        var yards = (await searchRepository.GetVendorYardsAsync(request.VendorId, cancellationToken, onlyYardsWithVehicles: true))
            .Where(y => y.MaxPickupDistanceKm is not null)
            .ToList();
        // RoundTrip never measures the drop -> yard leg, so only the yard -> pickup distance is looked up.
        return yards.Count == 0 ? null : await MeasureAsync(yards, request, new TripContext(TripModes.RoundTrip, 0), cancellationToken);
    }

    private async Task<IReadOnlyList<YardDistance>> MeasureAsync(
        IReadOnlyList<VendorYard> yards, AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken)
    {
        if (yards.Count == 0)
        {
            logger.LogWarning("No active yard found for vendor {VendorId}.", request.VendorId);
            return [];
        }

        // Drop -> yard is only charged for Oneway / Airport above the base algorithm; RoundTrip never needs it.
        var needsDrop = trip.Mode != TripModes.RoundTrip && trip.RateAlgorithm > NoReturnLegAlgorithm;

        using var gate = new SemaphoreSlim(MaxParallelLookups);

        // Yards sharing a location need one lookup per destination, not one each.
        var toPickup = yards
            .GroupBy(y => (y.Latitude, y.Longitude))
            .ToDictionary(g => g.Key, g => LookupAsync(g.Key.Latitude, g.Key.Longitude, request.PickupLatitude, request.PickupLongitude));

        var toDrop = needsDrop
            ? yards
                .GroupBy(y => (y.Latitude, y.Longitude))
                .ToDictionary(g => g.Key, g => LookupAsync(request.DropLatitude, request.DropLongitude, g.Key.Latitude, g.Key.Longitude))
            : new Dictionary<(decimal?, decimal?), Task<decimal?>>();

        await Task.WhenAll(toPickup.Values.Concat(toDrop.Values));

        return yards
            .Select(y =>
            {
                var pickupKm = toPickup[(y.Latitude, y.Longitude)].Result;
                if (pickupKm is null)
                    logger.LogWarning("Yard {YardId} has no usable distance to the pickup (coordinates {Lat},{Lng}).", y.YardId, y.Latitude, y.Longitude);

                decimal? dropKm = null;
                if (needsDrop)
                {
                    dropKm = toDrop[(y.Latitude, y.Longitude)].Result;
                    if (dropKm is null)
                        logger.LogWarning("Yard {YardId} has no usable distance from the drop (coordinates {Lat},{Lng}).", y.YardId, y.Latitude, y.Longitude);
                }

                return new YardDistance(y.YardId, pickupKm, dropKm);
            })
            .ToList();

        async Task<decimal?> LookupAsync(decimal? fromLat, decimal? fromLng, decimal? toLat, decimal? toLng)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await routeDistanceService.CalculateKmBetweenAsync(fromLat, fromLng, toLat, toLng, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
