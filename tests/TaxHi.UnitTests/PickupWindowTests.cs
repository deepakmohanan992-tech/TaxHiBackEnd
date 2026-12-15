using TaxHi.Application.Models;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class PickupWindowTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 21, 30, 0); // late evening: +6h crosses midnight

    [Theory]
    [InlineData(0)]
    [InlineData(40.5)]
    [InlineData(99.99)]
    public void Under100Km_AllowsPickupSixHoursFromNow(double km)
    {
        var window = PickupWindowPolicy.Evaluate((decimal)km, Now);

        Assert.False(window.IsFarPickup);
        Assert.Equal(new DateTime(2026, 12, 15, 3, 30, 0), window.EarliestPickupDateTime);
        Assert.Equal(new DateOnly(2026, 12, 15), window.EarliestPickupDate);
    }

    [Fact]
    public void Under100Km_DuringTheDay_StaysOnTodaysDate()
    {
        var window = PickupWindowPolicy.Evaluate(80m, new DateTime(2026, 12, 14, 8, 10, 0));

        Assert.Equal(new DateOnly(2026, 12, 14), window.EarliestPickupDate);
        Assert.Equal(new DateTime(2026, 12, 14, 14, 10, 0), window.EarliestPickupDateTime);
    }

    [Theory]
    [InlineData(100)]   // exactly 100 km counts as far (was 150)
    [InlineData(100.01)]
    [InlineData(149.99)] // was near under the old 150 km threshold
    [InlineData(600)]
    public void From100Km_StartsTwoDaysAfterToday(double km)
    {
        var window = PickupWindowPolicy.Evaluate((decimal)km, Now);

        Assert.True(window.IsFarPickup);
        Assert.Equal(new DateOnly(2026, 12, 16), window.EarliestPickupDate);
        Assert.Equal(new DateTime(2026, 12, 16, 0, 0, 0), window.EarliestPickupDateTime);
    }

    [Fact]
    public void FarPickup_RollsOverMonthAndYear()
    {
        var window = PickupWindowPolicy.Evaluate(300m, new DateTime(2026, 12, 31, 10, 0, 0));
        Assert.Equal(new DateOnly(2027, 1, 2), window.EarliestPickupDate);
    }

    [Fact]
    public void UnresolvedDistance_AddsNoLeadTime()
    {
        var window = PickupWindowPolicy.Evaluate(null, Now);

        Assert.False(window.IsFarPickup);
        Assert.Null(window.YardToPickupKm);
        Assert.Equal(Now, window.EarliestPickupDateTime);
    }

    [Fact]
    public async Task Service_UsesTheNearestYard_AndNeverMeasuresTheDrop()
    {
        var yards = new FakeYards(new YardDistance(1, 320m), new YardDistance(2, 90m), new YardDistance(3, null));
        var window = await new PickupWindowService(yards).GetPickupWindowAsync(7, 9.99m, 76.30m);

        Assert.Equal(90m, window.YardToPickupKm);
        Assert.False(window.IsFarPickup);
        Assert.Equal(7, yards.Request!.VendorId);
        Assert.Equal(TripModes.RoundTrip, yards.Trip!.Mode);
        Assert.Null(yards.Request.DropLatitude);
    }

    [Fact]
    public async Task Service_WithNoUsableDistance_ReturnsUnknown()
    {
        var window = await new PickupWindowService(new FakeYards(new YardDistance(1, null))).GetPickupWindowAsync(7, 9.99m, 76.30m);
        Assert.Null(window.YardToPickupKm);
    }

    private sealed class FakeYards(params YardDistance[] distances) : IYardDistanceService
    {
        public AvailableCabListingRequestDto? Request { get; private set; }
        public TripContext? Trip { get; private set; }

        public Task<IReadOnlyList<YardDistance>> GetYardDistancesAsync(
            AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default)
        {
            Request = request;
            Trip = trip;
            return Task.FromResult<IReadOnlyList<YardDistance>>(distances);
        }
    }
}
