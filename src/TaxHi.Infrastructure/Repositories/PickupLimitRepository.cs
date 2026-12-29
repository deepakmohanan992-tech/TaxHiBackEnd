using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class PickupLimitRepository(IDbConnection connection) : IPickupLimitRepository
{
    public async Task<VehiclePickupLimit?> GetVehiclePickupLimitAsync(int vehicleDetailsId, CancellationToken cancellationToken = default) =>
        await connection.QuerySingleOrDefaultAsync<VehiclePickupLimit>(new CommandDefinition(
            "USP_GetVehiclePickupLimit", new { VehicleDetailsId = vehicleDetailsId },
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
}
