using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class EmailUserRepository(IDbConnection connection) : IEmailUserRepository
{
    public async Task<UserInfoDto?> RegisterOrGetAsync(string accountKey, string email, string name, string? phoneNumber, int? vendorId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("AccountKey", accountKey);
        parameters.Add("Email", email, DbType.String, size: 320);
        parameters.Add("Name", name, DbType.String, size: 200);
        parameters.Add("PhoneNumber", phoneNumber, DbType.String, size: 20);
        parameters.Add("VendorId", vendorId, DbType.Int32);
        return await connection.QuerySingleOrDefaultAsync<UserInfoDto>(new CommandDefinition(
            "USP_RegisterOrGetEmailUser", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task<UserInfoDto?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("Email", email, DbType.String, size: 320);
        return await connection.QuerySingleOrDefaultAsync<UserInfoDto>(new CommandDefinition(
            "USP_GetEmailUser", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task<bool> IsEmailOnlyAsync(long userId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                "USP_GetUserAuthChannel", new { UserId = userId },
                commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken)) == EmailOnlyAccount.AuthChannel;
        }
        // 2812: procedure not found, i.e. database/EmailOnlyUsers.sql has not been run, so no email-only account exists.
        catch (SqlException ex) when (ex.Number == 2812)
        {
            return false;
        }
    }

    public async Task<OtpSendCount> GetRecentOtpSendCountAsync(string accountKey, string purpose, int windowMinutes, CancellationToken cancellationToken = default) =>
        await connection.QuerySingleAsync<OtpSendCount>(new CommandDefinition(
            "USP_GetRecentOTPSendCount",
            new { MobileNumber = accountKey, Purpose = purpose, WindowMinutes = windowMinutes },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
}
