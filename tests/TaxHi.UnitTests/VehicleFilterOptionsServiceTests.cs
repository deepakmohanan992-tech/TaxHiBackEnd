using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class VehicleFilterOptionsServiceTests
{
    private static AvailableCabListingRequestDto ListingQuery(List<int>? vehicleType = null, int seats = -1) => new()
    {
        PickupPlaceId = "pickup",
        DropPlaceId = "drop",
        VehicleType = vehicleType,
        Seats = seats,
        CurrentPage = 3,
        PageSize = 5
    };

    private static AvailableCabListing Row(int? categoryId) => new() { VehicleCategoryId = categoryId };

    [Fact]
    public async Task Without_a_listing_query_the_vendor_lists_are_returned_unchanged()
    {
        var lookup = new FakeLookupRepo();
        var listing = new FakeListingService();
        var service = new VehicleFilterOptionsService(lookup, listing);

        var types = await service.GetVehicleTypesAsync(7, null);
        var seats = await service.GetSeatingCapacityAsync(7, new AvailableCabListingRequestDto());

        Assert.Same(lookup.VendorTypes, types);
        Assert.Same(lookup.VendorSeats, seats);
        Assert.Equal(7, lookup.VendorIdSeen);
        Assert.Equal(0, listing.Calls);
    }

    [Fact]
    public async Task Vehicle_types_are_only_those_listed_deduplicated_and_ordered_by_name()
    {
        var lookup = new FakeLookupRepo();
        var listing = new FakeListingService { Rows = [Row(3), Row(1), Row(3), Row(null), Row(0)] };
        var service = new VehicleFilterOptionsService(lookup, listing);

        var types = await service.GetVehicleTypesAsync(7, ListingQuery(vehicleType: [3], seats: 4));

        Assert.Equal([(1, "Hatchback"), (3, "Sedan")], types.Select(t => (t.Id, t.Value)));
        Assert.Equal([1, 3], lookup.CategoryIdsSeen);
        // Its own filter (VehicleType) is dropped, the others (Seats, vendor) are kept, and all pages are read.
        Assert.Null(listing.Request!.VehicleType);
        Assert.Equal(4, listing.Request.Seats);
        Assert.Equal(7, listing.Request.VendorId);
        Assert.Equal(1, listing.Request.CurrentPage);
    }

    [Fact]
    public async Task Seating_capacity_is_any_plus_the_listed_seat_counts_ascending()
    {
        var lookup = new FakeLookupRepo();
        var listing = new FakeListingService { Rows = [Row(2), Row(1), Row(3), Row(4)] };
        var service = new VehicleFilterOptionsService(lookup, listing);

        var seats = await service.GetSeatingCapacityAsync(null, ListingQuery(vehicleType: [1, 2], seats: 4));

        Assert.Equal([(-1, "Any capacity"), (4, "4 seats"), (7, "7 seats")], seats.Select(s => (s.Id, s.Value)));
        Assert.Equal(-1, listing.Request!.Seats);
        Assert.Equal([1, 2], listing.Request.VehicleType);
    }

    [Fact]
    public async Task An_empty_listing_gives_empty_options_without_querying_categories()
    {
        var lookup = new FakeLookupRepo();
        var service = new VehicleFilterOptionsService(lookup, new FakeListingService { Rows = [] });

        Assert.Empty(await service.GetVehicleTypesAsync(7, ListingQuery()));
        Assert.Empty(await service.GetSeatingCapacityAsync(7, ListingQuery()));
        Assert.Null(lookup.CategoryIdsSeen);
    }

    [Fact]
    public async Task A_rejected_listing_query_falls_back_to_the_vendor_lists()
    {
        var lookup = new FakeLookupRepo();
        var listing = new FakeListingService { Error = true };
        var service = new VehicleFilterOptionsService(lookup, listing);

        Assert.Same(lookup.VendorTypes, await service.GetVehicleTypesAsync(7, ListingQuery()));
        Assert.Same(lookup.VendorSeats, await service.GetSeatingCapacityAsync(7, ListingQuery()));
    }

    private sealed class FakeListingService : IAvailableCabListingService
    {
        public List<AvailableCabListing> Rows { get; init; } = [];
        public bool Error { get; init; }
        public int Calls;
        public AvailableCabListingRequestDto? Request;

        public Task<AvailableCabListingOutcome> GetAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<AvailableCabListingOutcome> GetAllAsync(AvailableCabListingRequestDto request, int maxPages, CancellationToken cancellationToken = default)
        {
            Calls++; Request = request;
            return Task.FromResult(Error
                ? AvailableCabListingOutcome.Fail("bad", "INVALID_MODE")
                : new AvailableCabListingOutcome(new PagedResult<AvailableCabListing> { Items = Rows, TotalItems = Rows.Count, TotalPages = 1 }));
        }
    }

    private sealed class FakeLookupRepo : ILookupRepository
    {
        public readonly IReadOnlyList<SelectedItems> VendorTypes = [new() { Id = 99, Value = "Vendor type" }];
        public readonly IReadOnlyList<SelectedItems> VendorSeats = [new() { Id = -1, Value = "Any capacity" }];
        public int? VendorIdSeen;
        public List<int>? CategoryIdsSeen;

        private static readonly VehicleCategoryOption[] Categories =
        [
            new() { VehicleCategoryId = 1, VehicleCategoryName = "Hatchback", SeatingCapacity = 4 },
            new() { VehicleCategoryId = 2, VehicleCategoryName = "SUV", SeatingCapacity = 7 },
            new() { VehicleCategoryId = 3, VehicleCategoryName = "Sedan", SeatingCapacity = 4 },
            new() { VehicleCategoryId = 4, VehicleCategoryName = " ", SeatingCapacity = null }
        ];

        public Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(int? vendorId = null, CancellationToken cancellationToken = default)
        { VendorIdSeen = vendorId; return Task.FromResult(VendorTypes); }

        public Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(int? vendorId = null, CancellationToken cancellationToken = default)
        { VendorIdSeen = vendorId; return Task.FromResult(VendorSeats); }

        public Task<IReadOnlyList<VehicleCategoryOption>> GetVehicleCategoriesAsync(IReadOnlyCollection<int> vehicleCategoryIds, CancellationToken cancellationToken = default)
        {
            CategoryIdsSeen = vehicleCategoryIds.Order().ToList();
            return Task.FromResult<IReadOnlyList<VehicleCategoryOption>>(Categories.Where(c => vehicleCategoryIds.Contains(c.VehicleCategoryId)).ToList());
        }

        public Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<IReadOnlyList<SelectedItems>> GetLocalPackagesAsync(int vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<VendorDetails?> GetVendorNameAsync(int vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
