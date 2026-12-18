using Microsoft.Extensions.Configuration;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class VendorServiceTests
{
    private const string BaseUrl = "http://localhost:26224/Uploads/BELogo/";

    private static VendorService Create(FakeRepo repo, string? baseUrl = BaseUrl) =>
        new(repo,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [VendorService.LogoBaseUrlKey] = baseUrl }).Build());

    private static FakeRepo WithLogo(string? fileName) =>
        new() { Vendor = new VendorDetails { VendorId = 26, VendorName = "Southern Star Cabs", LogFileName = fileName } };

    [Fact]
    public async Task Returns_name_and_logo_url()
    {
        var response = await Create(WithLogo("aykyam.png")).GetVendorAsync(26);

        Assert.True(response.Success);
        Assert.Equal("Southern Star Cabs", response.Data!.VendorName);
        Assert.Equal("http://localhost:26224/Uploads/BELogo/aykyam.png", response.Data.VendorLogoUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_logo_file_gives_no_logo_url(string? fileName)
    {
        var response = await Create(WithLogo(fileName)).GetVendorAsync(26);

        Assert.True(response.Success);
        Assert.Equal("Southern Star Cabs", response.Data!.VendorName);
        Assert.Null(response.Data.VendorLogoUrl);
    }

    [Fact]
    public async Task Missing_base_url_gives_no_logo_url()
    {
        var response = await Create(WithLogo("aykyam.png"), baseUrl: null).GetVendorAsync(26);
        Assert.Null(response.Data!.VendorLogoUrl);
    }

    [Fact]
    public async Task Unknown_vendor_is_404()
    {
        var response = await Create(new FakeRepo()).GetVendorAsync(26);
        Assert.Equal(404, response.StatusCode);
    }

    [Fact]
    public void LogFileName_is_not_serialized()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new VendorDetails { VendorId = 1, LogFileName = "secret.png" });
        Assert.DoesNotContain("LogFileName", json);
    }

    [Theory]
    [InlineData("http://localhost:26224/Uploads/BELogo", "logo.png", "http://localhost:26224/Uploads/BELogo/logo.png")]
    [InlineData("http://localhost:26224/Uploads/BELogo/", "/logo.png", "http://localhost:26224/Uploads/BELogo/logo.png")]
    [InlineData("http://localhost:26224/Uploads/BELogo/", " my logo.png ", "http://localhost:26224/Uploads/BELogo/my%20logo.png")]
    [InlineData("http://localhost:26224/Uploads/BELogo/", "https://cdn.example.com/a.png", "https://cdn.example.com/a.png")]
    public void BuildLogoUrl_joins_base_and_file(string baseUrl, string fileName, string expected) =>
        Assert.Equal(expected, VendorService.BuildLogoUrl(baseUrl, fileName));

    private sealed class FakeRepo : ILookupRepository
    {
        public VendorDetails? Vendor { get; init; }

        public Task<VendorDetails?> GetVendorAsync(int vendorId, CancellationToken cancellationToken = default) => Task.FromResult(Vendor);

        public Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(int? vendorId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(int? vendorId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<SelectedItems>> GetLocalPackagesAsync(int vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<VehicleCategoryOption>> GetVehicleCategoriesAsync(IReadOnlyCollection<int> vehicleCategoryIds, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
