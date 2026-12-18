using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>
/// MultiCity is billed as the full yard-to-yard loop: Yard -> Leg 1 pickup -> Leg 1 drop-off -> Leg 2 drop-off -> ... -> Yard.
/// Points lie on a line (latitude only); every road distance is 100 km per degree.
/// </summary>
public class MultiCityLoopPricingTests
{
    private const decimal YardLat = 1m, P1 = 2m, D1 = 3m, D2 = 4m, D3 = 6m, Elsewhere = 9m;

    private static MultiCityLegDto Leg(string from, decimal fromLat, string to, decimal toLat, string date, string? time = null) => new()
    {
        PickupCity = from, PickupPlaceId = $"place-{from}", PickupLatitude = fromLat, PickupLongitude = 0m,
        DropoffCity = to, DropPlaceId = $"place-{to}", DropLatitude = toLat, DropLongitude = 0m,
        PickupDate = DateOnly.Parse(date), PickupTime = time is null ? null : TimeOnly.Parse(time)
    };

    private static (AvailableCabListingService Service, FakeSearch Search, FakeRoute Route) Create()
    {
        var search = new FakeSearch();
        var route = new FakeRoute();
        var yards = new YardDistanceService(search, route, NullLogger<YardDistanceService>.Instance);
        return (new AvailableCabListingService(search, route, yards, new TripContextService(search), new AllowAllStates()), search, route);
    }

    private static AvailableCabListingRequestDto Request(params MultiCityLegDto[] legs) => new()
    {
        CurrentPage = 1, PageSize = 10, VendorId = 3, Mode = "MultiCity", Legs = [.. legs]
    };

    [Fact]
    public async Task Two_legs_are_priced_yard_to_yard_with_the_full_return()
    {
        var (service, search, _) = Create();

        var outcome = await service.GetAsync(Request(
            Leg("A", P1, "B", D1, "2026-12-20", "09:00"),
            Leg("B", D1, "C", D2, "2026-12-21")));

        Assert.True(outcome.Succeeded);
        // Journey P1 -> D1 -> D2 = 100 + 100; yard -> P1 = 100; D2 -> yard = 300.
        Assert.Equal(200m, search.Km);
        Assert.Equal(new TripContext(TripModes.Oneway, MultiCityRules.FullReturnRateAlgorithm), search.Trip);
        Assert.Equal(new YardDistance(1, 100m, 300m), Assert.Single(search.YardDistances!));
        // The procedure's Oneway / algorithm 200 total: yard->pickup + km + 1.0 x drop->yard = the whole loop.
        Assert.Equal(600m, search.YardDistances![0].ToPickupKm + search.Km + search.YardDistances[0].ToDropKm);

        // Sent as one Oneway journey from Leg 1 pickup to the last drop-off, without package selection.
        Assert.Equal(TripModes.Oneway, search.Request!.Mode);
        Assert.Equal(P1, search.Request.PickupLatitude);
        Assert.Equal(D2, search.Request.DropLatitude);
        Assert.True(search.Request.SkipPackageRate);
        // MultiCity flag: the procedure bills the full loop with no rate algorithm, from each vehicle's own yard.
        Assert.True(search.Request.IsMultiCity);

        var row = Assert.Single(outcome.Result!.Items);
        Assert.Equal(TripModes.MultiCity, row.TripMode);
        Assert.Equal(300m, row.YardReturnKm);
        Assert.Equal([100m, 100m], row.Legs!.Select(l => l.DistanceKm!.Value));
    }

    [Fact]
    public async Task Every_drop_off_of_n_legs_is_included_before_returning_to_the_yard()
    {
        var (service, search, _) = Create();

        await service.GetAsync(Request(
            Leg("A", P1, "B", D1, "2026-12-20", "09:00"),
            Leg("B", D1, "C", D2, "2026-12-21"),
            Leg("C", D2, "D", D3, "2026-12-22")));

        // P1 -> D1 -> D2 -> D3 = 100 + 100 + 200; D3 -> yard = 500.
        Assert.Equal(400m, search.Km);
        Assert.Equal(new YardDistance(1, 100m, 500m), Assert.Single(search.YardDistances!));
        Assert.Equal(D3, search.Request!.DropLatitude);
    }

