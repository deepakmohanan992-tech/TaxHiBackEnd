using Microsoft.Extensions.Caching.Memory;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class BookingEngineStateServiceTests
{
    private static BookingEngineState State(int vendor, string name, bool active = true, bool bounds = true) => new()
    {
        Id = 1, VendorId = vendor, StateName = name, IsActive = active,
        MinLat = bounds ? 8m : null, MaxLat = bounds ? 13m : null, MinLng = bounds ? 74m : null, MaxLng = bounds ? 78m : null
    };

    private static BookingEngineStateService Create(FakeStates repo, FakeMaps? maps = null) =>
        new(repo, maps ?? new FakeMaps(), new MemoryCache(new MemoryCacheOptions()));

    private static LocationToValidate Loc(string? placeId, decimal? lat = null, decimal? lng = null) => new(placeId, lat, lng, "The pickup location");

    [Fact]
    public async Task Vendor_without_rows_is_unrestricted()
    {
        var maps = new FakeMaps();
        var result = await Create(new FakeStates(), maps).ValidateLocationsAsync(7, [Loc("p1", 10, 76)]);
        Assert.Null(result);
        Assert.Equal(0, maps.Calls);
    }

    [Fact]
    public async Task Missing_vendor_is_unrestricted()
    {
        Assert.Null(await Create(new FakeStates(State(1, "Kerala"))).ValidateLocationsAsync(null, [Loc("p1")]));
    }

    [Fact]
    public async Task Inactive_state_is_ignored_so_vendor_is_unrestricted()
    {
        var repo = new FakeStates(State(1, "Kerala", active: false));
        Assert.Null(await Create(repo).ValidateLocationsAsync(1, [Loc("p1")]));
    }

    [Fact]
    public async Task Multi_state_vendor_allows_both_states_and_rejects_others()
    {
        var repo = new FakeStates(State(1, "Kerala"), State(1, "Tamil Nadu"));
        var maps = new FakeMaps { ["kl"] = "Kerala", ["tn"] = "tamil  nadu", ["ka"] = "Karnataka" };
        var service = Create(repo, maps);

        Assert.Null(await service.ValidateLocationsAsync(1, [Loc("kl"), Loc("tn")]));
        var rejected = await service.ValidateLocationsAsync(1, [Loc("kl"), Loc("ka")]);
        Assert.Equal("STATE_NOT_ALLOWED", rejected!.Value.Code);
        Assert.Contains("Kerala, Tamil Nadu", rejected.Value.Message);
    }

    [Fact]
    public async Task Single_state_vendor_falls_back_to_bounds_without_place_id()
    {
        var service = Create(new FakeStates(State(1, "Kerala")));
        Assert.Null(await service.ValidateLocationsAsync(1, [Loc(null, 10, 76)]));
        Assert.Equal("STATE_NOT_ALLOWED", (await service.ValidateLocationsAsync(1, [Loc(null, 19, 72)]))!.Value.Code);
    }

    [Fact]
    public async Task Place_state_wins_over_overlapping_bounds()
    {
        var maps = new FakeMaps { ["ka"] = "Karnataka" };
        var result = await Create(new FakeStates(State(1, "Kerala")), maps).ValidateLocationsAsync(1, [Loc("ka", 10, 76)]);
        Assert.Equal("STATE_NOT_ALLOWED", result!.Value.Code);
    }

    [Fact]
    public async Task Unverifiable_location_is_rejected_for_restricted_vendor()
    {
        var result = await Create(new FakeStates(State(1, "Kerala", bounds: false))).ValidateLocationsAsync(1, [Loc(null, 10, 76)]);
        Assert.Equal("LOCATION_STATE_UNVERIFIED", result!.Value.Code);
    }

    [Fact]
    public async Task Place_state_is_cached()
    {
        var maps = new FakeMaps { ["kl"] = "Kerala" };
        var service = Create(new FakeStates(State(1, "Kerala")), maps);
        await service.ValidateLocationsAsync(1, [Loc("kl")]);
        await service.ValidateLocationsAsync(1, [Loc("kl")]);
        Assert.Equal(1, maps.Calls);
    }

    [Fact]
    public async Task Suggestions_are_filtered_only_when_states_exist()
    {
        var suggestions = new List<PlaceSuggestionDto>
        {
            new() { PlaceId = "a", FormattedAddress = "Kochi, Kerala, India" },
            new() { PlaceId = "b", FormattedAddress = "Mysuru, Karnataka, India" }
        };
        Assert.Equal(2, (await Create(new FakeStates()).FilterSuggestionsAsync(1, suggestions)).Count);
        var filtered = await Create(new FakeStates(State(1, "Kerala"))).FilterSuggestionsAsync(1, suggestions);
        Assert.Equal("a", Assert.Single(filtered).PlaceId);
    }

    [Fact]
    public async Task GetStates_lists_all_or_active_states_and_requires_vendor()
    {
        var service = Create(new FakeStates(State(1, "Kerala"), State(1, "Goa", active: false), State(2, "Tamil Nadu")));
        Assert.Equal(2, (await service.GetStatesAsync(1, activeOnly: false)).Data!.Count);
        Assert.Equal("Kerala", Assert.Single((await service.GetStatesAsync(1, activeOnly: true)).Data!).StateName);
        Assert.Empty((await service.GetStatesAsync(9, activeOnly: true)).Data!);
        Assert.Equal("VENDOR_ID_REQUIRED", (await service.GetStatesAsync(null, activeOnly: true)).ErrorCode);
        Assert.Equal("INVALID_VENDOR_ID", (await service.GetStatesAsync(0, activeOnly: true)).ErrorCode);
    }

    [Fact]
    public async Task Active_states_are_cached_per_vendor()
    {
        var repo = new FakeStates(State(1, "Kerala"));
        var service = Create(repo);
        await service.GetActiveStatesAsync(1);
        await service.ValidateLocationsAsync(1, [Loc(null, 10, 76)]);
        Assert.Equal(1, repo.Reads);

        await service.GetActiveStatesAsync(2);
        Assert.Equal(2, repo.Reads);
    }

    private sealed class FakeStates(params BookingEngineState[] rows) : IBookingEngineStateRepository
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<BookingEngineState>> GetByVendorAsync(int vendorId, bool activeOnly, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<BookingEngineState>>(rows.Where(r => r.VendorId == vendorId && (!activeOnly || r.IsActive)).ToList());
        }
    }

    private sealed class FakeMaps : IGoogleMapsService
    {
        private readonly Dictionary<string, string> states = [];
        public int Calls { get; private set; }
        public string this[string placeId] { set => states[placeId] = value; }

        public Task<CommonResponse<PlaceDetailsDto>> GetPlaceDetailsAsync(string placeId, string? sessionToken, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(states.TryGetValue(placeId, out var state)
                ? new CommonResponse<PlaceDetailsDto> { Success = true, StatusCode = 200, Data = new PlaceDetailsDto { PlaceId = placeId, StateName = state } }
                : new CommonResponse<PlaceDetailsDto> { Success = false, StatusCode = 400 });
        }

        public Task<CommonResponse<IReadOnlyList<PlaceSuggestionDto>>> AutocompleteAsync(PlaceAutocompleteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommonResponse<decimal>> GetRoadDistanceKmAsync(double a, double b, double c, double d, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommonResponse<RouteResultDto>> ComputeRouteAsync(ComputeRouteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
