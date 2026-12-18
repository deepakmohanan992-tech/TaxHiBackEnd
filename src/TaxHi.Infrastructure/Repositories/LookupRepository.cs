using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class LookupRepository(IDbConnection connection) : ILookupRepository
{
    public async Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(
        int? vendorId = null,
        CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            commandText: "USP_GetVehicleTypes",
            parameters: VendorParameters(vendorId),
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        var rows = await connection.QueryAsync<VehicleType>(command);

        return rows
            .Select(row => new SelectedItems
            {
                Id = row.VehicleCategoryId,
                Value = row.VehicleCategoryName
            })
            .ToList();
    }

    public async Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(
        int? vendorId = null,
        CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            commandText: "USP_GetSeatingCapacity",
            parameters: VendorParameters(vendorId),
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        var rows = await connection.QueryAsync<SeatingCapacity>(command);

        return rows
            .Select(row => new SelectedItems
            {
                Id = row.CapacityId,
                Value = row.CapacityName
            })
            .ToList();
    }

    public async Task<IReadOnlyList<SelectedItems>> GetLocalPackagesAsync(
        int vendorId,
        CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);

        var command = new CommandDefinition(
            commandText: "USP_GetLocalPackages",
            parameters: parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        var rows = await connection.QueryAsync<LocalPackage>(command);

        return rows
            .Select(row => new SelectedItems
            {
                Id = row.LocalPackageId,
                Value = row.PackageName
            })
            .ToList();
    }

    public async Task<IReadOnlyList<VehicleCategoryOption>> GetVehicleCategoriesAsync(
        IReadOnlyCollection<int> vehicleCategoryIds,
        CancellationToken cancellationToken = default)
    {
        if (vehicleCategoryIds is null || vehicleCategoryIds.Count == 0)
            return [];

        // Same table and IsActive rule as USP_GetVehicleTypes / USP_GetSeatingCapacity. Dapper expands @Ids into a
        // parameterised IN list; the ids come from the listing procedure (one row per vendor and category), so it stays short.
        var command = new CommandDefinition(
            commandText: """
                SELECT VC.VehicleCategoryId, VC.VehicleCategoryName, VC.SeatingCapacity
                FROM dbo.TransportVehicleCategory VC
                WHERE VC.IsActive = 1
                  AND VC.VehicleCategoryId IN @Ids;
                """,
            parameters: new { Ids = vehicleCategoryIds.Distinct().ToArray() },
            commandType: CommandType.Text,
            cancellationToken: cancellationToken);

        return (await connection.QueryAsync<VehicleCategoryOption>(command)).AsList();
    }

    public async Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default)
    {
        // Active FuelTypeMaster rows (Id = FuelTypeId, Value = FuelTypeName); see database/USP_GetFuelTypes.sql.
        var command = new CommandDefinition(
            commandText: "USP_GetFuelTypes",
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        return (await connection.QueryAsync<SelectedItems>(command)).AsList();
    }

    public async Task<VendorDetails?> GetVendorAsync(int vendorId, CancellationToken cancellationToken = default)
    {
        // VendorId, VendorName, LogFileName; see database/USP_GetVendorName.sql.
        var command = new CommandDefinition(
            commandText: "USP_GetVendorName",
            parameters: VendorParameters(vendorId),
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        return await connection.QuerySingleOrDefaultAsync<VendorDetails>(command);
    }

    // @VendorId is sent only when the request carries one, so calls without a vendor
    // reach the stored procedure exactly as they did before the parameter existed.
    private static DynamicParameters? VendorParameters(int? vendorId)
    {
        if (vendorId is null)
            return null;

        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);
        return parameters;
    }
}
