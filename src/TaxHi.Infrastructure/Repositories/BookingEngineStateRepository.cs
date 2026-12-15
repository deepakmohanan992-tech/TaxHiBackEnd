using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingEngineStateRepository(IDbConnection connection) : IBookingEngineStateRepository
{
    public async Task<IReadOnlyList<BookingEngineState>> GetByVendorAsync(int vendorId, bool activeOnly, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);
        parameters.Add("ActiveOnly", activeOnly, DbType.Boolean);
        var rows = await connection.QueryAsync<BookingEngineState>(new CommandDefinition(
            "USP_GetBookingEngineStates", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        return rows.ToList();
    }
}