    [Fact]
    public async Task A_later_leg_always_starts_at_the_previous_drop_off_whatever_pickup_was_sent()
    {
        var (service, search, route) = Create();

        var outcome = await service.GetAsync(Request(
            Leg("A", P1, "B", D1, "2026-12-20", "09:00"),
            Leg("Elsewhere", Elsewhere, "C", D2, "2026-12-21")));

        Assert.Equal(200m, search.Km);
        Assert.DoesNotContain(route.Lookups, l => l.From == Elsewhere || l.To == Elsewhere);
        Assert.Equal("B", outcome.Result!.Items[0].Legs![1].PickupCity);
    }

    [Fact]
    public async Task Vendor_return_percentage_is_never_used_for_multicity()
    {
        var (service, search, _) = Create();
        search.ReturnTripRatePerc = 100m; // the vendor's Oneway algorithm: no return leg

        await service.GetAsync(Request(Leg("A", P1, "B", D1, "2026-12-20", "09:00")));

        Assert.Equal(MultiCityRules.FullReturnRateAlgorithm, search.Trip!.RateAlgorithm);
        Assert.Equal(0, search.ReturnTripRateCalls);
        Assert.Equal(200m, search.YardDistances![0].ToDropKm); // D1 -> yard is measured and billed
    }

    [Fact]
    public async Task Oneway_still_uses_the_vendor_algorithm_and_no_legs()
    {
        var (service, search, _) = Create();
        search.ReturnTripRatePerc = 150m;

        var outcome = await service.GetAsync(new AvailableCabListingRequestDto
        {
            CurrentPage = 1, PageSize = 10, VendorId = 3, Mode = "Oneway",
            PickupLatitude = P1, PickupLongitude = 0m, DropLatitude = D1, DropLongitude = 0m
        });

        Assert.Equal(150, search.Trip!.RateAlgorithm);
        Assert.False(search.Request!.SkipPackageRate);
        Assert.False(search.Request.IsMultiCity);
        var row = Assert.Single(outcome.Result!.Items);
        Assert.Null(row.Legs);
        Assert.Null(row.YardReturnKm);
        Assert.NotEqual(TripModes.MultiCity, row.TripMode);
    }

    [Fact]
    public void Chain_takes_every_later_pickup_from_the_previous_drop_off_and_keeps_leg_one()
    {
        var legs = MultiCityRules.Chain([
            Leg("A", P1, "B", D1, "2026-12-20", "09:00"),
            Leg("X", Elsewhere, "C", D2, "2026-12-21", "10:00")]);

        Assert.Equal("A", legs[0].PickupCity);
        Assert.Equal(TimeOnly.Parse("09:00"), legs[0].PickupTime);
        Assert.Equal(("B", "place-B", D1), (legs[1].PickupCity, legs[1].PickupPlaceId, legs[1].PickupLatitude));
        Assert.Equal(("C", D2), (legs[1].DropoffCity, legs[1].DropLatitude));
        Assert.Null(legs[1].PickupTime);
        Assert.Equal(DateOnly.Parse("2026-12-21"), legs[1].PickupDate);
    }

    [Fact]
    public void Chained_legs_reject_a_drop_off_equal_to_the_previous_one()
    {
        var legs = MultiCityRules.Chain([Leg("A", P1, "B", D1, "2026-12-20", "09:00"), Leg("X", Elsewhere, "B", D1, "2026-12-21")]);
        Assert.Equal("MULTICITY_LEG_SAME_LOCATION", MultiCityRules.Validate(legs, requireCoordinates: true)!.Value.Code);
    }

    [Fact]
    public void Stored_legs_are_grouped_per_booking_in_leg_order()
    {
        var map = BookingLegRepository.Map(
            [new BookingLegRepository.SummaryRow { BookingId = 7, LegCount = 2, TotalCalculatedKm = 600m, YardId = 1, YardReturnKm = 300m }],
            [
                new BookingLegRepository.LegRow { BookingId = 7, LegNumber = 2, PickupCity = "B", DropCity = "C", PickupDate = new DateTime(2026, 12, 21) },
                new BookingLegRepository.LegRow { BookingId = 7, LegNumber = 1, PickupCity = "A", DropCity = "B", PickupDate = new DateTime(2026, 12, 20), PickupTime = new TimeSpan(9, 0, 0) }
            ]);

        var booking = Assert.Single(map).Value;
        Assert.Equal(600m, booking.TotalCalculatedKm);
        Assert.Equal(["A", "B"], booking.Legs.Select(l => l.PickupCity));
        Assert.Equal("C", booking.Legs[1].DropoffCity);
        Assert.Equal(TimeOnly.Parse("09:00"), booking.Legs[0].PickupTime);
    }

