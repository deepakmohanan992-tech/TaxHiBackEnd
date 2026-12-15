using TaxHi.Application.Models;

namespace TaxHi.UnitTests;

public class LocalJourneyKmTests
{
    private static List<AvailableCabListing> Rows() => [new() { VehicleName = "Sedan" }, new() { VehicleName = "SUV" }];

    [Theory]
    [InlineData("Local")]
    [InlineData("local")]
    public void Local_rows_carry_the_distance_in_both_fields(string mode)
    {
        var rows = Rows();
        AvailableCabListing.ApplyLocalJourneyKm(rows, mode, 12.5m);
        Assert.All(rows, r =>
        {
            Assert.Equal(12.5m, r.CustomerJourneyKm);
            Assert.Equal(12.5m, r.TotalCalculatedKm);
        });
    }

    [Fact]
    public void Local_fields_are_present_in_the_json_even_for_a_zero_distance()
    {
        var rows = Rows();
        AvailableCabListing.ApplyLocalJourneyKm(rows, "Local", 0m);
        var json = System.Text.Json.JsonSerializer.Serialize(rows[0]);
        Assert.Contains("\"CustomerJourneyKm\":0", json);
        Assert.Contains("\"TotalCalculatedKm\":0", json);
    }

    [Theory]
    [InlineData("Oneway")]
    [InlineData("RoundTrip")]
    [InlineData("Airport")]
    [InlineData("MultiCity")]
    [InlineData(null)]
    public void Other_modes_are_left_untouched(string? mode)
    {
        var rows = Rows();
        AvailableCabListing.ApplyLocalJourneyKm(rows, mode, 12.5m);
        Assert.All(rows, r =>
        {
            Assert.Null(r.CustomerJourneyKm);
            Assert.Null(r.TotalCalculatedKm);
        });
    }

    [Fact]
    public void A_negative_distance_is_not_reported()
    {
        var rows = Rows();
        AvailableCabListing.ApplyLocalJourneyKm(rows, "Local", -1m);
        Assert.All(rows, r => Assert.Null(r.CustomerJourneyKm));
    }

    [Fact]
    public void Values_the_procedure_already_returned_are_kept()
    {
        var rows = new List<AvailableCabListing> { new() { CustomerJourneyKm = 7m, TotalCalculatedKm = 9m } };
        AvailableCabListing.ApplyLocalJourneyKm(rows, "Local", 12.5m);
        Assert.Equal(7m, rows[0].CustomerJourneyKm);
        Assert.Equal(9m, rows[0].TotalCalculatedKm);
    }
}
