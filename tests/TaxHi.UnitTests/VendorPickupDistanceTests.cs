using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>Yard distances of a listing without a trip mode (Local), measured only for a vendor's maximum pickup distance.</summary>
public class VendorPickupDistanceTests
{
    private static readonly AvailableCabListingRequestDto Local = new()
    {
        Mode = "Local", LocalPackageId = 1, PickupLatitude = 9.99m, PickupLongitude = 76.30m
    };

    private static VendorYard Yard(int id, int vendorId, int? maxKm) =>
        new() { YardId = id, VendorId = vendorId, Latitude = 9m + id / 10m, Longitude = 76.2m, MaxPickupDistanceKm = maxKm };

    [Fact]
    public async Task No_restricted_vendor_measures_nothing()
    {
        var route = new FakeRoute();
        var result = await Service(route, Yard(1, 1, null), Yard(2, 2, null)).GetPickupLimitDistancesAsync(Local);

        Assert.Null(result);
        Assert.Equal(0, route.Calls);
    }

    [Fact]
    public async Task Only_yards_of_restricted_vendors_are_measured_to_the_pickup()
    {
        var route = new FakeRoute();
        var result = await Service(route, Yard(1, 1, null), Yard(2, 2, 30), Yard(3, 2, 30)).GetPickupLimitDistancesAsync(Local);

        Assert.Equal([new YardDistance(2, 12m), new YardDistance(3, 12m)], result!);
        Assert.Equal(2, route.Calls); // yard -> pickup only, never the drop
    }

    private static YardDistanceService Service(FakeRoute route, params VendorYard[] yards) =>
        new(new FakeRepo(yards), route, NullLogger<YardDistanceService>.Instance);

    private sealed class FakeRepo(VendorYard[] yards) : ISearchRepository
    {
        public Task<IReadOnlyList<VendorYard>> GetVendorYardsAsync(int? vendorId, CancellationToken cancellationToken = default, bool onlyYardsWithVehicles = false) =>
            Task.FromResult<IReadOnlyList<VendorYard>>(yards);
        public Task<decimal?> GetReturnTripRatePercAsync(int vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PagedResult<SelectedItems>> GetOutstationLocationsBySearchAsync(LocationSearchRequestDto request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PagedResult<AvailableCabListing>> GetAvailableCabListingAsync(AvailableCabListingRequestDto request, decimal km, TripContext? trip, IReadOnlyList<YardDistance>? yardDistances, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PagedResult<AirportTerminalItem>> GetAirportTerminalsAsync(int vendorId, PaginationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeRoute : IRouteDistanceService
    {
        public int Calls;

        public Task<decimal> CalculateKmAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<decimal?> CalculateKmBetweenAsync(decimal? fromLatitude, decimal? fromLongitude, decimal? toLatitude, decimal? toLongitude, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<decimal?>(12m);
        }
    }
}
