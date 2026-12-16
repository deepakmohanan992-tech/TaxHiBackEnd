using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class MultiCityBookingLegsTests
{
    private static SaveBookingPaymentRequest Request(string tripType = "MultiCity") => new()
    {
        TripType = tripType,
        PickupDateTime = new DateTime(2026, 12, 16, 21, 45, 0),
        Legs =
        [
            new MultiCityLegDto { PickupCity = "Kochi", DropoffCity = "Koothattukulam", PickupDate = new DateOnly(2026, 12, 16), PickupTime = new TimeOnly(21, 45) },
            new MultiCityLegDto { PickupCity = "x", DropoffCity = "Muvattupuzha", PickupDate = new DateOnly(2026, 12, 18) }
        ]
    };

    [Fact]
    public void Normalize_BuildsOrderedLegs_AndSpansToLastLeg()
    {
        var r = Request();
        BookingService.NormalizeMultiCity(r);

        Assert.Equal(2, r.MultiCityLegs!.Count);
        Assert.Equal([1, 2], r.MultiCityLegs.Select(l => l.OrderNo!.Value));
        Assert.Equal("Koothattukulam", r.MultiCityLegs[1].PickUpCity); // chained: Leg 2 starts at Leg 1's drop-off
        Assert.Equal("21:45", r.MultiCityLegs[0].StartingTime);
        Assert.Equal(new DateOnly(2026, 12, 18), r.DropDate);
        Assert.Equal(new DateOnly(2026, 12, 18), DateOnly.FromDateTime(r.ReturnDateTime!.Value));
        Assert.Null(BookingService.ValidateMultiCityBookingLegs(r));
    }

    [Fact]
    public void Normalize_LeavesOtherTripTypesUntouched()
    {
        var r = Request("Oneway");
        BookingService.NormalizeMultiCity(r);
        Assert.Null(r.MultiCityLegs);
        Assert.Null(r.DropDate);
        Assert.Null(r.ReturnDateTime);
    }

    [Fact]
    public void Validate_RejectsMissingCityAndBadIdsAndTimes()
    {
        var r = Request();
        r.MultiCityLegs = [new() { PickUpCity = "A", DropCity = "", JourneyDate = new DateOnly(2026, 12, 16) }];
        Assert.Equal("MULTICITY_LEG_LOCATION_REQUIRED", BookingService.ValidateMultiCityBookingLegs(r)!.Value.Code);

        r.MultiCityLegs = [new() { PickUpCity = "A", DropCity = "B", PickUpCityId = 0, JourneyDate = new DateOnly(2026, 12, 16) }];
        Assert.Equal("MULTICITY_LEG_INVALID_CITY", BookingService.ValidateMultiCityBookingLegs(r)!.Value.Code);

        r.MultiCityLegs = [new() { PickUpCity = "A", DropCity = "B", JourneyDate = new DateOnly(2026, 12, 16), StartingTime = "9:45 PM" }];
        Assert.Equal("MULTICITY_LEG_INVALID_TIME", BookingService.ValidateMultiCityBookingLegs(r)!.Value.Code);

        r.MultiCityLegs = null;
        Assert.Equal("MULTICITY_LEGS_REQUIRED", BookingService.ValidateMultiCityBookingLegs(r)!.Value.Code);
    }
}
