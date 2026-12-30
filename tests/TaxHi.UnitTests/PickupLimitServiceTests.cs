using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class PickupLimitServiceTests
{
    private static Task<(string Message, string Code)?> Validate(VehiclePickupLimit? limit, decimal? km, decimal? latitude = 9.99m) =>
        new PickupLimitService(new FakeRepo(limit), new FakeRoute(km)).ValidateAsync(1, latitude, latitude is null ? null : 76.3m);

    private static VehiclePickupLimit Limit(int km) => new() { MaxPickupDistanceKm = km, Latitude = 9.9m, Longitude = 76.2m };

    [Fact]
    public async Task No_restriction_allows_any_pickup_even_without_coordinates() => Assert.Null(await Validate(null, null, latitude: null));

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public async Task Within_the_limit_is_allowed(int km) => Assert.Null(await Validate(Limit(30), km));

    [Theory]
    [InlineData(30.01)]
    [InlineData(40)]
    public async Task Beyond_the_limit_is_rejected(double km) => Assert.Equal("PICKUP_DISTANCE_EXCEEDED", (await Validate(Limit(30), (decimal)km))!.Value.Code);

    [Theory]
    [InlineData(10.0, true)]   // drop next to the yard
    [InlineData(12.0, false)]  // drop far from the yard too
    public async Task Pickup_too_far_is_allowed_only_when_the_yard_is_near_the_drop(double dropLatitude, bool allowed)
    {
        var service = new PickupLimitService(new FakeRepo(Limit(30)), new FakeRoute(null) { ByLatitude = true });

        var result = await service.ValidateAsync(1, 13m, 80m, default, (decimal)dropLatitude, 76.3m);

        Assert.Equal(allowed, result is null);
    }

    [Fact]
    public async Task Unknown_distance_is_rejected() => Assert.Equal("PICKUP_DISTANCE_EXCEEDED", (await Validate(Limit(30), null))!.Value.Code);

    [Fact]
    public async Task Restricted_vehicle_needs_pickup_coordinates() =>
        Assert.Equal("PICKUP_LOCATION_REQUIRED", (await Validate(Limit(30), 5, latitude: null))!.Value.Code);

    [Fact]
    public void Booking_pickup_is_leg_one_then_route_details_then_the_request()
    {
        var route = new BookingRouteDetailsDto { PickupLatitude = 10, PickupLongitude = 76 };
        var multiCity = new SaveBookingPaymentRequest
        {
            TripType = "MultiCity", RouteDetails = route,
            Legs = [new MultiCityLegDto { PickupLatitude = 11m, PickupLongitude = 77m }]
        };

        Assert.Equal((11m, 77m), BookingService.BookingPickup(multiCity));
        Assert.Equal((10m, 76m), BookingService.BookingPickup(new SaveBookingPaymentRequest { TripType = "Oneway", RouteDetails = route, PickupLatitude = 9m, PickupLongitude = 75m }));
        Assert.Equal((9m, 75m), BookingService.BookingPickup(new SaveBookingPaymentRequest { TripType = "Oneway", PickupLatitude = 9m, PickupLongitude = 75m }));
    }

    private sealed class FakeRepo(VehiclePickupLimit? limit) : IPickupLimitRepository
    {
        public Task<VehiclePickupLimit?> GetVehiclePickupLimitAsync(int vehicleDetailsId, CancellationToken cancellationToken = default) => Task.FromResult(limit);
    }

    private sealed class FakeRoute(decimal? km) : IRouteDistanceService
    {
        /// <summary>Distance from the latitude difference (about 111 km a degree) instead of the fixed value.</summary>
        public bool ByLatitude;

        public Task<decimal> CalculateKmAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<decimal?> CalculateKmBetweenAsync(decimal? fromLatitude, decimal? fromLongitude, decimal? toLatitude, decimal? toLongitude, CancellationToken cancellationToken = default) =>
            Task.FromResult(ByLatitude ? Math.Abs(fromLatitude!.Value - toLatitude!.Value) * 111m : km);
    }
}
