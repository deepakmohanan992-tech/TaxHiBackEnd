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
        AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default)
    {
        var yards = await searchRepository.GetVendorYardsAsync(request.VendorId, cancellationToken);
        return await MeasureAsync(yards, request, trip, cancellationToken, await NearDropAsync(yards, request, cancellationToken));
    }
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
        return yards.Count == 0
            ? null
            : await MeasureAsync(yards, request, new TripContext(TripModes.RoundTrip, 0), cancellationToken,
                await NearDropAsync(yards, request, cancellationToken));
    }
    private static bool HasDrop(AvailableCabListingRequestDto request) =>
        request.DropLatitude.HasValue && request.DropLongitude.HasValue;

    /// <summary>
    /// The yards within their vendor's MaxPickupDistanceKm (road distance) of the drop, for every trip type with drop
    /// coordinates (MultiCity: the last drop-off). Their cabs are listed as well as those near the pickup; a drop with no yard
    /// nearby adds none and removes none.
    /// </summary>
    private async Task<IReadOnlySet<int>> NearDropAsync(
        IReadOnlyList<VendorYard> yards, AvailableCabListingRequestDto request, CancellationToken cancellationToken)
    {
        if (!HasDrop(request))
            return new HashSet<int>();
        // A road is never shorter than the straight line, so only yards this close to the drop can be within the limit. That
        // saves a road lookup for every yard in another city; the lookups that remain run together.
        var candidates = yards
            .Where(y => y.MaxPickupDistanceKm is { } max && y.Latitude is { } lat && y.Longitude is { } lng
                && RouteDistanceService.Haversine((double)lat, (double)lng, (double)request.DropLatitude!.Value, (double)request.DropLongitude!.Value) <= max)
            .ToList();

        using var gate = new SemaphoreSlim(MaxParallelLookups);
        var lookups = candidates
            .GroupBy(y => (y.Latitude, y.Longitude))
            .ToDictionary(g => g.Key, async g =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    return await routeDistanceService.CalculateKmBetweenAsync(
                        g.Key.Latitude, g.Key.Longitude, request.DropLatitude, request.DropLongitude, cancellationToken);
                }
                finally
                {
                    gate.Release();
                }
            });
        await Task.WhenAll(lookups.Values);

        return candidates.Where(y => lookups[(y.Latitude, y.Longitude)].Result <= y.MaxPickupDistanceKm)
            .Select(y => y.YardId)
            .ToHashSet();
    }
    private async Task<IReadOnlyList<YardDistance>> MeasureAsync(
        IReadOnlyList<VendorYard> yards, AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken,
        IReadOnlySet<int>? nearDrop = null)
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

                return new YardDistance(y.YardId, pickupKm, dropKm, nearDrop?.Contains(y.YardId) == true);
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
