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

    private const double CokLatitude = 10.15, NoYardLatitude = 11.90;

    /// <summary>A Chennai airport yard (9) and a Kochi yard (1) of vendor 26.</summary>
    private static VendorYard[] ChennaiAndKochi(int? maxKm) =>
    [
        new() { YardId = 9, VendorId = 26, Latitude = 12.99m, Longitude = 80.17m, MaxPickupDistanceKm = maxKm },
        new() { YardId = 1, VendorId = 26, Latitude = 9.97m, Longitude = 76.32m, MaxPickupDistanceKm = maxKm }
    ];

    /// <summary>A search from Chennai airport.</summary>
    private static Task<IReadOnlyList<YardDistance>> Search(
        double dropLatitude, VendorYard[] yards, string mode = TripModes.Oneway, bool multiCity = false)
    {
        var request = new AvailableCabListingRequestDto
        {
            Mode = mode, PickupLatitude = 12.99m, PickupLongitude = 80.17m,
            DropLatitude = (decimal)dropLatitude, DropLongitude = 76.39m, IsMultiCity = multiCity
        };
        return Service(new FakeRoute { ByLatitude = true }, yards).GetYardDistancesAsync(request, new TripContext(mode, 100));
    }

    [Fact]
    public async Task A_yard_near_the_drop_is_marked_so_its_cabs_list_from_a_far_pickup()
    {
        var request = new AvailableCabListingRequestDto
        {
            Mode = "Oneway", PickupLatitude = 9.93m, PickupLongitude = 76.27m, DropLatitude = 12.99m, DropLongitude = 80.17m
        };

        var result = await Service(new FakeRoute { ByLatitude = true }, ChennaiAndKochi(40))
            .GetYardDistancesAsync(request, new TripContext(TripModes.Oneway, 100));

        var chennai = result.Single(y => y.YardId == 9);
        Assert.True(chennai.NearDrop);
        Assert.True(chennai.ToPickupKm > 40);
        Assert.False(result.Single(y => y.YardId == 1).NearDrop);
    }

    [Theory]
    [InlineData(TripModes.Oneway, false)]
    [InlineData(TripModes.RoundTrip, false)]
    [InlineData(TripModes.Airport, false)]
    [InlineData(TripModes.Oneway, true)] // MultiCity
    public async Task A_drop_with_no_yard_nearby_removes_nothing(string mode, bool multiCity)
    {
        var result = await Search(NoYardLatitude, ChennaiAndKochi(40), mode, multiCity);

        Assert.Equal([9, 1], result.Select(y => y.YardId));
        Assert.Equal(0m, result[0].ToPickupKm);
        Assert.DoesNotContain(result, y => y.NearDrop);
    }

    [Fact]
    public async Task The_drop_marks_nothing_without_a_maximum_distance() =>
        Assert.DoesNotContain(await Search(CokLatitude, ChennaiAndKochi(null)), y => y.NearDrop);

    [Theory]
    [InlineData("Local", CokLatitude, 1)]
    [InlineData("Local", NoYardLatitude, 0)]
    [InlineData(null, CokLatitude, 1)]
    [InlineData("Local", null, 0)] // no drop: pickup only
    public async Task Listing_without_a_priced_trip_mode_marks_the_yard_near_a_drop(string? mode, double? drop, int marked)
    {
        var dropLatitude = (decimal?)drop;
        var request = new AvailableCabListingRequestDto
        {
            Mode = mode, PickupLatitude = 12.99m, PickupLongitude = 80.17m,
            DropLatitude = dropLatitude, DropLongitude = dropLatitude is null ? null : 76.39m
        };

        var result = await Service(new FakeRoute { ByLatitude = true }, ChennaiAndKochi(40)).GetPickupLimitDistancesAsync(request);

        Assert.Equal(2, result!.Count);
        Assert.Equal(marked, result.Count(y => y.NearDrop));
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

        /// <summary>Distance from the latitude difference (about 111 km a degree) instead of a fixed 12 km.</summary>
        public bool ByLatitude;

        public Task<decimal> CalculateKmAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<decimal?> CalculateKmBetweenAsync(decimal? fromLatitude, decimal? fromLongitude, decimal? toLatitude, decimal? toLongitude, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<decimal?>(ByLatitude ? Math.Abs(fromLatitude!.Value - toLatitude!.Value) * 111m : 12m);
        }
    }
}
