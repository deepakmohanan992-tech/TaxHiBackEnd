using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>What SaveBookingPaymentAsync hands to the repository (the booking / dispatch row values) for every trip type.</summary>
public class ReturnTimePersistenceTests
{
    private static readonly DateOnly Day1 = DateOnly.FromDateTime(DateTime.Today.AddDays(10));
    private static readonly DateTime Pickup = Day1.ToDateTime(new TimeOnly(19, 45));

    /// <summary>Route duration per leg, keyed by the drop latitude.</summary>
    private sealed class FakeMaps(Func<double, int> minutesByDropLatitude) : IGoogleMapsService
    {
        public Task<CommonResponse<int>> GetRouteDurationMinutesAsync(double a, double b, double c, double d, CancellationToken ct = default) =>
            Task.FromResult(new CommonResponse<int> { Success = true, Data = minutesByDropLatitude(c) });
        public Task<CommonResponse<IReadOnlyList<Application.Models.Maps.PlaceSuggestionDto>>> AutocompleteAsync(Application.Models.Maps.PlaceAutocompleteRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<Application.Models.Maps.PlaceDetailsDto>> GetPlaceDetailsAsync(string p, string? s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<decimal>> GetRoadDistanceKmAsync(double a, double b, double c, double d, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommonResponse<Application.Models.Maps.RouteResultDto>> ComputeRouteAsync(Application.Models.Maps.ComputeRouteRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Only the members the save flow calls are implemented.</summary>
    public class Stub<T> : DispatchProxy where T : class
    {
        public Func<string, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!.Name, args!);

        public static T Of(Func<string, object?[], object?> handler)
        {
            var proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    private static async Task<SaveBookingPaymentRequest> SaveAsync(SaveBookingPaymentRequest request, Func<double, int> minutes)
    {
        SaveBookingPaymentRequest? saved = null;
        var repository = Stub<IBookingRepository>.Of((_, args) =>
        {
            saved = (SaveBookingPaymentRequest)args[0]!;
            return Task.FromResult(new SaveBookingPaymentResponse { BookingId = 1 });
        });
        var invoices = Stub<IBookingInvoiceService>.Of((_, _) => Task.FromResult(new BookingInvoiceResult { BookingId = 1 }));
        var service = new BookingService(repository, invoices, Stub<IBookingRouteRepository>.Of((_, _) => Task.CompletedTask), null!, null!,
            Options.Create(new AuthenticationOptions()), null!, new ConfigurationBuilder().Build(), NullLogger<BookingService>.Instance,
            mapsService: new FakeMaps(minutes));

        var response = await service.SaveBookingPaymentAsync(request, 7);
        Assert.True(response.Success, response.Message);
        return saved!;
    }

    private static SaveBookingPaymentRequest Req(string type, DateOnly? drop = null, DateTime? ret = null,
        List<MultiCityLegDto>? legs = null, List<MultiCityBookingLegDto>? rows = null) => new()
    {
        ClientRequestId = Guid.NewGuid(), Name = "A", PhoneNumber = "9999999999", Email = "a@b.com", TripType = type,
        PickupDateTime = Pickup, DropDate = drop, ReturnDateTime = ret, PickupLocation = "P", DropLocation = "D",
        FromCityId = 1, ToCityId = 2, VendorId = 1, VehicleId = 1, VehicleDetailsId = 1, VehicleCategoryId = 1, VehicleBrandId = 1,
        VehicleName = "Car", PaymentOption = "FullPay", BaseFare = 100, TotalFare = 100, PayableNowAmount = 100,
        Legs = legs, MultiCityLegs = rows, TotalCalculatedKm = legs is null ? null : 300,
        RouteDetails = legs is null
            ? new() { PickupLatitude = 9, PickupLongitude = 76, DropLatitude = 10, DropLongitude = 77 }
            : null
    };

    private static List<MultiCityLegDto> Legs(params int[] dayOffsets) => dayOffsets.Select((offset, i) => new MultiCityLegDto
    {
        PickupCity = $"C{i}", DropoffCity = $"C{i + 1}", PickupDate = Day1.AddDays(offset), PickupTime = i == 0 ? new TimeOnly(19, 45) : null,
        PickupLatitude = i + 1, PickupLongitude = 76, DropLatitude = i + 2, DropLongitude = 76
    }).ToList();

    [Fact]
    public async Task MultiCity_LegTimesSentAsThePickupTime_AreWorkedOutFromTheRoute()
    {
        // The website sends every leg with EndingTime = StartingTime = the pickup time.
        var rows = Enumerable.Range(1, 3).Select(i => new MultiCityBookingLegDto
        {
            OrderNo = i, PickUpCity = $"C{i - 1}", DropCity = $"C{i}", JourneyDate = Day1, StartingTime = "19:45", EndingTime = "19:45"
        }).ToList();
        var request = Req("MultiCity", Day1, Pickup, Legs(0, 0, 0), rows);

        var saved = await SaveAsync(request, _ => 60);

        Assert.Equal(new[] { "19:45", "20:45", "21:45" }, saved.MultiCityLegs!.Select(l => l.StartingTime ?? "19:45"));
        Assert.Equal(new[] { "20:45", "21:45", "22:45" }, saved.MultiCityLegs!.Select(l => l.EndingTime));
        Assert.Equal(Day1.ToDateTime(new TimeOnly(22, 45)), saved.ReturnDateTime);
    }

    [Theory] [InlineData("Oneway")] [InlineData("AirPort")] [InlineData("Local")]
    public async Task SingleRowTripTypes_AreUnchanged(string type)
    {
        var saved = await SaveAsync(Req(type), _ => 74);
        Assert.Equal(Pickup.AddMinutes(74), saved.ReturnDateTime);
        Assert.Null(BookingRepository.RoundTripRouteMinutes(saved)); // @RouteDurationMinutes is not sent
        Assert.Null(saved.MultiCityLegs);
    }

    [Fact] public async Task RoundTrip_MultiDay_SendsTheDurationBehindTheReturnTime()
    {
        var saved = await SaveAsync(Req("RoundTrip", drop: Day1.AddDays(2)), _ => 74);
        Assert.Equal(Day1.AddDays(2).ToDateTime(new TimeOnly(20, 59)), saved.ReturnDateTime);
        Assert.Equal(74, BookingRepository.RoundTripRouteMinutes(saved));
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task RoundTrip_SameDay_ReturnLegLeavesAfterTheOutboundArrives(bool sendDropDate)
    {
        var saved = await SaveAsync(Req("RoundTrip", drop: sendDropDate ? Day1 : null), _ => 74);
        Assert.Equal(Pickup.AddMinutes(148), saved.ReturnDateTime);
        Assert.Equal(74, BookingRepository.RoundTripRouteMinutes(saved));
    }

    [Fact] public async Task RoundTrip_KeepsTheClientReturnTime_AndStillSendsTheDuration()
    {
        var sent = Day1.AddDays(1).ToDateTime(new TimeOnly(9, 0));
        var saved = await SaveAsync(Req("RoundTrip", drop: Day1.AddDays(1), ret: sent), _ => 74);
        Assert.Equal(sent, saved.ReturnDateTime);
        Assert.Equal(74, BookingRepository.RoundTripRouteMinutes(saved));
    }

    [Fact] public async Task RoundTrip_UnknownDuration_SendsNone()
    {
        var saved = await SaveAsync(Req("RoundTrip", drop: Day1.AddDays(1)), _ => 0);
        Assert.Equal(Day1.AddDays(1).ToDateTime(new TimeOnly(19, 45)), saved.ReturnDateTime);
        Assert.Null(BookingRepository.RoundTripRouteMinutes(saved));
    }

    // Leg n drops at latitude n + 1: leg 1 takes 60 minutes, leg 2 90, leg 3 120.
    private static int ByLeg(double dropLatitude) => (int)dropLatitude * 30;

    [Fact] public async Task MultiCity_MultiDay_EveryLegEndsAfterItsOwnDuration()
    {
        var saved = await SaveAsync(Req("MultiCity", legs: Legs(0, 1, 2)), ByLeg);
        Assert.Equal(["20:45", "21:15", "21:45"], saved.MultiCityLegs!.Select(l => l.EndingTime));
        Assert.Equal(["19:45", null, null], saved.MultiCityLegs!.Select(l => l.StartingTime));
        Assert.Equal(Day1.AddDays(2).ToDateTime(new TimeOnly(21, 45)), saved.ReturnDateTime);
    }

    [Fact] public async Task MultiCity_SameDay_LegsFollowEachOther_PastMidnight()
    {
        var saved = await SaveAsync(Req("MultiCity", legs: Legs(0, 0, 0)), ByLeg);
        Assert.Equal(["19:45", "20:45", "22:15"], saved.MultiCityLegs!.Select(l => l.StartingTime));
        Assert.Equal(["20:45", "22:15", "00:15"], saved.MultiCityLegs!.Select(l => l.EndingTime));
        Assert.Equal(Day1.AddDays(1).ToDateTime(new TimeOnly(0, 15)), saved.ReturnDateTime);
    }

    [Fact] public async Task MultiCity_KeepsClientLegTimes()
    {
        List<MultiCityBookingLegDto> rows =
        [
            new() { OrderNo = 1, PickUpCity = "C0", DropCity = "C1", JourneyDate = Day1, StartingTime = "19:45" },
            new() { OrderNo = 2, PickUpCity = "C1", DropCity = "C2", JourneyDate = Day1.AddDays(1), StartingTime = "08:00", EndingTime = "11:00" }
        ];
        var saved = await SaveAsync(Req("MultiCity", legs: Legs(0, 1), rows: rows), ByLeg);
        Assert.Equal("11:00", saved.MultiCityLegs![1].EndingTime);
        Assert.Equal(Day1.AddDays(1).ToDateTime(new TimeOnly(11, 0)), saved.ReturnDateTime);
    }

    [Fact] public async Task MultiCity_UnknownDuration_LeavesTheLegTimesToTheFallback()
    {
        var saved = await SaveAsync(Req("MultiCity", legs: Legs(0, 1)), _ => 0);
        Assert.All(saved.MultiCityLegs!, l => Assert.Null(l.EndingTime));
        Assert.Equal(Day1.AddDays(1).ToDateTime(new TimeOnly(19, 45)), saved.ReturnDateTime);
    }
}
