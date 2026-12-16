using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingLegRepository(IDbConnection connection) : IBookingLegRepository
{
    public async Task SaveLegsAsync(long bookingId, IReadOnlyList<MultiCityLegDto> legs, MultiCityBookingDto? summary = null, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", (int)bookingId, DbType.Int32);
        parameters.Add("Legs", BuildLegsXml(legs), DbType.Xml);

        // The km / yard summary is only sent when known, so the procedure stores NULL for anything missing.
        if (summary is not null)
        {
            parameters.Add("TotalCalculatedKm", summary.TotalCalculatedKm, DbType.Decimal, precision: 10, scale: 2);
            parameters.Add("CustomerJourneyKm", summary.CustomerJourneyKm, DbType.Decimal, precision: 10, scale: 2);
            parameters.Add("YardId", summary.YardId, DbType.Int32);
            parameters.Add("YardToPickupKm", summary.YardToPickupKm, DbType.Decimal, precision: 10, scale: 2);
            parameters.Add("YardReturnKm", summary.YardReturnKm, DbType.Decimal, precision: 10, scale: 2);
        }

        // The procedure replaces the legs inside its own transaction.
        await connection.ExecuteAsync(new CommandDefinition(
            "USP_SaveBookingLegs",
            parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyDictionary<long, MultiCityBookingDto>> GetBookingLegsAsync(
        IReadOnlyCollection<long> bookingIds, CancellationToken cancellationToken = default)
    {
        if (bookingIds.Count == 0)
            return new Dictionary<long, MultiCityBookingDto>();

        var parameters = new DynamicParameters();
        parameters.Add("BookingIds", string.Join(',', bookingIds.Distinct()), DbType.AnsiString);

        using var resultSets = await connection.QueryMultipleAsync(new CommandDefinition(
            "USP_GetBookingLegs", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        var summaries = (await resultSets.ReadAsync<SummaryRow>()).AsList();
        List<LegRow> legs = resultSets.IsConsumed ? [] : (await resultSets.ReadAsync<LegRow>()).AsList();

        return Map(summaries, legs);
    }

    public static Dictionary<long, MultiCityBookingDto> Map(IEnumerable<SummaryRow> summaries, IEnumerable<LegRow> legs)
    {
        var legsByBooking = legs
            .GroupBy(l => l.BookingId)
            .ToDictionary(g => g.Key, g => g.OrderBy(l => l.LegNumber).Select(l => l.ToDto()).ToList());

        return summaries.ToDictionary(s => s.BookingId, s => new MultiCityBookingDto
        {
            LegCount = s.LegCount,
            TotalCalculatedKm = s.TotalCalculatedKm,
            CustomerJourneyKm = s.CustomerJourneyKm,
            YardId = s.YardId,
            YardToPickupKm = s.YardToPickupKm,
            YardReturnKm = s.YardReturnKm,
            Legs = legsByBooking.TryGetValue(s.BookingId, out var bookingLegs) ? bookingLegs : []
        });
    }

    public sealed class SummaryRow
    {
        public long BookingId { get; set; }
        public int LegCount { get; set; }
        public decimal? TotalCalculatedKm { get; set; }
        public decimal? CustomerJourneyKm { get; set; }
        public int? YardId { get; set; }
        public decimal? YardToPickupKm { get; set; }
        public decimal? YardReturnKm { get; set; }
    }

    public sealed class LegRow
    {
        public long BookingId { get; set; }
        public int LegNumber { get; set; }
        public string? PickupCity { get; set; }
        public string? PickupPlaceId { get; set; }
        public decimal? PickupLatitude { get; set; }
        public decimal? PickupLongitude { get; set; }
        public string? DropCity { get; set; }
        public string? DropPlaceId { get; set; }
        public decimal? DropLatitude { get; set; }
        public decimal? DropLongitude { get; set; }
        public DateTime PickupDate { get; set; }
        public TimeSpan? PickupTime { get; set; }
        public decimal? DistanceKm { get; set; }

        public MultiCityLegDto ToDto() => new()
        {
            PickupCity = PickupCity,
            PickupPlaceId = PickupPlaceId,
            PickupLatitude = PickupLatitude,
            PickupLongitude = PickupLongitude,
            DropoffCity = DropCity,
            DropPlaceId = DropPlaceId,
            DropLatitude = DropLatitude,
            DropLongitude = DropLongitude,
            PickupDate = DateOnly.FromDateTime(PickupDate),
            PickupTime = PickupTime is { } time ? TimeOnly.FromTimeSpan(time) : null,
            DistanceKm = DistanceKm
        };
    }

    public static string BuildLegsXml(IReadOnlyList<MultiCityLegDto> legs)
    {
        static string Num(decimal value) => value.ToString(CultureInfo.InvariantCulture);

        var root = new XElement("Legs");
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var element = new XElement("Leg",
                new XElement("LegNumber", i + 1),
                new XElement("PickupCity", leg.PickupCity!.Trim()),
                new XElement("DropCity", leg.DropoffCity!.Trim()),
                new XElement("PickupDate", leg.PickupDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

            if (!string.IsNullOrWhiteSpace(leg.PickupPlaceId)) element.Add(new XElement("PickupPlaceId", leg.PickupPlaceId.Trim()));
            if (leg.PickupLatitude.HasValue) element.Add(new XElement("PickupLatitude", Num(leg.PickupLatitude.Value)));
            if (leg.PickupLongitude.HasValue) element.Add(new XElement("PickupLongitude", Num(leg.PickupLongitude.Value)));
            if (!string.IsNullOrWhiteSpace(leg.DropPlaceId)) element.Add(new XElement("DropPlaceId", leg.DropPlaceId.Trim()));
            if (leg.DropLatitude.HasValue) element.Add(new XElement("DropLatitude", Num(leg.DropLatitude.Value)));
            if (leg.DropLongitude.HasValue) element.Add(new XElement("DropLongitude", Num(leg.DropLongitude.Value)));
            // Only Leg 1 has a pickup time.
            if (i == 0 && leg.PickupTime.HasValue) element.Add(new XElement("PickupTime", leg.PickupTime.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
            if (leg.DistanceKm.HasValue) element.Add(new XElement("DistanceKm", Num(leg.DistanceKm.Value)));

            root.Add(element);
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }
}
