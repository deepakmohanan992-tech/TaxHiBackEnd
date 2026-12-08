using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Common;

/// <summary>Best-effort read of booking packages for responses: a package problem never fails the response it decorates.</summary>
public static class BookingPackageLookup
{
    public static async Task<IReadOnlyDictionary<long, BookingPackageDto>> TryGetAsync(
        IBookingPackageRepository? repository, IReadOnlyCollection<long> bookingIds, ILogger logger, CancellationToken cancellationToken)
    {
        if (repository is null || bookingIds.Count == 0)
            return new Dictionary<long, BookingPackageDto>();

        try
        {
            return await repository.GetBookingPackagesAsync(bookingIds, cancellationToken);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not read the packages of {Count} booking(s) (SQL error {Number}).", bookingIds.Count, ex.Number);
            return new Dictionary<long, BookingPackageDto>();
        }
    }
}
