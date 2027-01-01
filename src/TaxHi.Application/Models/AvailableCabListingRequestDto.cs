using System.ComponentModel.DataAnnotations;

namespace TaxHi.Application.Models;

public sealed class AvailableCabListingRequestDto : PaginationRequest
{
    public int? VendorId { get; init; }
    public DateOnly? FromDate { get; init; }
    public DateOnly? ToDate { get; init; }

    /// <summary>Optional pickup time of day on FromDate ("HH:mm"). When sent, a vehicle whose journey ended earlier that day at the pickup location is listed as available; omitted keeps date-based availability.</summary>
    public TimeOnly? PickupTime { get; init; }

    /// <summary>RoundTrip only, optional: the time the return journey starts on ToDate ("HH:mm"); omitted = the pickup time.</summary>
    public TimeOnly? ReturnTime { get; init; }

    [StringLength(300)] public string? PickupPlaceId { get; init; }
    [Range(-90, 90)] public decimal? PickupLatitude { get; init; }
    [Range(-180, 180)] public decimal? PickupLongitude { get; init; }
    [StringLength(300)] public string? DropPlaceId { get; init; }
    [Range(-90, 90)] public decimal? DropLatitude { get; init; }
    [Range(-180, 180)] public decimal? DropLongitude { get; init; }

    public List<int>? VehicleType { get; init; }
    public int Seats { get; init; } = -1;
    public int? Recommended { get; init; }

    /// <summary>Optional fuel type filter (FuelTypeMaster.FuelTypeId). Omitted/null lists every fuel type.</summary>
    public int? FuelTypeId { get; init; }

    /// <summary>Optional AC filter (vehicle IsAC): true = AC only, false = Non-AC only, omitted/null = both.</summary>
    public bool? IsAC { get; init; }

    /// <summary>Optional. When set, only that vehicle (TransportVendorVehilceDetails.VehicleDetailsId) is listed; omitted/null keeps the full listing.</summary>
    public int? VehicleDetailsId { get; init; }

    /// <summary>Oneway | RoundTrip | Airport | Local. Omitted (or Local) keeps the existing km-based pricing. The rate algorithm and airport terminal/direction are worked out by the API.</summary>
    [StringLength(20)] public string? Mode { get; init; }

    /// <summary>Local mode only: the selected package (LocalPackageMaster.LocalPackageId, e.g. from api/lookup/localPackages). When set with Mode = Local the listing is priced per package; ignored for other modes. The city is sent as the pickup (PickupPlaceId / PickupLatitude / PickupLongitude), exactly like the From field of Oneway; no drop is needed.</summary>
    [Range(1, int.MaxValue)] public int? LocalPackageId { get; init; }

    /// <summary>MultiCity mode only: the ordered legs (at least one). Ignored for every other mode. The top-level pickup/drop fields are then derived from the first pickup and the last drop.</summary>
    public List<MultiCityLegDto>? Legs { get; init; }

    /// <summary>Set by the API only (never read from the request body): vehicles coming from a nearby drop-off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<NearbyDrop>? NearbyDrops { get; init; }

    /// <summary>Set by the API only: drive times to and from each vehicle's neighbouring trips.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ScheduleCheck? Schedule { get; init; }

    /// <summary>Set by the API only (never read from the request body): the listing is priced by its own distance/fare logic and the automatic package-rate selection is skipped. Used for MultiCity, which is priced as a Oneway journey.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SkipPackageRate { get; init; }

    /// <summary>Set by the API only (never read from the request body): MultiCity. The procedure then bills the full yard-to-yard loop with no rate algorithm, from each vehicle's own yard.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMultiCity { get; init; }
}
