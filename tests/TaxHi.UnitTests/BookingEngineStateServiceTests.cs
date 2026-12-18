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
    public async Task Configured_states_do_not_restrict_locations()
    {
        var repo = new FakeStates(State(1, "Kerala"), State(1, "Tamil Nadu"));
        var maps = new FakeMaps { ["kl"] = "Kerala", ["ka"] = "Karnataka" };
        var service = Create(repo, maps);

        Assert.Null(await service.ValidateLocationsAsync(1, [Loc("kl"), Loc("ka")]));
        Assert.Null(await service.ValidateLocationsAsync(1, [Loc(null, 19, 72)]));
        Assert.Null(await Create(new FakeStates(State(1, "Kerala", bounds: false))).ValidateLocationsAsync(1, [Loc(null, 10, 76)]));
        Assert.Equal(0, maps.Calls);
    }

    [Theory]
    [InlineData("Kerala", "Kerala")]
    [InlineData("Keralam", "Kerala")]       // spelled differently by the map provider: the configured name is used
    [InlineData("Tamil Nadu", "Tamil Nadu")]
    [InlineData("Karnataka", "Karnataka")]  // not configured: unchanged
    public async Task Resolved_place_state_uses_the_configured_spelling(string mapState, string expected)
    {
        var repo = new FakeStates(State(1, "Kerala"), State(1, "Tamil Nadu"));
        var service = Create(repo, new FakeMaps { ["p"] = mapState });

        Assert.Equal(expected, await service.ResolveStateAsync(1, "p", null, null));
    }

    [Fact]
    public async Task Place_state_is_cached()
    {
        var maps = new FakeMaps { ["kl"] = "Kerala" };
        var service = Create(new FakeStates(State(1, "Kerala")), maps);
        Assert.Equal("Kerala", await service.ResolveStateAsync(1, "kl", null, null));
        Assert.Equal("Kerala", await service.ResolveStateAsync(1, "kl", null, null));
        Assert.Equal(1, maps.Calls);
    }

    [Fact]
    public async Task Suggestions_are_never_filtered()
    {
        var suggestions = new List<PlaceSuggestionDto>
        {
            new() { PlaceId = "a", FormattedAddress = "Kochi, Kerala, India" },
            new() { PlaceId = "b", FormattedAddress = "Mysuru, Karnataka, India" }
        };
        Assert.Equal(2, (await Create(new FakeStates()).FilterSuggestionsAsync(1, suggestions)).Count);
        Assert.Equal(2, (await Create(new FakeStates(State(1, "Kerala"))).FilterSuggestionsAsync(1, suggestions)).Count);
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
        await service.GetActiveStatesAsync(1);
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
        public Task<CommonResponse<int>> GetRouteDurationMinutesAsync(double a, double b, double c, double d, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommonResponse<RouteResultDto>> ComputeRouteAsync(ComputeRouteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
