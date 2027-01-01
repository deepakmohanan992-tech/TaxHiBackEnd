using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>The API side of nearby drop-off auto-selection. The window / radius / ordering rules are in SQL (NearbyDropSqlTests).</summary>
public class NearbyDropTests
{
    private static AvailableCabListingRequestDto Request() => new()
    {
        CurrentPage = 1, PageSize = 10, VendorId = 3, Mode = "Oneway", PickupTime = new TimeOnly(11, 0), FromDate = new DateOnly(2027, 1, 5),
        PickupLatitude = 2m, PickupLongitude = 0m, DropLatitude = 3m, DropLongitude = 0m
    };

    private static (AvailableCabListingService Service, FakeSearch Search) Create(params NearbyDrop[] drops)
    {
        var search = new FakeSearch { Drops = drops };
        var route = new FakeRoute();
        var yards = new YardDistanceService(search, route, NullLogger<YardDistanceService>.Instance);
        return (new AvailableCabListingService(search, route, yards, new TripContextService(search), new AllowAllStates()), search);
    }

    [Fact]
    public async Task Each_nearby_drop_is_measured_from_that_drop_to_the_pickup()
    {
        var (service, search) = Create(
            new NearbyDrop { VehicleDetailsId = 1, DropLatitude = 2.05m, DropLongitude = 0m },
            new NearbyDrop { VehicleDetailsId = 2 }); // matched by place id only: it ended at the pickup

        await service.GetAsync(Request());

        Assert.Equal([5m, 0m], search.Request!.NearbyDrops!.Select(d => d.DeadKm!.Value));
    }

    [Fact]
    public async Task With_no_nearby_drop_the_request_is_passed_on_unchanged()
    {
        var (service, search) = Create();
        var request = Request();

        await service.GetAsync(request);

        Assert.Same(request, search.Request);
    }

    [Fact]
    public void Drops_in_a_request_body_are_ignored()
    {
        var request = JsonSerializer.Deserialize<AvailableCabListingRequestDto>(
            """{"nearbyDrops":[{"vehicleDetailsId":1,"deadKm":0}]}""", JsonSerializerOptions.Web);

        Assert.Null(request!.NearbyDrops);
    }

    [Fact]
    public void A_vehicle_that_was_not_auto_selected_adds_nothing_to_the_response()
    {
        var json = JsonSerializer.Serialize(new AvailableCabListing { VehicleDetailsId = 1 });

        Assert.DoesNotContain("AutoSelected", json);
        Assert.DoesNotContain("ReferenceBookingId", json);
        Assert.DoesNotContain("PriorDropTime", json);
        Assert.DoesNotContain("EstimatedDeadKmSaved", json);
    }

    [Theory]
    [InlineData(true, true, true)]    // coming from a nearby drop: bookable although its yard is too far
    [InlineData(false, true, false)]  // no nearby drop: the yard limit applies
    [InlineData(true, false, false)]  // no pickup time given: the yard limit applies
    public async Task The_booking_accepts_the_far_yard_car_the_listing_offered(bool nearbyDrop, bool withTime, bool allowed)
    {
        var search = new FakeSearch { Drops = nearbyDrop ? [new NearbyDrop { VehicleDetailsId = 1 }] : [] };
        var service = new PickupLimitService(new FakeLimit(), new FakeRoute(), search);

        var result = await service.ValidateAsync(1, 2m, 0m, pickupDateTime: withTime ? new DateTime(2027, 1, 5, 11, 0, 0) : null);

        Assert.Equal(allowed ? null : "PICKUP_DISTANCE_EXCEEDED", result?.Code);
    }

    [Fact]
    public async Task Every_page_of_a_full_listing_carries_the_drops()
    {
        var (service, search) = Create(new NearbyDrop { VehicleDetailsId = 1 });

        await service.GetAllAsync(Request(), maxPages: 5);

        Assert.Single(search.Request!.NearbyDrops!);
    }

    [Fact]
    public void An_unmeasured_distance_is_left_out_of_the_xml_never_written_as_zero()
    {
        var xml = SearchRepository.BuildNearbyDropsXml(
            [new NearbyDrop { VehicleDetailsId = 7, TripId = 9, PriorDropTime = new DateTime(2027, 1, 5, 10, 0, 0) }]);

        Assert.Equal("<Drops><Drop Id=\"7\" PriorDropTime=\"2027-01-05T10:00:00\" TripId=\"9\" /></Drops>", xml);
    }

    private sealed class FakeSearch : ISearchRepository
    {
        public IReadOnlyList<NearbyDrop> Drops = [];
        public AvailableCabListingRequestDto? Request;

        public Task<IReadOnlyList<NearbyDrop>> GetNearbyDropsAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Drops);

        public Task<PagedResult<AvailableCabListing>> GetAvailableCabListingAsync(AvailableCabListingRequestDto request, decimal km, TripContext? trip, IReadOnlyList<YardDistance>? yardDistances, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new PagedResult<AvailableCabListing> { TotalPages = 1 });
        }

        public Task<IReadOnlyList<VendorYard>> GetVendorYardsAsync(int? vendorId, CancellationToken cancellationToken = default, bool onlyYardsWithVehicles = false) =>
            Task.FromResult<IReadOnlyList<VendorYard>>([new VendorYard { YardId = 1, VendorId = 3, Latitude = 1m, Longitude = 0m }]);

        public Task<decimal?> GetReturnTripRatePercAsync(int vendorId, CancellationToken cancellationToken = default) => Task.FromResult<decimal?>(100m);

        public Task<PagedResult<SelectedItems>> GetOutstationLocationsBySearchAsync(LocationSearchRequestDto request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PagedResult<AirportTerminalItem>> GetAirportTerminalsAsync(int vendorId, PaginationRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeLimit : IPickupLimitRepository
    {
        // Yard at latitude 1; FakeRoute makes the pickup at latitude 2 100 km away.
        public Task<VehiclePickupLimit?> GetVehiclePickupLimitAsync(int vehicleDetailsId, CancellationToken cancellationToken = default) =>
            Task.FromResult<VehiclePickupLimit?>(new VehiclePickupLimit { MaxPickupDistanceKm = 40, Latitude = 1m, Longitude = 0m });
    }

    private sealed class FakeRoute : IRouteDistanceService
    {
        public Task<decimal> CalculateKmAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
            Task.FromResult(100m);

        public Task<decimal?> CalculateKmBetweenAsync(decimal? fromLatitude, decimal? fromLongitude, decimal? toLatitude, decimal? toLongitude, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(Math.Abs(fromLatitude!.Value - toLatitude!.Value) * 100);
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
