using System.Text.RegularExpressions;

namespace TaxHi.UnitTests;

/// <summary>
/// MultiCity is billed per inclusive calendar day: MinKmRate x days + (total km - MinKm x days) x ExtraKmRate.
/// QA case: 01/04/2027 - 01/06/2027 = 3 days, MinKm 60, MinKmRate 8300, ExtraKmRate 35, 426.2 km
///   => 3 x 8300 + (426.2 - 180) x 35 = 24900 + 8617 = 33517 (the old one-day formula gave 8300 + 366.2 x 35 = 21117).
/// </summary>
public class MultiCityDayBillingTests
{
    // Mirrors the fare of USP_GetAvailableCabListing for @IsMultiCity = 1 (and RoundTrip).
    private static decimal Fare(int days, decimal minKm, decimal minKmRate, decimal extraKmRate, decimal totalKm) =>
        minKmRate * days + Math.Max(0m, totalKm - minKm * days) * extraKmRate;

    [Fact]
    public void Qa_three_day_multicity_trip_bills_the_minimum_per_day_plus_extra_km()
    {
        var fare = Fare(days: 3, minKm: 60, minKmRate: 8300, extraKmRate: 35, totalKm: 426.2m);
        Assert.Equal(33517m, Math.Round(fare, 2));
    }

    [Fact]
    public void Day_count_is_inclusive_of_both_dates()
    {
        Assert.Equal(3, DateOnly.Parse("2027-04-03").DayNumber - DateOnly.Parse("2027-04-01").DayNumber + 1);
    }

    [Fact]
    public void Stored_procedure_bills_multicity_per_day_in_both_script_copies()
    {
        foreach (var file in new[] { "USP_GetAvailableCabListing.sql", "USP_GetAvailableCabListing_Live_WithIsMultiCity.sql" })
        {
            var sql = File.ReadAllText(FindDatabaseFile(file));
            Assert.Matches(new Regex(@"AND \(@Mode = 'RoundTrip' OR @IsMultiCity = 1\)\s+THEN @Days"), sql);
            Assert.Matches(new Regex(@"WHEN @IsMultiCity = 1\s+THEN\s+\(Rate\.MinimumKMRate \* DayCalc\.BilledDays\)"), sql);
        }
    }

    private static string FindDatabaseFile(string name, [System.Runtime.CompilerServices.CallerFilePath] string? self = null)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(self)!); dir is not null; dir = dir.Parent)
        {
            foreach (var candidate in new[] { Path.Combine(dir.FullName, "database", name), Path.Combine(dir.FullName, "..", "database", name) })
                if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(name);
    }
}
