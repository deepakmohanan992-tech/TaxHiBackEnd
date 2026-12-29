using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Authentication;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>Email-only registration and login, for users without an Indian mobile number.</summary>
public sealed partial class AuthenticationService
{
    private const string EmailLoginPurpose = "EmailLogin";

    public async Task<CommonResponse<object>> SendEmailOtpAsync(SendEmailOtpRequest request, CancellationToken cancellationToken = default)
    {
        //if (!settings.EmailOnlyLoginEnabled)
        //    return ResponseFactory.Failure<object>(StatusCodes.Status404NotFound, DisabledMessage, "EMAIL_LOGIN_DISABLED");
        if (!TryNormalizeEmail(request.Email, out var email))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, InvalidEmailMessage, "INVALID_EMAIL");

        var key = EmailOnlyAccount.KeyFor(email);
        var recent = await emailUsers.GetRecentOtpSendCountAsync(key, EmailLoginPurpose, 60, cancellationToken);
        if (recent.SendCount >= settings.EmailOtpMaxSendsPerHour)
            return ResponseFactory.Failure<object>(StatusCodes.Status429TooManyRequests, "Too many OTP requests for this email. Please try again later.", "OTP_RESEND_LIMIT", recent.RetryAfterSeconds);

        var otp = OtpService.CreateNumericCode(6);
        var result = await repository.CreateOtpAsync(key, EmailLoginPurpose, TokenHelper.Hash(otp, settings.JwtSigningKey),
            DateTime.Now.AddMinutes(settings.OtpExpiryMinutes), settings.OtpMaxAttempts, settings.OtpResendCooldownSeconds, cancellationToken);
        if (!result.Accepted)
            return ResponseFactory.Failure<object>(StatusCodes.Status429TooManyRequests, "OTP resend is temporarily unavailable.", "OTP_RATE_LIMITED", result.RetryAfterSeconds);

        if (!await emailOtpSender.SendAsync(email, EmailLoginPurpose, otp, cancellationToken))
            return ResponseFactory.Failure<object>(StatusCodes.Status502BadGateway, "We could not send the OTP right now. Please try again shortly.", "OTP_SEND_FAILED", settings.OtpResendCooldownSeconds);