    [Fact]
    public void Leg_distances_are_written_to_the_stored_xml()
    {
        var xml = BookingLegRepository.BuildLegsXml([MultiCityRules.WithDistance(Leg("A", P1, "B", D1, "2026-12-20", "09:00"), 123.45m)]);
        Assert.Contains("<DistanceKm>123.45</DistanceKm>", xml);
    }

    private sealed class FakeSearch : ISearchRepository
    {
        public decimal Km;
        public TripContext? Trip;
        public IReadOnlyList<YardDistance>? YardDistances;
        public AvailableCabListingRequestDto? Request;
        public decimal? ReturnTripRatePerc;
        public int ReturnTripRateCalls;

        public Task<PagedResult<AvailableCabListing>> GetAvailableCabListingAsync(AvailableCabListingRequestDto request, decimal km, TripContext? trip, IReadOnlyList<YardDistance>? yardDistances, CancellationToken cancellationToken = default)
        {
            (Request, Km, Trip, YardDistances) = (request, km, trip, yardDistances);
            return Task.FromResult(new PagedResult<AvailableCabListing>
            {
                Items = [new AvailableCabListing { VehicleDetailsId = 11, YardId = 1, TripMode = trip?.Mode }],
                CurrentPage = 1, PageSize = 10, TotalItems = 1, TotalPages = 1
            });
        }

        public Task<IReadOnlyList<VendorYard>> GetVendorYardsAsync(int? vendorId, CancellationToken cancellationToken = default, bool onlyYardsWithVehicles = false) =>
            Task.FromResult<IReadOnlyList<VendorYard>>([new VendorYard { YardId = 1, VendorId = 3, Latitude = YardLat, Longitude = 0m }]);

        public Task<decimal?> GetReturnTripRatePercAsync(int vendorId, CancellationToken cancellationToken = default)
        {
            ReturnTripRateCalls++;
            return Task.FromResult(ReturnTripRatePerc);
        }

        public Task<PagedResult<SelectedItems>> GetOutstationLocationsBySearchAsync(LocationSearchRequestDto request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PagedResult<AirportTerminalItem>> GetAirportTerminalsAsync(int vendorId, PaginationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeRoute : IRouteDistanceService
    {
        public List<(decimal? From, decimal? To)> Lookups = [];

        public Task<decimal> CalculateKmAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Math.Abs(request.DropLatitude!.Value - request.PickupLatitude!.Value) * 100m);

        public Task<decimal?> CalculateKmBetweenAsync(decimal? fromLatitude, decimal? fromLongitude, decimal? toLatitude, decimal? toLongitude, CancellationToken cancellationToken = default)
        {
            lock (Lookups) Lookups.Add((fromLatitude, toLatitude));
            return Task.FromResult<decimal?>(fromLatitude is null || toLatitude is null ? null : Math.Abs(toLatitude.Value - fromLatitude.Value) * 100m);
        }
    }

    private sealed class AllowAllStates : IBookingEngineStateService
    {
        public Task<(string Message, string Code)?> ValidateLocationsAsync(int? vendorId, IReadOnlyList<LocationToValidate> locations, CancellationToken cancellationToken = default) =>
            Task.FromResult<(string Message, string Code)?>(null);

        public Task<CommonResponse<IReadOnlyList<BookingEngineState>>> GetStatesAsync(int? vendorId, bool activeOnly, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<BookingEngineState>> GetActiveStatesAsync(int? vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string?> ResolveStateAsync(int? vendorId, string? placeId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlaceSuggestionDto>> FilterSuggestionsAsync(int? vendorId, IReadOnlyList<PlaceSuggestionDto> suggestions, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
