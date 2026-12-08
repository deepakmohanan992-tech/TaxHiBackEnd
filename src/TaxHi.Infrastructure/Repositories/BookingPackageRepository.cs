using System.Data;
using Dapper;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingPackageRepository(IDbConnection connection) : IBookingPackageRepository
{
    public async Task<LocalPackageRate?> GetLocalPackageRateAsync(
        int vendorId, int vehicleCategoryId, int localPackageId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);
        parameters.Add("VehicleCategoryId", vehicleCategoryId, DbType.Int32);
        parameters.Add("LocalPackageId", localPackageId, DbType.Int32);

        return await connection.QuerySingleOrDefaultAsync<LocalPackageRate>(new CommandDefinition(
            "USP_GetLocalPackageRate", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task SaveBookingPackageAsync(long bookingId, BookingPackageDto package, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", (int)bookingId, DbType.Int32);
        parameters.Add("LocalPackageId", package.LocalPackageId, DbType.Int32);

        await connection.ExecuteAsync(new CommandDefinition(
            "USP_SaveBookingLocalPackage", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyDictionary<long, BookingPackageDto>> GetBookingPackagesAsync(
        IReadOnlyCollection<long> bookingIds, CancellationToken cancellationToken = default)
    {
        if (bookingIds.Count == 0)
            return new Dictionary<long, BookingPackageDto>();

        var parameters = new DynamicParameters();
        parameters.Add("BookingIds", string.Join(',', bookingIds.Distinct()), DbType.AnsiString);

        var rows = await connection.QueryAsync<BookingPackageRow>(new CommandDefinition(
            "USP_GetBookingLocalPackages", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

        return rows.ToDictionary(r => r.BookingId, r => r.ToDto());
    }
}
