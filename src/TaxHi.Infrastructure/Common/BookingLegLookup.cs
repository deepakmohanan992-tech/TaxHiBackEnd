using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Common;

/// <summary>Best-effort read of MultiCity booking legs for responses: a legs problem never fails the response it decorates.</summary>
public static class BookingLegLookup
{
    public static async Task<IReadOnlyDictionary<long, MultiCityBookingDto>> TryGetAsync(
        IBookingLegRepository? repository, IReadOnlyCollection<long> bookingIds, ILogger logger, CancellationToken cancellationToken)
    {
        if (repository is null || bookingIds.Count == 0)
            return new Dictionary<long, MultiCityBookingDto>();

        try
        {
            return await repository.GetBookingLegsAsync(bookingIds, cancellationToken);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not read the MultiCity legs of {Count} booking(s) (SQL error {Number}).", bookingIds.Count, ex.Number);
            return new Dictionary<long, MultiCityBookingDto>();
        }
    }
}
