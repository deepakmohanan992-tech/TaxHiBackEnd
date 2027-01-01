using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Models;
using static TaxHi.Infrastructure.Helpers.SearchHelper;

namespace TaxHi.Infrastructure.Repositories;

public sealed class SearchRepository(IDbConnection connection, IConfiguration configuration) : ISearchRepository
{
    /// <summary>ImageBaseUrl + the stored image value, with exactly one slash between them. Absolute URLs are left alone.</summary>
    private string? BuildImageUrl(string? image) => CombineUrl(configuration["ImageBaseUrl"], image);

    public async Task<PagedResult<SelectedItems>> GetOutstationLocationsBySearchAsync(
        LocationSearchRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var keyword = NormalizeKeyword(request.Keyword);
        var command = new CommandDefinition(
            commandText: "USP_GetOutstationLocationsBySearch",
            parameters: new
            {
                Keyword = keyword,
                request.CurrentPage,
                request.PageSize
            },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

       using var resultSets = await connection.QueryMultipleAsync(command);
        var rows = await resultSets.ReadAsync<OutstationLocation>();
        var pagination = await resultSets.ReadSingleOrDefaultAsync<PaginationMetadata>();
        var locations = rows
            .Where(row => !string.IsNullOrWhiteSpace(row.LocationName))
            .Select(row => new SelectedItems
            {
                Id = row.CityId,
                Value = row.LocationName!.Trim()
            })
            .DistinctBy(item => new { item.Id, item.Value })
            .ToList();

        return new PagedResult<SelectedItems>
        {
            Items = locations,
            CurrentPage = pagination?.CurrentPage ?? request.CurrentPage,
            PageSize = pagination?.PageSize ?? request.PageSize,
            TotalItems = pagination?.TotalRecords ?? locations.Count,
            TotalPages = pagination?.TotalPages ?? (locations.Count == 0 ? 0 : 1),
            Keyword = keyword
        };
    }

    public async Task<PagedResult<AvailableCabListing>> GetAvailableCabListingAsync(
        AvailableCabListingRequestDto request,
        decimal km,
        TripContext? trip = null,
        IReadOnlyList<YardDistance>? yardDistances = null,
        CancellationToken cancellationToken = default)
    {
        var keyword = NormalizeKeyword(request.Keyword);
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", request.VendorId, DbType.Int32);
        parameters.Add("FromDate", request.FromDate?.ToDateTime(TimeOnly.MinValue), DbType.Date);
        parameters.Add("ToDate", request.ToDate?.ToDateTime(TimeOnly.MinValue), DbType.Date);
        // Only sent with a pickup date and time, so a date-only request calls the procedure exactly as before.
        if (request.FromDate is { } pickupDate && request.PickupTime is { } pickupTime)
            parameters.Add("PickupDateTime", pickupDate.ToDateTime(pickupTime), DbType.DateTime2);
        parameters.Add("PickupPlaceId", request.PickupPlaceId?.Trim(), DbType.String, size: 300);
        parameters.Add("PickupLatitude", request.PickupLatitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("PickupLongitude", request.PickupLongitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("DropPlaceId", request.DropPlaceId?.Trim(), DbType.String, size: 300);
        parameters.Add("DropLatitude", request.DropLatitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("DropLongitude", request.DropLongitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("Km", km, DbType.Decimal, precision: 10, scale: 2);
        parameters.Add("VehicleType", ToCsv(request.VehicleType), DbType.String);
        parameters.Add("Seats", request.Seats, DbType.Int32);
        parameters.Add("Recommended", request.Recommended, DbType.Int32);
        parameters.Add("CurrentPage", request.CurrentPage, DbType.Int32);
        parameters.Add("PageSize", request.PageSize, DbType.Int32);
        parameters.Add("Keyword", keyword, DbType.String);

        // From appsettings.json (RazorpayPlatformPercentage); the procedure calculates PlatformAmount from it.
        parameters.Add("RazorpayPlatformPercentage", BookingSettings.RazorpayPlatformPercentage(configuration), DbType.Decimal, precision: 9, scale: 4);

        // Only sent when a vehicle is requested, so a request without it calls the procedure exactly as before.
        if (request.VehicleDetailsId.HasValue)
            parameters.Add("VehicleDetailsId", request.VehicleDetailsId, DbType.Int32);

        // Fuel type / AC filters are only sent when chosen, so a request without them calls the procedure exactly as before.
        if (request.FuelTypeId is > 0)
            parameters.Add("FuelTypeId", request.FuelTypeId, DbType.Int32);
        if (request.IsAC.HasValue)
            parameters.Add("IsAC", request.IsAC, DbType.Boolean);

        // The trip-mode parameters are only sent for a trip mode, so a request without one calls the procedure
        // exactly as before (and keeps working until the updated procedure is deployed).
        if (trip is not null)
        {
            parameters.Add("Mode", trip.Mode, DbType.AnsiString, size: 20);
            parameters.Add("RateAlgorithm", trip.RateAlgorithm, DbType.Int32);
            if (trip.Mode == TripModes.Airport)
            {
                parameters.Add("AirportTerminalId", trip.AirportTerminalId, DbType.Int32);
                parameters.Add("AirportDirection", trip.AirportDirection, DbType.AnsiString, size: 10);
            }
            // Only sent for a journey that arrives on a later day, so other requests call the procedure as before.
            if (trip.OvernightDays > 1)
                parameters.Add("OvernightDays", trip.OvernightDays, DbType.Int32);
        }

        // Trip modes price from the yard distances. Without a trip mode they are only there when a vendor restricts the pickup
        // distance (MaxPickupDistanceKm), which the procedure applies in every mode.
        if (trip is not null || yardDistances is not null)
            parameters.Add("YardDistances", BuildYardDistancesXml(yardDistances), DbType.Xml);

        // A selected package (Local, Oneway or RoundTrip): only then is LocalPackageId sent, so every other request calls
        // the procedure exactly as before. Local sends its Mode here (the city travels as the pickup); Oneway / RoundTrip
        // already sent theirs with the trip parameters above.
        // MultiCity (priced as a Oneway journey) opts out of the automatic package selection; sent only then.
        if (request.SkipPackageRate)
            parameters.Add("DisablePackage", true, DbType.Boolean);

        // MultiCity only: full yard-to-yard loop, no rate algorithm, each vehicle's own yard. Never sent for any other trip type.
        if (request.IsMultiCity)
            parameters.Add("IsMultiCity", true, DbType.Boolean);

        var packageMode = TripModes.Normalize(request.Mode);
        if (!request.SkipPackageRate && request.LocalPackageId.HasValue && packageMode is TripModes.Local or TripModes.Oneway or TripModes.RoundTrip)
        {
            if (packageMode == TripModes.Local)
                parameters.Add("Mode", TripModes.Local, DbType.AnsiString, size: 20);
            parameters.Add("LocalPackageId", request.LocalPackageId, DbType.Int32);
        }

        // Only sent when a vehicle is coming from a nearby drop-off, so other requests call the procedure as before.
        if (request.NearbyDrops is { Count: > 0 } drops)
            parameters.Add("NearbyDrops", BuildNearbyDropsXml(drops), DbType.Xml);

        // Travel-time check (ScheduleAvailability): only sent with a pickup date and time once the script is deployed.
        if (request.Schedule is { } schedule)
        {
            parameters.Add("ScheduleTravel", schedule.TravelXml, DbType.Xml);
            parameters.Add("TripEndDateTime", schedule.Trip.EndDateTime, DbType.DateTime2);
            parameters.Add("TripEndPlaceId", schedule.Trip.EndPlaceId?.Trim(), DbType.String, size: 300);
            parameters.Add("TripEndLatitude", schedule.Trip.EndLatitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("TripEndLongitude", schedule.Trip.EndLongitude, DbType.Decimal, precision: 9, scale: 6);
        }

        var command = new CommandDefinition(
            commandText: "USP_GetAvailableCabListing",
            parameters: parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        using var resultSets = await connection.QueryMultipleAsync(command);
        var rows = (await resultSets.ReadAsync<AvailableCabListing>()).AsList();
        var pagination = await resultSets.ReadSingleOrDefaultAsync<PaginationMetadata>();
        foreach (var row in rows)
        {
            row.VehicleImageURL = BuildImageUrl(row.VehicleImageURL);
            row.FuelTypeOptions = ParseFuelTypeOptions(row.FuelTypeOptionList);
            row.ACOptions = ParseAcOptions(row.ACOptionList);
            HidePackageUnlessApplied(row);
        }
        AvailableCabListing.ApplyLocalJourneyKm(rows, request.Mode, km);

        // Airport mode: third result set with the charge breakdown of the listed vehicles' brands.
        if (trip?.Mode == TripModes.Airport && !resultSets.IsConsumed)
        {
            var charges = (await resultSets.ReadAsync<AirportChargeRow>()).AsList();
            foreach (var row in rows)
                row.AirportChargeItems = charges
                    .Where(c => c.VendorId == row.VendorId && c.VehicleBrandId == row.VehicleBrandId)
                    .Select(c => new AirportChargeItem { ChargeName = c.ChargeName, Amount = c.Amount })
                    .ToList();
        }

        return new PagedResult<AvailableCabListing>
        {
            Items = rows,
            CurrentPage = pagination?.CurrentPage ?? request.CurrentPage,
            PageSize = pagination?.PageSize ?? request.PageSize,
            TotalItems = pagination?.TotalRecords ?? rows.Count,
            TotalPages = pagination?.TotalPages ?? (rows.Count == 0 ? 0 : 1),
            Keyword = keyword
        };
    }

    /// <summary>
    /// Oneway / RoundTrip listings carry a PackageStatus. Only 'Applied' means a package is the base fare; for every other
    /// status the package details are removed so the UI never shows a package that is not being charged (the procedure
    /// already returns them empty; this keeps older procedure versions from leaking them).
    /// </summary>
    internal static void HidePackageUnlessApplied(AvailableCabListing row)
    {
        if (row.PackageStatus is null || string.Equals(row.PackageStatus, "Applied", StringComparison.OrdinalIgnoreCase))
            return;

        row.LocalPackageId = null;
        row.PackageName = null;
        row.PackageHours = null;
        row.PackageKms = null;
        row.PackageRate = null;
    }

    private sealed class AirportChargeRow
    {
        public int VendorId { get; set; }
        public int VehicleBrandId { get; set; }
        public string ChargeName { get; set; } = string.Empty;
        public decimal Amount { get; set; }
    }

    /// <summary>'Id:Name|Id:Name' from the procedure (FuelTypeOptionList) to options; malformed parts are skipped.</summary>
    internal static List<SelectedItems> ParseFuelTypeOptions(string? list) =>
        (list ?? string.Empty)
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(p => p.Length == 2 && int.TryParse(p[0], out var id) && id > 0 && p[1].Length > 0)
            .Select(p => new SelectedItems { Id = int.Parse(p[0]), Value = p[1] })
            .DistinctBy(o => o.Id)
            .ToList();

    /// <summary>'1|0' from the procedure (ACOptionList) to options: 1 = AC, 0 = Non-AC, AC first.</summary>
    internal static List<SelectedItems> ParseAcOptions(string? list) =>
        (list ?? string.Empty)
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => v is "1" or "0")
            .Distinct()
            .OrderByDescending(v => v)
            .Select(v => new SelectedItems { Id = v == "1" ? 1 : 0, Value = v == "1" ? "AC" : "Non-AC" })
            .ToList();

    public async Task<IReadOnlyList<NearbyDrop>> GetNearbyDropsAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default)
    {
        if (request.FromDate is not { } date || request.PickupTime is not { } time)
            return [];

        var parameters = new DynamicParameters();
        parameters.Add("VendorId", request.VendorId, DbType.Int32);
        parameters.Add("PickupDateTime", date.ToDateTime(time), DbType.DateTime2);
        parameters.Add("PickupPlaceId", request.PickupPlaceId?.Trim(), DbType.String, size: 300);
        parameters.Add("PickupLatitude", request.PickupLatitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("PickupLongitude", request.PickupLongitude, DbType.Decimal, precision: 9, scale: 6);
        parameters.Add("VehicleDetailsId", request.VehicleDetailsId is > 0 ? request.VehicleDetailsId : null, DbType.Int32);

        try
        {
            return (await connection.QueryAsync<NearbyDrop>(new CommandDefinition(
                commandText: "USP_GetNearbyDropVehicles",
                parameters: parameters,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken))).AsList();
        }
        // 2812 = procedure not found: NearbyDropAutoSelection.sql is not deployed yet, so nothing is auto-selected.
        catch (SqlException ex) when (ex.Number == 2812)
        {
            return [];
        }
    }

    /// <summary>&lt;Drops&gt;&lt;Drop Id PriorDropTime DeadKm TripId BookingId/&gt;&lt;/Drops&gt;. An unknown value is left out.</summary>
    internal static string BuildNearbyDropsXml(IReadOnlyList<NearbyDrop> drops) =>
        new XElement("Drops", drops.Select(d =>
        {
            var drop = new XElement("Drop",
                new XAttribute("Id", d.VehicleDetailsId),
                new XAttribute("PriorDropTime", d.PriorDropTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)));
            if (d.DeadKm is { } km) drop.Add(new XAttribute("DeadKm", km));
            if (d.TripId is { } trip) drop.Add(new XAttribute("TripId", trip));
            if (d.BookingId is { } booking) drop.Add(new XAttribute("BookingId", booking));
            return drop;
        })).ToString(SaveOptions.DisableFormatting);

    /// <summary>&lt;Yards&gt;&lt;Yard Id ToPickupKm ToDropKm/&gt;&lt;/Yards&gt;. A distance that is not known is left out, never written as 0.</summary>
    internal static string BuildYardDistancesXml(IReadOnlyList<YardDistance>? yardDistances) =>
        new XElement("Yards", (yardDistances ?? []).Select(y =>
        {
            var yard = new XElement("Yard", new XAttribute("Id", y.YardId));
            if (y.ToPickupKm is { } toPickup) yard.Add(new XAttribute("ToPickupKm", toPickup));
            if (y.ToDropKm is { } toDrop) yard.Add(new XAttribute("ToDropKm", toDrop));
            if (y.NearDrop) yard.Add(new XAttribute("NearDrop", 1));
            return yard;
        })).ToString(SaveOptions.DisableFormatting);

    public async Task<IReadOnlyList<VendorYard>> GetVendorYardsAsync(int? vendorId, CancellationToken cancellationToken = default, bool onlyYardsWithVehicles = false)
    {
        var command = new CommandDefinition(
            commandText: "USP_GetVendorYards",
            parameters: new { VendorId = vendorId, OnlyYardsWithVehicles = onlyYardsWithVehicles },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return (await connection.QueryAsync<VendorYard>(command)).AsList();
    }

    public async Task<decimal?> GetReturnTripRatePercAsync(int vendorId, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            commandText: "USP_GetVendorReturnTripRatePerc",
            parameters: new { VendorId = vendorId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        return await connection.QuerySingleOrDefaultAsync<decimal?>(command);
    }

    public async Task<PagedResult<AirportTerminalItem>> GetAirportTerminalsAsync(
        int vendorId,
        PaginationRequest request,
        CancellationToken cancellationToken = default)
    {
        var keyword = NormalizeKeyword(request.Keyword);
        var command = new CommandDefinition(
            commandText: "USP_GetAirportTerminals",
            parameters: new { VendorId = vendorId, Keyword = keyword, request.CurrentPage, request.PageSize },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        using var resultSets = await connection.QueryMultipleAsync(command);
        var rows = (await resultSets.ReadAsync<AirportTerminal>())
            .Where(row => !string.IsNullOrWhiteSpace(row.AirportName))
            .Select(row => new AirportTerminalItem
            {
                Id = row.AirportTerminalId,
                Value = row.AirportName.Trim(),
                Latitude = row.Latitude,
                Longitude = row.Longitude,
                PlaceId = string.IsNullOrWhiteSpace(row.GooglePlaceId) ? null : row.GooglePlaceId.Trim()
            })
            .ToList();
        var pagination = await resultSets.ReadSingleOrDefaultAsync<PaginationMetadata>();

        return new PagedResult<AirportTerminalItem>
        {
            Items = rows,
            CurrentPage = pagination?.CurrentPage ?? request.CurrentPage,
            PageSize = pagination?.PageSize ?? request.PageSize,
            TotalItems = pagination?.TotalRecords ?? rows.Count,
            TotalPages = pagination?.TotalPages ?? (rows.Count == 0 ? 0 : 1),
            Keyword = keyword
        };
    }
}