        // The same answer whether or not an account exists: that is only revealed to whoever holds the code.
        return ResponseFactory.Success<object>(
            new { result.Expires, ResendAfterSeconds = settings.OtpResendCooldownSeconds, ResponseCode = "OTP_SENT_SUCCESS" },
            "OTP sent to your email.");
    }

    public async Task<CommonResponse<object>> VerifyEmailOtpAsync(VerifyEmailOtpRequest request, CancellationToken cancellationToken = default)
    {
        //if (!settings.EmailOnlyLoginEnabled)
        //    return ResponseFactory.Failure<object>(StatusCodes.Status404NotFound, DisabledMessage, "EMAIL_LOGIN_DISABLED");
        if (!TryNormalizeEmail(request.Email, out var email))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, InvalidEmailMessage, "INVALID_EMAIL");
        var otp = request.Otp?.Trim() ?? string.Empty;
        if (otp.Length != 6 || !otp.All(char.IsAsciiDigit))
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "The OTP you entered is invalid.", "INVALID_OTP");

        var key = EmailOnlyAccount.KeyFor(email);
        if (!VerificationsInProgress.TryAdd(key, 0))
            return ResponseFactory.Failure<object>(StatusCodes.Status409Conflict, "An OTP verification is already in progress.", "OTP_VERIFICATION_IN_PROGRESS");

        try
        {
            var verification = await repository.VerifyOtpAsync(key, EmailLoginPurpose, TokenHelper.Hash(otp, settings.JwtSigningKey), cancellationToken);
            if (!verification.Success)
            {
                var failure = VerificationFailure(verification.FailureCode);
                return ResponseFactory.Failure<object>(failure.StatusCode, failure.Message, failure.ErrorCode!);
            }

            var user = await emailUsers.FindByEmailAsync(email, cancellationToken);
            return user is null
                ? ResponseFactory.Success<object>(new { RegistrationRequired = true, RegistrationToken = CreateRegistrationToken(email), Email = email }, "Email verified.")
                : ResponseFactory.Success<object>(await IssueTokensAsync(user, cancellationToken), "Authentication successful.");
        }
        finally
        {
            VerificationsInProgress.TryRemove(key, out _);
        }
    }

    public async Task<CommonResponse<TokenResponseDto>> RegisterEmailUserAsync(RegisterEmailUserRequest request, int? vendorId, CancellationToken cancellationToken = default)
    {
        //if (!settings.EmailOnlyLoginEnabled)
        //    return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status404NotFound, DisabledMessage, "EMAIL_LOGIN_DISABLED");
        if (ReadRegistrationToken(request.RegistrationToken) is not { } email)
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status401Unauthorized, "Your email verification has expired. Please request a new OTP.", "REGISTRATION_EXPIRED");
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200)
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "Please enter your name (max 200 characters).", "INVALID_NAME");
        if (!TryNormalizeContactPhone(request.PhoneNumber, out var phone))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status400BadRequest, "Enter the phone number with its country code, e.g. +1 415 555 0123.", "INVALID_PHONE");
        if (phone is not null && await IsPhoneTakenAsync(phone, email, cancellationToken))
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status409Conflict, PhoneInUse, "PHONE_NUMBER_IN_USE");

        UserInfoDto? user;
        try
        {
            user = await emailUsers.RegisterOrGetAsync(EmailOnlyAccount.KeyFor(email), email, name, phone, vendorId is > 0 ? vendorId : null, cancellationToken);
        }
        // Someone else saved the same number between the check above and the insert.
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status409Conflict, PhoneInUse, "PHONE_NUMBER_IN_USE");
        }

        return user is null
            ? ResponseFactory.Failure<TokenResponseDto>(StatusCodes.Status403Forbidden, "This account is disabled.", "ACCOUNT_DISABLED")
            : ResponseFactory.Success(await IssueTokensAsync(user, cancellationToken), "Authentication successful.");
    }

    // A separate audience, so this proof of email ownership is never accepted as an access token.
    private string RegistrationAudience => settings.JwtAudience + ".email-registration";

    private SymmetricSecurityKey SigningKey => new(Encoding.UTF8.GetBytes(settings.JwtSigningKey));

    private string CreateRegistrationToken(string email) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: settings.JwtIssuer,
            audience: RegistrationAudience,
            claims: [new Claim(JwtRegisteredClaimNames.Email, email)],
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)));

    /// <summary>The verified email, or null when the token is missing, altered or expired.</summary>
    private string? ReadRegistrationToken(string? token)
    {
        try
        {
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(token, new TokenValidationParameters
            {
                ValidIssuer = settings.JwtIssuer,
                ValidAudience = RegistrationAudience,
                IssuerSigningKey = SigningKey,
                ClockSkew = TimeSpan.FromSeconds(30)
            }, out _);
            return principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value;
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Account settings of an email-only user: name and optional contact number. The email is the sign-in identity and stays.</summary>
    private async Task<CommonResponse<UserInfoDto>> UpdateEmailOnlyAccountAsync(UpdateAccountSettingsRequest request, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || !TryNormalizeContactPhone(request.PhoneNumber, out var phone))
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status400BadRequest, "A valid Name and (optional) international PhoneNumber are required.", "INVALID_ACCOUNT_SETTINGS_REQUEST");

        var current = await repository.GetAuthUserDetailsAsync(request.Id, null, cancellationToken);
        if (current?.Email is not { Length: > 0 } email)
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status404NotFound, "User was not found.", "USER_NOT_FOUND");
        if (!string.IsNullOrWhiteSpace(request.Email) && !string.Equals(request.Email.Trim(), email, StringComparison.OrdinalIgnoreCase))
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status409Conflict, "The sign-in email of this account cannot be changed.", "EMAIL_CHANGE_NOT_ALLOWED");

        if (phone is not null && await IsPhoneTakenAsync(phone, email, cancellationToken))
            return ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status409Conflict, PhoneInUse, "PHONE_NUMBER_IN_USE");

        var vendorId = request.VendorId is > 0 and <= int.MaxValue ? (int?)request.VendorId : null;
        // A blank phone here means "remove it": the no-phone key goes back into MobileNumber.
        var key = EmailOnlyAccount.KeyFor(email);
        var user = await emailUsers.RegisterOrGetAsync(key, email, name, phone ?? key, vendorId, cancellationToken);
        return user is null
            ? ResponseFactory.Failure<UserInfoDto>(StatusCodes.Status404NotFound, "User was not found.", "USER_NOT_FOUND")
            : ResponseFactory.Success(await ForClientAsync(user, cancellationToken), "Account settings updated successfully.");
    }

    private const string PhoneInUse = "This phone number is already used by another account.";

    /// <summary>MobileNumber is unique: true when another account than this email's own already has the number.</summary>
    private async Task<bool> IsPhoneTakenAsync(string phone, string email, CancellationToken cancellationToken)
    {
        var owner = await repository.GetAuthUserDetailsAsync(null, phone, cancellationToken);
        return owner is not null
            && !(string.Equals(owner.Email, email, StringComparison.OrdinalIgnoreCase)
                 && await emailUsers.IsEmailOnlyAsync(owner.UserId, cancellationToken));
    }

    /// <summary>Marks an email-only user for the client. The placeholder account key never leaves the API.</summary>
    private async Task<UserInfoDto> ForClientAsync(UserInfoDto user, CancellationToken cancellationToken)
    {
        if (user.AuthChannel != EmailOnlyAccount.AuthChannel && !await emailUsers.IsEmailOnlyAsync(user.UserId, cancellationToken))
            return user;
        return new UserInfoDto
        {
            UserId = user.UserId,
            MobileNumber = EmailOnlyAccount.IsKey(user.MobileNumber) ? string.Empty : user.MobileNumber,
            Name = user.Name,
            Email = user.Email,
            VendorId = user.VendorId,
            AuthChannel = EmailOnlyAccount.AuthChannel
        };
    }

    private const string DisabledMessage = "Email sign-in is not available.";
    private const string InvalidEmailMessage = "Please enter a valid email address.";

    private static bool TryNormalizeEmail(string? value, out string email)
    {
        email = EmailOnlyAccount.NormalizeEmail(value ?? string.Empty);
        return email.Length <= 320 && EmailPattern().IsMatch(email)
            && MailAddress.TryCreate(email, out var address) && address.Address == email;
    }

    /// <summary>
    /// Blank is allowed (null). Otherwise '+' and a non-Indian country code, a space, then the number. Returned in the
    /// format of the +91 rows ("+1 4155550123"): one space after the code, no other separators, 20 characters at most.
    /// </summary>
    private static bool TryNormalizeContactPhone(string? value, out string? phone)
    {
        phone = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var match = InternationalPhonePattern().Match(value.Trim());
        if (!match.Success) return false;
        var code = match.Groups["code"].Value;
        var number = new string(match.Groups["number"].Value.Where(char.IsAsciiDigit).ToArray());
        // +91 numbers belong to the SMS login: storing an unverified one would claim that person's sign-in.
        if ($"{code}{number}".StartsWith("+91", StringComparison.Ordinal)) return false;
        if (code.Length - 1 + number.Length is < 7 or > 15 || code.Length + 1 + number.Length > 20) return false;
        phone = $"{code} {number}";
        return true;
    }

    [GeneratedRegex(@"^[^\s@,;<>]+@[^\s@,;<>]+\.[^\s@,;<>]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^(?<code>\+[1-9][0-9]{0,3}) +(?<number>\(?[0-9][0-9 ()-]*)$")]
    private static partial Regex InternationalPhonePattern();
}
