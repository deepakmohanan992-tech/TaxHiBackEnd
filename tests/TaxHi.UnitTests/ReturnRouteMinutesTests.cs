using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>Which route is asked for per trip type, and that Google is only used when the client has no duration.</summary>
public class ReturnRouteMinutesTests
{
    private sealed class FakeMaps(int minutes, bool fail = false) : IGoogleMapsService
    {
        public List<(double, double, double, double)> Calls { get; } = [];
        public Task<CommonResponse<int>> GetRouteDurationMinutesAsync(double a, double b, double c, double d, CancellationToken ct = default)
        {
            Calls.Add((a, b, c, d));
            if (fail) throw new HttpRequestException("down");
            return Task.FromResult(new CommonResponse<int> { Success = true, Data = minutes });
        }
        public Task<CommonResponse<IReadOnlyList<PlaceSuggestionDto>>> AutocompleteAsync(PlaceAutocompleteRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<PlaceDetailsDto>> GetPlaceDetailsAsync(string p, string? s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<decimal>> GetRoadDistanceKmAsync(double a, double b, double c, double d, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<RouteResultDto>> ComputeRouteAsync(ComputeRouteRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static BookingService Service(IGoogleMapsService? maps) => new(null!, null!, null!, null!, null!,
        Options.Create(new AuthenticationOptions()), null!, new ConfigurationBuilder().Build(), NullLogger<BookingService>.Instance, mapsService: maps);

    private static SaveBookingPaymentRequest Req(string type, int clientMinutes = 0) => new()
    {
        TripType = type,
        PickupDateTime = new DateTime(2026, 12, 23, 22, 15, 0),
        RouteDetails = new BookingRouteDetailsDto
        {
            PickupLatitude = 9.93, PickupLongitude = 76.26, DropLatitude = 10.15, DropLongitude = 76.39, GoogleDurationMinutes = clientMinutes
        }
    };

    [Theory] [InlineData("Oneway")] [InlineData("AirPort")] [InlineData("Local")]
    public async Task PickupToDrop_IsAskedForOnewayAirportAndLocal(string type)
    {
        var maps = new FakeMaps(95);
        var request = Req(type);
        Assert.Equal(95, await Service(maps).ResolveReturnRouteMinutesAsync(request, null, default));
        Assert.Equal((9.93, 76.26, 10.15, 76.39), Assert.Single(maps.Calls));
        Assert.Equal(95, request.RouteDetails!.GoogleDurationMinutes); // saved with the booking instead of 0
    }

    [Fact] public async Task RoundTrip_AsksForTheReturnLeg_DropToPickup()
    {
        var maps = new FakeMaps(95);
        Assert.Equal(95, await Service(maps).ResolveReturnRouteMinutesAsync(Req("RoundTrip"), null, default));
        Assert.Equal((10.15, 76.39, 9.93, 76.26), Assert.Single(maps.Calls));
    }

    [Fact] public async Task ClientDuration_IsUsed_WithoutCallingGoogle()
    {
        var maps = new FakeMaps(95);
        Assert.Equal(40, await Service(maps).ResolveReturnRouteMinutesAsync(Req("Oneway", 40), null, default));
        Assert.Empty(maps.Calls);
    }

    [Fact] public async Task LocalWithPackage_NeedsNoRoute()
    {
        var maps = new FakeMaps(95);
        Assert.Null(await Service(maps).ResolveReturnRouteMinutesAsync(Req("Local"), 8m, default));
        Assert.Empty(maps.Calls);
    }

    [Fact] public async Task MultiCity_AsksForTheLastLeg()
    {
        var maps = new FakeMaps(120);
        var request = new SaveBookingPaymentRequest
        {
            TripType = "MultiCity",
            PickupDateTime = new DateTime(2026, 12, 23, 22, 15, 0),
            Legs =
            [
                new MultiCityLegDto { PickupCity = "A", DropoffCity = "B", PickupLatitude = 1, PickupLongitude = 2, DropLatitude = 3, DropLongitude = 4 },
                new MultiCityLegDto { PickupCity = "x", DropoffCity = "C", DropLatitude = 5, DropLongitude = 6 }
            ]
        };
        Assert.Equal(120, await Service(maps).ResolveReturnRouteMinutesAsync(request, null, default));
        Assert.Equal((3d, 4d, 5d, 6d), Assert.Single(maps.Calls));
    }

    [Fact] public async Task GoogleFailure_ReturnsNull_AndNeverThrows() =>
        Assert.Null(await Service(new FakeMaps(0, fail: true)).ResolveReturnRouteMinutesAsync(Req("Oneway"), null, default));

    [Fact] public async Task NoMapsServiceOrNoRouteDetails_ReturnsNull()
    {
        Assert.Null(await Service(null).ResolveReturnRouteMinutesAsync(Req("Oneway"), null, default));
        var noRoute = new SaveBookingPaymentRequest { TripType = "Oneway", PickupDateTime = DateTime.Now };
        Assert.Null(await Service(new FakeMaps(10)).ResolveReturnRouteMinutesAsync(noRoute, null, default));
    }
}
