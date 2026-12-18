using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class PickupRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0);

    private static PickupRule Rule(int stateId, string state, PickupRuleTypeId type, decimal? radius, int hours, bool active = true) => new()
    {
        StateId = stateId, StateName = state, RuleTypeId = (int)type, RadiusKm = radius, MinAdvanceHours = hours, IsActive = active
    };

    // The example rows: Kerala (state 1) local 100 km / 6 h and outstation up to 500 km / 24 h; Tamil Nadu (2) and Karnataka (3) 72 h.
    private static List<PickupRule> Seeded(bool localActive = true, decimal? outstationRadius = 500m) =>
    [
        Rule(1, "Kerala", PickupRuleTypeId.LocalPickupsAndDrops, 100m, 6, localActive),
        Rule(1, "Kerala", PickupRuleTypeId.OutstationWithinState, outstationRadius, 24),
        Rule(2, "Tamil Nadu", PickupRuleTypeId.Interstate, null, 72),
        Rule(3, "Karnataka", PickupRuleTypeId.Interstate, null, 72)
    ];

    private static PickupTripFacts Trip(decimal? pickupKm, decimal? dropKm, string? pickupState, params string?[] otherStates) =>
        new(pickupKm, otherStates.Length > 0, dropKm, pickupState, otherStates);

    // ------------------------------------------------------------------ evaluator

    [Fact]
    public void Kerala_local_trip_needs_six_hours()
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip(12m, 40m, "Kerala", "Kerala"), Now);

        Assert.Equal(6, window.MinAdvanceHours);
        Assert.Equal(PickupRuleTypes.LocalRadius, window.RuleType);
        Assert.Equal("Kerala local pickups and drops", window.BookingCategory); // label derived from the state name
        Assert.False(window.IsFarPickup);
        Assert.Equal(Now.AddHours(6), window.EarliestPickupDateTime);
        Assert.Contains("6 hours", window.Message);
    }

    [Fact]
    public void Bangalore_to_Chennai_round_trip_is_interstate_72_hours()
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip(300m, null, "Karnataka", "Tamil Nadu"), Now);

        Assert.Equal(72, window.MinAdvanceHours);
        Assert.Equal(PickupRuleTypes.Interstate, window.RuleType);
        Assert.Equal(Now.AddHours(72), window.EarliestPickupDateTime);
    }

    // Outstation row with a larger RadiusKm (500): the Local row's radius (100) is still the local / outstation boundary, so
    // trips between 100 and 500 km are Outstation at 24 h, not the default two-day window.
    [Theory]
    [InlineData(50, 6)]
    [InlineData(100, 6)]
    [InlineData(101, 24)]
    [InlineData(300, 24)]
    [InlineData(500, 24)]
    public void Outstation_radius_larger_than_local_radius_does_not_fall_back_to_the_default_window(double dropKm, int expectedHours)
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: 500m), Trip(10m, (decimal)dropKm, "Kerala", "Kerala"), Now);

        Assert.True(window.IsRuleBased);
        Assert.Equal(expectedHours, window.MinAdvanceHours);
        Assert.Equal(Now.AddHours(expectedHours), window.EarliestPickupDateTime);
    }

    // The Outstation RadiusKm is not an upper cutoff. Live data had Local 100 / Outstation 100, which made the 24 h band empty:
    // every in-state trip beyond 100 km fell back to the legacy window (6 h for a near pickup, the date two days out for a far one).
    [Theory]
    [InlineData(100, 150, null)]   // pickup-only beyond the radius (e.g. Trivandrum, 201 km from the yard)
    [InlineData(100, 10, 150.0)]     // near pickup, drop beyond the Outstation RadiusKm (e.g. Kochi -> Kozhikode)
    [InlineData(150, 10, 150.0)]
    [InlineData(150, 10, 151.0)]
    [InlineData(500, 10, 501.0)]
    public void In_state_trip_beyond_the_outstation_radius_is_still_outstation(double outstationRadius, double pickupKm, double? dropKm)
    {
        var facts = dropKm is { } drop
            ? Trip((decimal)pickupKm, (decimal)drop, "Kerala", "Kerala")
            : Trip((decimal)pickupKm, null, "Kerala");
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: (decimal)outstationRadius), facts, Now);

        Assert.Equal(PickupRuleTypes.WithinState, window.RuleType);
        Assert.Equal(24, window.MinAdvanceHours);
        Assert.Equal(Now.AddHours(24), window.EarliestPickupDateTime);
    }

    // The configured rows: Local (100 km) 6 h, Outstation within state (150 km) 24 h, Interstate (RadiusKm NULL) 72 h.
    [Theory]
    [InlineData(10, 100.0, "Kerala", 6)]        // exactly 100 km is local
    [InlineData(10, 100.01, "Kerala", 24)]
    [InlineData(10, 150.0, "Kerala", 24)]
    [InlineData(10, 400.0, "Kerala", 24)]
    [InlineData(201.35, null, "Tamil Nadu", 72)] // Trivandrum -> Chennai: drop not measured once the pickup is beyond the radius
    [InlineData(10, 60.0, "Tamil Nadu", 72)]
    public void Configured_rules_give_6_24_and_72_hours(double pickupKm, double? dropKm, string dropState, int expectedHours)
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: 150m),
            Trip((decimal)pickupKm, (decimal?)dropKm, "Kerala", dropState), Now);

        Assert.True(window.IsRuleBased);
        Assert.Equal(expectedHours, window.MinAdvanceHours);
        Assert.Equal(Now.AddHours(expectedHours), window.EarliestPickupDateTime);
    }

    [Fact]
    public void Unresolved_states_never_fall_into_a_rule_that_needs_them()
    {
        // Neither location's state known (e.g. coordinates in the overlap of two state boxes): not outstation, not interstate.
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip(150m, null, null), Now);
        Assert.False(window.IsRuleBased);
    }

    [Fact]
    public void Outstation_with_no_radius_has_no_outer_limit()
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: null), Trip(10m, 900m, "Kerala", "Kerala"), Now);

        Assert.Equal(24, window.MinAdvanceHours);
    }

    [Fact]
    public void Interstate_rule_with_null_radius_needs_no_radius()
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: 500m), Trip(10m, null, "Kerala", "Tamil Nadu"), Now);

        Assert.Equal(PickupRuleTypes.Interstate, window.RuleType);
        Assert.Equal(Now.AddHours(72), window.EarliestPickupDateTime);
    }

    [Fact]
    public void Local_rental_without_drop_uses_the_pickup_distance()
    {
        Assert.Equal(6, PickupRuleEvaluator.Evaluate(Seeded(), Trip(30m, null, "Kerala"), Now).MinAdvanceHours);
    }

    [Theory]
    [InlineData(10, 100, 6)]      // exactly 100 km is still local
    [InlineData(10, 100.01, 24)]  // drop beyond 100 km: outstation within Kerala
    [InlineData(10, 140, 24)]     // was local under the old 150 km threshold
    [InlineData(100, 20, 6)]      // pickup exactly 100 km from the yard
    [InlineData(101, 20, 24)]     // pickup beyond 100 km: outstation
    public void Kerala_local_and_outstation_split_at_100_km(double pickupKm, double dropKm, int expectedHours)
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip((decimal)pickupKm, (decimal)dropKm, "Kerala", "Kerala"), Now);
        Assert.Equal(expectedHours, window.MinAdvanceHours);
    }

    [Theory]
    [InlineData(60, 6)]
    [InlineData(130, 24)]
    public void Outstation_without_its_own_radius_uses_the_local_rule_radius(double dropKm, int expectedHours)
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(outstationRadius: null), Trip(10m, (decimal)dropKm, "Kerala", "Kerala"), Now);
        Assert.Equal(expectedHours, window.MinAdvanceHours);
    }

    [Fact]
    public void Unmeasurable_drop_distance_is_treated_as_outstation()
    {
        Assert.Equal(24, PickupRuleEvaluator.Evaluate(Seeded(), Trip(10m, null, "Kerala", "Kerala"), Now).MinAdvanceHours);
    }

    [Fact]
    public void Outstation_within_Kerala_needs_24_hours()
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip(10m, 250m, "Kerala", "Kerala"), Now);

        Assert.Equal(24, window.MinAdvanceHours);
        Assert.Equal("Outstation trips within Kerala", window.BookingCategory);
        Assert.True(window.IsFarPickup);
        Assert.Equal(new DateOnly(2026, 12, 16), window.EarliestPickupDate);
    }

    [Theory]
    [InlineData("Tamil Nadu")]
    [InlineData("Karnataka")]
    [InlineData("  tamil   NADU ")] // names compared case- and spacing-insensitively
    public void Interstate_trips_need_72_hours(string dropState)
    {
        var window = PickupRuleEvaluator.Evaluate(Seeded(), Trip(10m, 400m, "Kerala", dropState), Now);

        Assert.Equal(72, window.MinAdvanceHours);
        Assert.Equal(PickupRuleTypes.Interstate, window.RuleType);
        Assert.Equal(Now.AddHours(72), window.EarliestPickupDateTime);
    }

    [Fact]
    public void Interstate_wins_even_within_the_local_radius()
    {
        // e.g. a short hop across the border: close to the yard, but the drop is in Tamil Nadu.
        Assert.Equal(72, PickupRuleEvaluator.Evaluate(Seeded(), Trip(40m, 60m, "Kerala", "Tamil Nadu"), Now).MinAdvanceHours);
    }

    [Fact]
    public void Multi_city_trip_with_any_interstate_stop_needs_72_hours()
    {
        var facts = new PickupTripFacts(10m, true, 500m, "Kerala", ["Kerala", "Karnataka", "Kerala"]);
        Assert.Equal(72, PickupRuleEvaluator.Evaluate(Seeded(), facts, Now).MinAdvanceHours);
    }

    [Fact]
    public void Inactive_rule_is_ignored()
    {
        // Local rule switched off: a trip within 100 km is not outstation either, so the default window applies.
        var local = PickupRuleEvaluator.Evaluate(Seeded(localActive: false, outstationRadius: 100m), Trip(12m, 40m, "Kerala", "Kerala"), Now);
        Assert.Null(local.RuleType);
        Assert.Equal(Now.AddHours(6), local.EarliestPickupDateTime);

        // The outstation rule still applies beyond 100 km.
        Assert.Equal(24, PickupRuleEvaluator.Evaluate(Seeded(localActive: false, outstationRadius: 100m), Trip(12m, 250m, "Kerala", "Kerala"), Now).MinAdvanceHours);
    }

    [Fact]
    public void No_rules_falls_back_to_the_default_window()
    {
        var near = PickupRuleEvaluator.Evaluate([], Trip(12m, 40m, "Kerala", "Kerala"), Now);
        Assert.Null(near.RuleType);
        Assert.Equal(Now.AddHours(6), near.EarliestPickupDateTime);

        var far = PickupRuleEvaluator.Evaluate([], Trip(120m, 300m, "Kerala", "Kerala"), Now);
        Assert.Null(far.RuleType);
        Assert.True(far.IsFarPickup);
        Assert.Equal(new DateOnly(2026, 12, 17), far.EarliestPickupDate);
    }

    [Fact]
    public void No_matching_rule_falls_back_to_the_default_window()
    {
        // Goa has no rule and the trip is not local.
        Assert.Null(PickupRuleEvaluator.Evaluate(Seeded(), Trip(250m, 300m, "Goa", "Goa"), Now).RuleType);
        // Unknown drop state: the within-state rule cannot be confirmed.
        Assert.Null(PickupRuleEvaluator.Evaluate(Seeded(), Trip(10m, 300m, "Kerala", (string?)null), Now).RuleType);
    }

    // ------------------------------------------------------------------ service (pickup window)

    private static readonly LocationToValidate Kochi = new("kochi", 9.97m, 76.28m, "The pickup location");
    private static readonly LocationToValidate Aluva = new("aluva", 10.10m, 76.35m, "The drop location");
    private static readonly LocationToValidate Munnar = new("munnar", 10.08m, 77.06m, "The drop location");
    private static readonly LocationToValidate Chennai = new("chennai", 13.08m, 80.27m, "The drop location");

    private static PickupWindowService Service(List<PickupRule> rules) => new(
        new FakeYards { [9.97m] = 5m, [10.10m] = 20m, [10.08m] = 130m, [13.08m] = 690m },
        new FakeRules(rules),
        new FakeStates { ["kochi"] = "Kerala", ["aluva"] = "Kerala", ["munnar"] = "Kerala", ["chennai"] = "Tamil Nadu" },
        new FixedClock(Now));

    private static PickupWindowQuery Query(LocationToValidate drop) => new(7, Kochi, [drop]);

    [Fact]
    public async Task No_rules_keeps_existing_behaviour()
    {
        var service = Service([]);
        var window = await service.GetPickupWindowAsync(Query(Chennai));
        Assert.Null(window.RuleType);
        Assert.Equal(Now.AddHours(6), window.EarliestPickupDateTime); // pickup 5 km from the yard
    }

    [Fact]
    public async Task Window_for_the_home_page_reports_the_category()
    {
        var window = await Service(Seeded()).GetPickupWindowAsync(Query(Munnar));
        Assert.Equal("Outstation trips within Kerala", window.BookingCategory);
        Assert.Equal(24, window.MinAdvanceHours);
    }

    // MultiCity: every leg's drop-off is a stop. Leg 1 alone (Kochi -> Aluva) is local (6 h); a later leg decides the window.
    [Fact]
    public async Task MultiCity_later_leg_to_another_state_needs_the_interstate_lead_time()
    {
        var window = await Service(Seeded()).GetPickupWindowAsync(new PickupWindowQuery(7, Kochi, [Aluva, Chennai]));
        Assert.Equal(PickupRuleTypes.Interstate, window.RuleType);
        Assert.Equal(Now.AddHours(72), window.EarliestPickupDateTime);
    }

    [Fact]
    public async Task MultiCity_later_leg_beyond_the_local_radius_is_outstation()
    {
        var window = await Service(Seeded()).GetPickupWindowAsync(new PickupWindowQuery(7, Kochi, [Aluva, Munnar]));
        Assert.Equal(PickupRuleTypes.WithinState, window.RuleType);
        Assert.Equal(Now.AddHours(24), window.EarliestPickupDateTime);
    }

    [Fact]
    public async Task MultiCity_all_legs_local_stays_local()
    {
        var window = await Service(Seeded()).GetPickupWindowAsync(new PickupWindowQuery(7, Kochi, [Aluva, Kochi]));
        Assert.Equal(PickupRuleTypes.LocalRadius, window.RuleType);
        Assert.Equal(Now.AddHours(6), window.EarliestPickupDateTime);
    }

    private sealed class FakeRules(List<PickupRule> rules) : IPickupRuleService
    {
        public Task<IReadOnlyList<PickupRule>> GetActiveRulesAsync(int? vendorId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PickupRule>>(rules.Where(r => r.IsActive).ToList());
    }

    private sealed class FakeYards : IYardDistanceService
    {
        private readonly Dictionary<decimal, decimal> kmByLatitude = [];
        public decimal this[decimal latitude] { set => kmByLatitude[latitude] = value; }

        public Task<IReadOnlyList<YardDistance>> GetYardDistancesAsync(
            AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<YardDistance>>(
                [new YardDistance(1, kmByLatitude.TryGetValue(request.PickupLatitude!.Value, out var km) ? km : null)]);
    }

    private sealed class FakeStates : IBookingEngineStateService
    {
        private readonly Dictionary<string, string> states = [];
        public string this[string placeId] { set => states[placeId] = value; }

        public Task<string?> ResolveStateAsync(int? vendorId, string? placeId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken = default) =>
            Task.FromResult(placeId is not null && states.TryGetValue(placeId, out var s) ? s : null);

        public Task<CommonResponse<IReadOnlyList<BookingEngineState>>> GetStatesAsync(int? vendorId, bool activeOnly, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BookingEngineState>> GetActiveStatesAsync(int? vendorId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(string Message, string Code)?> ValidateLocationsAsync(int? vendorId, IReadOnlyList<LocationToValidate> locations, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlaceSuggestionDto>> FilterSuggestionsAsync(int? vendorId, IReadOnlyList<PlaceSuggestionDto> suggestions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTime local) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(local, DateTimeKind.Utc));
    }
}
