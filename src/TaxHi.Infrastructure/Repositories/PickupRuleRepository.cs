using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class PickupRuleRepository(IDbConnection connection) : IPickupRuleRepository
{
    public async Task<IReadOnlyList<PickupRule>> GetActiveRulesAsync(int vendorId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);
        var rows = await connection.QueryAsync<PickupRule>(new CommandDefinition(
            "USP_GetPickupRules", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        return rows.ToList();
    }
}
