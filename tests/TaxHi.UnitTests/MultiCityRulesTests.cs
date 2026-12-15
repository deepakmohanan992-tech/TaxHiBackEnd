using TaxHi.Application.Models;
using TaxHi.Infrastructure.Repositories;

namespace TaxHi.UnitTests;

public class MultiCityRulesTests
{
    private static MultiCityLegDto Leg(string from, string to, string date, string? time = null) => new()
    {
        PickupCity = from,
        DropoffCity = to,
        PickupDate = DateOnly.Parse(date),
        PickupTime = time is null ? null : TimeOnly.Parse(time),
        PickupLatitude = 12.9m, PickupLongitude = 77.5m, DropLatitude = 13.0m, DropLongitude = 80.2m
    };

    [Fact]
    public void Normalize_AcceptsMultiCity_AndKeepsExistingModes()
    {
        Assert.Equal(TripModes.MultiCity, TripModes.Normalize("multicity"));
        Assert.Equal(TripModes.Oneway, TripModes.Normalize("Oneway"));
        Assert.Equal(TripModes.Local, TripModes.Normalize("LOCAL"));
        Assert.False(TripModes.UsesYardDistances(TripModes.MultiCity));
    }

    [Fact]
    public void Validate_AcceptsOrderedLegs()
    {
        var legs = new[] { Leg("Bangalore", "Chennai", "2026-12-20", "09:00"), Leg("Chennai", "Madurai", "2026-12-22") };
        Assert.Null(MultiCityRules.Validate(legs, requireCoordinates: true));
    }

    [Theory]
    [InlineData("MULTICITY_LEGS_REQUIRED")]
    public void Validate_RequiresAtLeastOneLeg(string code)
    {
        var result = MultiCityRules.Validate([], false);
        Assert.Equal(code, result!.Value.Code);
    }

    [Fact]
    public void Validate_RejectsEarlierLegDateAndMissingFirstTime()
    {
        Assert.Equal("MULTICITY_LEG_DATE_ORDER",
            MultiCityRules.Validate([Leg("A", "B", "2026-12-20", "09:00"), Leg("B", "C", "2026-12-19")], false)!.Value.Code);
        Assert.Equal("MULTICITY_LEG_TIME_REQUIRED",
            MultiCityRules.Validate([Leg("A", "B", "2026-12-20"), Leg("B", "C", "2026-12-21")], false)!.Value.Code);
    }

    [Fact]
    public void LegsXml_NumbersLegsAndKeepsPickupTimeOnLegOneOnly()
    {
        var xml = BookingLegRepository.BuildLegsXml([Leg("A", "B", "2026-12-20", "09:30"), Leg("B", "C", "2026-12-21", "10:00")]);
        Assert.Contains("<LegNumber>2</LegNumber>", xml);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(xml, "<PickupTime>"));
        Assert.Contains("<PickupTime>09:30:00</PickupTime>", xml);
    }
}

public class MultiCitySingleLegTests
{
    [Fact]
    public void Validate_AcceptsASingleLeg()
    {
        var leg = new MultiCityLegDto
        {
            PickupCity = "A", DropoffCity = "B", PickupDate = DateOnly.Parse("2026-12-20"), PickupTime = TimeOnly.Parse("09:00"),
            PickupLatitude = 1m, PickupLongitude = 2m, DropLatitude = 3m, DropLongitude = 4m
        };
        Assert.Null(MultiCityRules.Validate([leg], requireCoordinates: true));
    }
}
