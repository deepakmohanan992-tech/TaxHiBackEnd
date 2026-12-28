using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Models.Maps;
using TaxHi.Infrastructure.Repositories;

namespace TaxHi.UnitTests;

public sealed class SameDayAvailabilityTests
{
    [Fact]
    public void Route_details_pickup_is_sent_with_the_booking()
    {
        var request = new SaveBookingPaymentRequest
        {
            TripType = "Oneway",
            RouteDetails = new BookingRouteDetailsDto { PickupPlaceId = " P1 ", PickupLatitude = 10.152, PickupLongitude = 76.392 }
        };

        Assert.Equal(("P1", 10.152m, 76.392m), BookingRepository.NewPickupLocation(request)!.Value);
    }

    [Fact]
    public void MultiCity_without_route_details_uses_the_first_leg()
    {
        var request = new SaveBookingPaymentRequest
        {
            TripType = "MultiCity",
            Legs = [new MultiCityLegDto { PickupPlaceId = "P1", PickupLatitude = 10.152m, PickupLongitude = 76.392m }]
        };

        Assert.Equal("P1", BookingRepository.NewPickupLocation(request)!.Value.PlaceId);
    }

    [Theory]
    [InlineData("14:00", 180, 1)]
    [InlineData("23:00", 180, 2)]   // 11 PM to 2 AM
    [InlineData("23:00", 60, 1)]    // arrives exactly at midnight
    [InlineData("23:00", 61, 2)]
    [InlineData("23:00", null, 1)]  // duration unknown
    public void Fare_days_follow_the_arrival_date(string pickup, int? minutes, int days) =>
        Assert.Equal(days, TripContext.CalendarDays(new DateOnly(2027, 3, 15).ToDateTime(TimeOnly.Parse(pickup)), minutes));

    [Theory]
    [InlineData(15, "14:00", 1)]  // same date, back at 17:00
    [InlineData(15, "23:00", 2)]  // same date, back at 02:00 the next day
    [InlineData(16, "14:00", 2)]  // two dates, back on the second
    [InlineData(16, "22:00", 3)]  // two dates, back on a third
    public void Round_trip_days_follow_the_return_arrival(int returnDay, string returnTime, int days)
    {
        var pickup = new DateTime(2027, 3, 15, 9, 0, 0);
        var arrival = TripContext.RoundTripArrival(pickup, new DateOnly(2027, 3, returnDay), TimeOnly.Parse(returnTime), 180);

        Assert.Equal(days, TripContext.DaysUntil(pickup, arrival));
    }

    [Fact]
    public void No_usable_location_sends_nothing()
    {
        Assert.Null(BookingRepository.NewPickupLocation(new SaveBookingPaymentRequest { TripType = "Oneway" }));
        Assert.Null(BookingRepository.NewPickupLocation(new SaveBookingPaymentRequest
        {
            TripType = "Oneway",
            RouteDetails = new BookingRouteDetailsDto()
        }));
    }
}
