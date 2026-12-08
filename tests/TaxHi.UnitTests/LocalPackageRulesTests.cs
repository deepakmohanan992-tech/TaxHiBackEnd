using TaxHi.Application.Models.Booking;

namespace TaxHi.UnitTests;

public class LocalPackageRulesTests
{
    private static SaveBookingPaymentRequest Req(string trip = "Oneway", int? id = 5, decimal? km = 40, decimal baseFare = 1000, decimal gst = 50,
        string? name = null, decimal? rate = null) => new()
    {
        TripType = trip, LocalPackageId = id, TotalCalculatedKm = km, BaseFare = baseFare, GSTAmount = gst, PackageName = name, PackageRate = rate
    };

    private static LocalPackageRate Rate(string status = "Valid", decimal kms = 80) => new()
    {
        Status = status, LocalPackageId = 5, PackageName = "8 hrs", PackageHours = 8, PackageKms = kms, PackageRate = 1000, GSTPercentage = 5
    };

    [Fact]
    public void No_package_or_non_applicable_trip_is_an_ordinary_booking()
    {
        Assert.False(LocalPackageRules.IsPackageRequest(new SaveBookingPaymentRequest { TripType = "Oneway" }));
        Assert.False(LocalPackageRules.IsPackageRequest(Req(id: null, name: "x")));
        Assert.False(LocalPackageRules.IsPackageRequest(Req(id: 0)));
        Assert.False(LocalPackageRules.IsPackageRequest(Req("Airport")));
        Assert.True(LocalPackageRules.IsPackageRequest(Req("Round trip")));
        Assert.Null(LocalPackageRules.ValidateRequest(Req("Airport", km: -1)));
    }

    [Fact]
    public void Negative_package_values_are_rejected() =>
        Assert.Equal("INVALID_PACKAGE", LocalPackageRules.ValidateRequest(Req(km: -1))!.Value.Code);

    [Fact]
    public void Km_is_required_only_when_the_package_rate_is_charged()
    {
        Assert.Equal("TOTAL_CALCULATED_KM_REQUIRED", LocalPackageRules.ValidateAgainst(Req(km: null), Rate()).Error!.Value.Code);
        Assert.Null(LocalPackageRules.ValidateAgainst(Req(km: null, baseFare: 900), Rate()).Error);
        Assert.NotNull(LocalPackageRules.ValidateAgainst(Req("Local", km: null), Rate()).Package);
    }

    [Theory]
    [InlineData("PackageNotFound")]
    [InlineData("PackageInactive")]
    [InlineData("RateNotConfigured")]
    [InlineData("RateInactive")]
    public void No_applicable_package_falls_back_to_normal_booking(string status)
    {
        var result = LocalPackageRules.ValidateAgainst(Req(km: 500, baseFare: 123), Rate(status));
        Assert.Null(result.Package);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Unknown_package_falls_back_to_normal_booking()
    {
        var result = LocalPackageRules.ValidateAgainst(Req(), null);
        Assert.Null(result.Package);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Km_within_package_is_allowed_including_equal()
    {
        Assert.NotNull(LocalPackageRules.ValidateAgainst(Req(km: 80), Rate()).Package);
        Assert.NotNull(LocalPackageRules.ValidateAgainst(Req(km: 12.5m), Rate()).Package);
    }

    [Fact]
    public void Km_over_package_is_rejected() =>
        Assert.Equal("PACKAGE_KMS_EXCEEDED", LocalPackageRules.ValidateAgainst(Req(km: 80.01m), Rate()).Error!.Value.Code);

    [Fact]
    public void Client_rate_and_details_must_match_database()
    {
        Assert.Equal("PACKAGE_RATE_MISMATCH", LocalPackageRules.ValidateAgainst(Req(rate: 900), Rate()).Error!.Value.Code);
        // Normal trip rate charged (not the package rate): not a package booking, whatever the km.
        foreach (var normal in new[] { Req(baseFare: 900), Req(baseFare: 900, km: 500) })
        {
            var result = LocalPackageRules.ValidateAgainst(normal, Rate());
            Assert.Null(result.Package);
            Assert.Null(result.Error);
        }
        Assert.Equal("PACKAGE_MISMATCH", LocalPackageRules.ValidateAgainst(Req(name: "4 hrs"), Rate()).Error!.Value.Code);
        Assert.Equal("PACKAGE_GST_MISMATCH", LocalPackageRules.ValidateAgainst(Req(gst: 10), Rate()).Error!.Value.Code);
    }

    [Fact]
    public void Validated_package_carries_database_values()
    {
        var package = LocalPackageRules.ValidateAgainst(Req(name: "8 HRS", rate: 1000), Rate()).Package!;
        Assert.Equal((5, "8 hrs", 8m, 80m, 1000m), (package.LocalPackageId, package.PackageName, package.PackageHours, package.PackageKms, package.PackageRate));
        Assert.Equal("8 hrs | 80 km", package.PackageLabel);
    }
}
