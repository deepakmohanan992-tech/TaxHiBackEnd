using Dapper;
using Microsoft.Extensions.Logging;
using System.Data;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Repositories;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Repositories;

public sealed class AuthenticationRepository(IDbConnection connection) : IAuthenticationRepository
{
    // Not wrapped in a client transaction: USP_CreateOTP owns its transaction and, on the cooldown path, runs
    // ROLLBACK and then still returns a result row. Inside an outer transaction that path would fail with
    // error 266 instead of returning "not accepted", so the procedure's own BEGIN/COMMIT/ROLLBACK stays in charge.
    public async Task<OtpCreateResult> CreateOtpAsync(
        string mobileNumber,
        string purpose,
        string otpHash,
        DateTime expires,
        int maxAttempts,
        int cooldownSeconds,
        CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_CreateOTP",
            new { MobileNumber = mobileNumber, Purpose = purpose, OtpHash = otpHash, Expires = expires, MaxAttempts = maxAttempts, CooldownSeconds = cooldownSeconds },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleAsync<OtpCreateResult>(command);
    }

    public async Task<OtpVerificationResult> VerifyOtpAsync(
        string mobileNumber,
        string purpose,
        string otpHash,
        CancellationToken cancellationToken = default)
    {
        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleAsync<OtpVerificationResult>(new CommandDefinition(
                "USP_VerifyOTP",
                new { MobileNumber = mobileNumber, Purpose = purpose, OtpHash = otpHash },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<UserInfoDto> RegisterOrGetUserAsync(string mobileNumber, int? vendorId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("MobileNumber", mobileNumber);
        parameters.Add("VendorId", vendorId, DbType.Int32);
        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleAsync<UserInfoDto>(new CommandDefinition(
                "USP_RegisterOrGetUser",
                parameters,
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<UserInfoDto?> UpdateUserAsync(long userId, string mobileNumber, string name, string? email, int? vendorId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("MobileNumber", mobileNumber);
        parameters.Add("VendorId", vendorId, DbType.Int32);
        parameters.Add("Name", string.IsNullOrWhiteSpace(name) ? null : name.Trim(), DbType.String, size: 200);
        parameters.Add("Email", string.IsNullOrWhiteSpace(email) ? null : email.Trim(), DbType.String, size: 320);
        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleOrDefaultAsync<UserInfoDto>(new CommandDefinition(
                "USP_RegisterOrGetUser",
                parameters,
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<UserInfoDto?> GetAuthUserDetailsAsync(long? userId, string? mobileNumber, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_GetAuthUserDetails",
            new { UserId = userId, MobileNumber = mobileNumber },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<UserInfoDto>(command);
    }

    public async Task<UserInfoDto?> GetUserByIdAsync(
        long userId,
        CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "usp_GetUserById",
            new { UserId = userId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        return await connection.QuerySingleOrDefaultAsync<UserInfoDto>(command);
    }

    public async Task SaveRefreshTokenAsync(long userId, string tokenHash, DateTime expires, CancellationToken cancellationToken = default)
    {
        await connection.ExecuteInTransactionAsync(transaction =>
            connection.ExecuteAsync(new CommandDefinition(
                "USP_SaveRefreshToken",
                new { UserId = userId, TokenHash = tokenHash, Expires = expires },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<RefreshTokenRecord?> ValidateRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_ValidateRefreshToken",
            new { TokenHash = tokenHash },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<RefreshTokenRecord>(command);
    }

    public async Task<RefreshTokenStatus?> GetRefreshTokenStatusAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_GetRefreshTokenStatus",
            new { TokenHash = tokenHash },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<RefreshTokenStatus>(command);
    }

    public async Task RevokeRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await connection.ExecuteInTransactionAsync(transaction =>
            connection.ExecuteAsync(new CommandDefinition(
                "USP_RevokeRefreshToken",
                new { TokenHash = tokenHash },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<GuestBookingRecord?> GetGuestBookingAsync(string bookingReference, string mobileNumber, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_GetGuestBookingByReference",
            new { BookingReference = bookingReference, MobileNumber = string.IsNullOrWhiteSpace(mobileNumber) ? null : mobileNumber },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<GuestBookingRecord>(command);
    }

    public async Task SaveBookingAccessTokenAsync(long bookingId, string tokenHash, DateTime expires, CancellationToken cancellationToken = default)
    {
        await connection.ExecuteInTransactionAsync(transaction =>
            connection.ExecuteAsync(new CommandDefinition(
                "USP_CreateBookingAccessToken",
                new { BookingId = bookingId, TokenHash = tokenHash, Expires = expires },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<bool> ValidateBookingAccessTokenAsync(string bookingReference, string tokenHash, CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_ValidateBookingAccessToken",
            new { BookingReference = bookingReference, TokenHash = tokenHash },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(command);
    }

    // Not wrapped in a client transaction: USP_CancelGuestBookingWithOTP owns its transaction and runs ROLLBACK
    // before returning its OTP_NOT_FOUND / OTP_EXPIRED / BOOKING_NOT_FOUND ... result rows. Inside an outer
    // transaction those paths would fail with error 266, so the procedure keeps managing its own rollback.
    public async Task<GuestCancellationResult> CancelGuestBookingWithOtpAsync(
        string bookingReference,
        string mobileNumber,
        string purpose,
        string otpHash,
        CancellationToken cancellationToken = default)
    {
        var command = new CommandDefinition(
            "USP_CancelGuestBookingWithOTP",
            new
            {
                BookingReference = bookingReference,
                MobileNumber = mobileNumber,
                Purpose = purpose,
                OtpHash = otpHash
            },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);
        return await connection.QuerySingleAsync<GuestCancellationResult>(command);
    }
}
