using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingLegRepository(IDbConnection connection) : IBookingLegRepository
{
    public async Task SaveLegsAsync(long bookingId, IReadOnlyList<MultiCityLegDto> legs, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", (int)bookingId, DbType.Int32);
        parameters.Add("Legs", BuildLegsXml(legs), DbType.Xml);

        // The procedure replaces the legs inside its own transaction.
        await connection.ExecuteAsync(new CommandDefinition(
            "USP_SaveBookingLegs",
            parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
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
