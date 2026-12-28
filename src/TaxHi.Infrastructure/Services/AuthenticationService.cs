using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

public sealed partial class AuthenticationService(
    IAuthenticationRepository repository,
    IEmailUserRepository emailUsers,
    IEmailOtpSender emailOtpSender,
    IOtpNotifier otpNotifier,
    IOptions<AuthenticationOptions> options) : IAuthenticationService
{
    private readonly AuthenticationOptions settings = options.Value;

    public async Task<CommonResponse<object>> SendOtpAsync(SendOtpRequest request, CancellationToken cancellationToken = default)
    {
        if (!MobileNumberHelper.IsValidMobile(request.MobileNumber) || !string.Equals(request.Purpose?.Trim(), "Login", StringComparison.OrdinalIgnoreCase))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "A valid mobile number and purpose are required.", "INVALID_OTP_REQUEST");

        var otp = OtpService.CreateNumericCode(6);
        var result = await repository.CreateOtpAsync(
            MobileNumberHelper.NormalizeMobile(request.MobileNumber), "Login", TokenHelper.Hash(otp, settings.JwtSigningKey),
            DateTime.Now.AddMinutes(settings.OtpExpiryMinutes), settings.OtpMaxAttempts,
            settings.OtpResendCooldownSeconds, cancellationToken);

        if (!result.Accepted)
            return ResponseFactory.Failure<object>(StatusCodes.Status429TooManyRequests, "OTP resend is temporarily unavailable.", "OTP_RATE_LIMITED", result.RetryAfterSeconds);

        // The OTP record (and its cooldown) is already saved; if the provider refuses the SMS the user must wait out the cooldown before resending.
        var submitted = await otpNotifier.SendAsync(MobileNumberHelper.NormalizeMobile(request.MobileNumber), "Login", otp, cancellationToken);
        if (!submitted)
            return ResponseFactory.Failure<object>(StatusCodes.Status502BadGateway, "We could not send the OTP right now. Please try again shortly.", "OTP_SEND_FAILED", settings.OtpResendCooldownSeconds);

        return ResponseFactory.Success<object>(new { Expires = result.Expires, ResponseCode = "OTP_SENT_SUCCESS" }, "OTP sent successfully.");
    }

    // Verifications currently running, keyed by mobile number. The stored procedure already serialises attempts per OTP
    // (UPDLOCK), so this only turns a double-submit into a clear response instead of a confusing "no active OTP" result.
    private static readonly ConcurrentDictionary<string, byte> VerificationsInProgress = new();

    public async Task<CommonResponse<TokenResponseDto>> VerifyOtpAsync(VerifyOtpRequest request, int? vendorId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Otp))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "Please enter the OTP.", "OTP_REQUIRED");

        if (!MobileNumberHelper.IsValidMobile(request.MobileNumber) || !string.Equals(request.Purpose?.Trim(), "Login", StringComparison.OrdinalIgnoreCase))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "A valid mobile number and OTP are required.", "INVALID_OTP_REQUEST");

        var otp = request.Otp.Trim();
        // A malformed code can never match, so reject it without touching the stored attempt counter.
        if (otp.Length != 6 || !otp.All(char.IsAsciiDigit))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "The OTP you entered is invalid.", "INVALID_OTP");

        var mobile = MobileNumberHelper.NormalizeMobile(request.MobileNumber);
        if (!VerificationsInProgress.TryAdd(mobile, 0))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status409Conflict, "An OTP verification is already in progress.", "OTP_VERIFICATION_IN_PROGRESS");

        try
        {
            var verification = await repository.VerifyOtpAsync(mobile, "Login", TokenHelper.Hash(otp, settings.JwtSigningKey), cancellationToken);
            if (!verification.Success)
                return VerificationFailure(verification.FailureCode);

            var user = await repository.RegisterOrGetUserAsync(mobile, vendorId is > 0 ? vendorId : null, cancellationToken);
            return ResponseFactory.Success(await IssueTokensAsync(user, cancellationToken), "Authentication successful.");
        }
        finally
        {
            VerificationsInProgress.TryRemove(mobile, out _);
        }
    }

    private static CommonResponse<TokenResponseDto> VerificationFailure(string failureCode) => failureCode switch
    {
        "OTP_MAX_ATTEMPTS" => ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status429TooManyRequests, "Maximum OTP attempts exceeded. Please request a new OTP.", "MAX_ATTEMPTS_EXCEEDED"),
        // No active OTP means it expired, was replaced by a resend, or was already used: in every case the user needs a new one.
        "OTP_EXPIRED" or "OTP_NOT_FOUND" => ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status401Unauthorized, "The OTP has expired. Please request a new OTP.", "OTP_EXPIRED"),
        _ => ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status401Unauthorized, "The OTP you entered is incorrect.", "INVALID_OTP")
    };

    public async Task<CommonResponse<SessionContextResponse>> GetSessionContextAsync(long? userId, CancellationToken cancellationToken = default)
    {
        if (userId is null or <= 0)
            return ResponseFactory.Success(new SessionContextResponse(), "Session context retrieved successfully.");

        var user = await repository.GetUserByIdAsync(userId.Value, cancellationToken);
        if (user is null)
            return ResponseFactory.Success(new SessionContextResponse(), "Session context retrieved successfully.");

        return ResponseFactory.Success(new SessionContextResponse
        {
            UserType = "Registered",
            UserId = user.UserId,
            // Email-only accounts have no mobile number; their stored key is not one.
            MobileNumber = EmailOnlyAccount.IsKey(user.MobileNumber) ? string.Empty : user.MobileNumber,
            IsGuest = false,
            // The vendor the account was created under (null when usp_GetUserById does not return it), so the
            // client can tell whether this session belongs to the vendor it is showing.
            VendorId = user.VendorId
        }, "Session context retrieved successfully.");
    }

    public async Task<CommonResponse<UserInfoDto>> GetUserDetailsAsync(long? authenticatedUserId, long? userId, string? mobileNumber, CancellationToken cancellationToken = default)
    {
        if (authenticatedUserId is null or <= 0)
            return ResponseFactory.Failure<UserInfoDto>(401, "Authentication is required.", "UNAUTHORIZED");

        var hasMobile = !string.IsNullOrWhiteSpace(mobileNumber);
        if (userId <= 0 || (hasMobile && !MobileNumberHelper.IsValidMobile(mobileNumber!)))
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status400BadRequest, "A valid userId or mobileNumber is required.", "INVALID_USER_DETAILS_REQUEST");

        var lookupUserId = userId ?? (hasMobile ? null : authenticatedUserId);
        var user = await repository.GetAuthUserDetailsAsync(lookupUserId, hasMobile ? MobileNumberHelper.NormalizeMobile(mobileNumber!) : null, cancellationToken);

        // Callers may only read their own record; other users' records are reported as not found.
        if (user is null || user.UserId != authenticatedUserId)
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status404NotFound, "User was not found.", "USER_NOT_FOUND");

        return ResponseFactory.Success(await ForClientAsync(user, cancellationToken), "User details retrieved successfully.");
    }

    public async Task<CommonResponse<UserInfoDto>> UpdateAccountSettingsAsync(long? authenticatedUserId, UpdateAccountSettingsRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Id > 0 && authenticatedUserId == request.Id
            && await emailUsers.IsEmailOnlyAsync(request.Id, cancellationToken))
            return await UpdateEmailOnlyAccountAsync(request, cancellationToken);

        var name = request.Name?.Trim();
        var email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();

        if (request.Id <= 0 || string.IsNullOrWhiteSpace(name) || name.Length > 200
            || !MobileNumberHelper.IsValidMobile(request.PhoneNumber)
            || (email is not null && (email.Length > 320 || !MailAddress.TryCreate(email, out _))))
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status400BadRequest, "A valid Id, Name, PhoneNumber and (optional) Email are required.", "INVALID_ACCOUNT_SETTINGS_REQUEST");

        if (authenticatedUserId != request.Id)
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status403Forbidden, "You can only update your own account.", "ACCOUNT_ACCESS_DENIED");

        if (await repository.GetUserByIdAsync(request.Id, cancellationToken) is null)
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status404NotFound, "User was not found.", "USER_NOT_FOUND");

        var vendorId = request.VendorId is > 0 and <= int.MaxValue ? (int?)request.VendorId : null;
        var user = await repository.UpdateUserAsync(request.Id, MobileNumberHelper.NormalizeMobile(request.PhoneNumber), name, email, vendorId, cancellationToken);
        if (user is null)
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status409Conflict, "The phone number is already in use by another account.", "PHONE_NUMBER_IN_USE");

        return ResponseFactory.Success(user, "Account settings updated successfully.");
    }

    public async Task<CommonResponse<TokenResponseDto>> RefreshTokenAsync(RefreshTokenRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "Refresh token is required.", "REFRESH_TOKEN_REQUIRED");

        var tokenHash = TokenHelper.Hash(request.RefreshToken, settings.JwtSigningKey);
        var user = await repository.ValidateRefreshTokenAsync(tokenHash, cancellationToken);
        if (user is null)
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status401Unauthorized, "Refresh token is invalid or expired.", "INVALID_REFRESH_TOKEN");

        await repository.RevokeRefreshTokenAsync(tokenHash, cancellationToken);
        return ResponseFactory.Success(await IssueTokensAsync(new UserInfoDto
        {
            UserId = user.UserId,
            MobileNumber = user.MobileNumber,
            Name = user.Name,
            Email = user.Email
        }, cancellationToken), "Token refreshed successfully.");
    }

    public async Task<CommonResponse<object>> LogoutAsync(RevokeTokenRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "Refresh token is required.", "REFRESH_TOKEN_REQUIRED");

        var tokenHash = TokenHelper.Hash(request.RefreshToken, settings.JwtSigningKey);
        var status = await repository.GetRefreshTokenStatusAsync(tokenHash, cancellationToken);
        if (status is null)
            return ResponseFactory.Failure<object>(StatusCodes.Status401Unauthorized, "Refresh token was not found.", "INVALID_REFRESH_TOKEN");
        if (status.IsRevoked)
            return ResponseFactory.Failure<object>(StatusCodes.Status401Unauthorized, "Refresh token has already been revoked.", "REFRESH_TOKEN_REVOKED");
        if (status.IsExpired)
            return ResponseFactory.Failure<object>(StatusCodes.Status401Unauthorized, "Refresh token has expired.", "REFRESH_TOKEN_EXPIRED");

        await repository.RevokeRefreshTokenAsync(tokenHash, cancellationToken);
        return ResponseFactory.Success<object>(null, "Logged out successfully.");
    }

    public async Task<CommonResponse<object>> RevokeTokenAsync(RevokeTokenRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "Refresh token is required.", "REFRESH_TOKEN_REQUIRED");

        await repository.RevokeRefreshTokenAsync(TokenHelper.Hash(request.RefreshToken, settings.JwtSigningKey), cancellationToken);
        return ResponseFactory.Success<object>(null, "Token revoked successfully.");
    }

    public async Task<CommonResponse<object>> SendGuestCancellationOtpAsync(GuestCancellationOtpRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.BookingReference) || !MobileNumberHelper.IsValidMobile(request.MobileNumber))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "Booking reference and a valid mobile number are required.", "INVALID_GUEST_REQUEST");

        var booking = await repository.GetGuestBookingAsync(request.BookingReference.Trim(), MobileNumberHelper.NormalizeMobile(request.MobileNumber), cancellationToken);
        if (booking is null)
            return ResponseFactory.Failure<object>(StatusCodes.Status404NotFound, "Booking was not found.", "BOOKING_NOT_FOUND");
        if (booking.Status is "Cancelled" or "Completed")
            return ResponseFactory.Failure<object>(StatusCodes.Status409Conflict, "This booking cannot be cancelled.", "BOOKING_NOT_CANCELLABLE");

        var otp = OtpService.CreateNumericCode(6);
        var purpose = AuthConstants.GuestPurpose(request.BookingReference);
        var result = await repository.CreateOtpAsync(MobileNumberHelper.NormalizeMobile(request.MobileNumber), purpose, TokenHelper.Hash(otp, settings.JwtSigningKey),
            DateTime.Now.AddMinutes(settings.OtpExpiryMinutes), settings.OtpMaxAttempts,
            settings.OtpResendCooldownSeconds, cancellationToken);
        if (!result.Accepted)
            return ResponseFactory.Failure<object>(StatusCodes.Status429TooManyRequests, "OTP resend is temporarily unavailable.", "OTP_RATE_LIMITED", result.RetryAfterSeconds);

        if (!await otpNotifier.SendAsync(MobileNumberHelper.NormalizeMobile(request.MobileNumber), purpose, otp, cancellationToken))
            return ResponseFactory.Failure<object>(StatusCodes.Status502BadGateway, "We could not send the OTP right now. Please try again shortly.", "OTP_SEND_FAILED", settings.OtpResendCooldownSeconds);
        return ResponseFactory.Success<object>(new { Expires = result.Expires }, "Cancellation OTP sent successfully.");
    }

    public async Task<CommonResponse<object>> VerifyGuestCancellationOtpAsync(VerifyGuestCancellationOtpRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.BookingReference) || !MobileNumberHelper.IsValidMobile(request.MobileNumber) || request.Otp.Length != 6 || !request.Otp.All(char.IsDigit))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "Booking reference, mobile number, and OTP are required.", "INVALID_GUEST_REQUEST");

        var cancellation = await repository.CancelGuestBookingWithOtpAsync(
            request.BookingReference.Trim(),
            MobileNumberHelper.NormalizeMobile(request.MobileNumber),
            AuthConstants.GuestPurpose(request.BookingReference),
            TokenHelper.Hash(request.Otp, settings.JwtSigningKey),
            cancellationToken);
        if (!cancellation.Success)
        {
            var statusCode = cancellation.FailureCode switch
            {
                "BOOKING_NOT_FOUND" => 404,
                "BOOKING_NOT_CANCELLABLE" => 409,
                _ => 401
            };
            return ResponseFactory.Failure<object>(statusCode, "The OTP is invalid, expired, or the booking cannot be cancelled.", cancellation.FailureCode);
        }

        return ResponseFactory.Success<object>(new { request.BookingReference, Status = "Cancelled" }, "Guest booking cancelled successfully.");
    }

    public async Task<CommonResponse<GuestBookingAccessDto>> ValidateGuestBookingAccessAsync(ValidateGuestBookingAccessRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.BookingReference) || string.IsNullOrWhiteSpace(request.AccessToken))
            return ResponseFactory.Failure<GuestBookingAccessDto>(StatusCodes.Status400BadRequest, "Booking reference and access token are required.", "INVALID_GUEST_ACCESS_REQUEST");

        var valid = await repository.ValidateBookingAccessTokenAsync(request.BookingReference.Trim(), TokenHelper.Hash(request.AccessToken, settings.JwtSigningKey), cancellationToken);
        if (!valid)
            return ResponseFactory.Failure<GuestBookingAccessDto>(StatusCodes.Status401Unauthorized, "Booking access token is invalid or expired.", "INVALID_BOOKING_ACCESS_TOKEN");

        var booking = await repository.GetGuestBookingAsync(request.BookingReference.Trim(), string.Empty, cancellationToken);
        if (booking is null)
            return ResponseFactory.Failure<GuestBookingAccessDto>(StatusCodes.Status404NotFound, "Booking was not found.", "BOOKING_NOT_FOUND");

        return ResponseFactory.Success(new GuestBookingAccessDto { BookingReference = booking.BookingReference, BookingDate = booking.BookingDate, Status = booking.Status }, "Booking access validated.");
    }

    private async Task<TokenResponseDto> IssueTokensAsync(UserInfoDto user, CancellationToken cancellationToken)
    {
        var now = DateTime.Now;
        var expires = now.AddMinutes(settings.AccessTokenMinutes);
        var client = await ForClientAsync(user, cancellationToken);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.UserId.ToString())
        };

        if (client.AuthChannel is null)
            claims.Add(new Claim(ClaimTypes.MobilePhone, user.MobileNumber));

        if (!string.IsNullOrWhiteSpace(user.Email))
            claims.Add(new Claim(JwtRegisteredClaimNames.Email, user.Email));

        var accessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: settings.JwtIssuer,
            audience: settings.JwtAudience,
            claims: claims,
            notBefore: now,
            expires: expires,
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.JwtSigningKey)), SecurityAlgorithms.HmacSha256)));
        var refreshToken = TokenHelper.CreateOpaqueToken();
        await repository.SaveRefreshTokenAsync(user.UserId, TokenHelper.Hash(refreshToken, settings.JwtSigningKey), now.AddDays(settings.RefreshTokenDays), cancellationToken);
        return new TokenResponseDto { AccessToken = accessToken, RefreshToken = refreshToken, AccessTokenExpires = expires, User = client };
    }

}
