using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

[ApiController]
[Route("api/Authentication")]
public sealed class AuthenticationController(IAuthenticationService authenticationService, IBookingService bookingService, IUserContext userContext) : ControllerBase
{
    [AllowAnonymous]
    [EnableRateLimiting("otp")]
    [HttpPost("sendOTP")]
    public Task<ActionResult<CommonResponse<object>>> SendOtp([FromBody] SendOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.SendOtpAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpPost("verifyOTP")]
    public Task<ActionResult<CommonResponse<TokenResponseDto>>> VerifyOtp([FromBody] VerifyOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.VerifyOtpAsync(request, userContext.VendorId, cancellationToken)); // vendor comes from the request context, never the payload

    [AllowAnonymous]
    [EnableRateLimiting("otp")]
    [HttpPost("email/sendOTP")]
    public Task<ActionResult<CommonResponse<object>>> SendEmailOtp([FromBody] SendEmailOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.SendEmailOtpAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpPost("email/verifyOTP")]
    public Task<ActionResult<CommonResponse<object>>> VerifyEmailOtp([FromBody] VerifyEmailOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.VerifyEmailOtpAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpPost("email/register")]
    public Task<ActionResult<CommonResponse<TokenResponseDto>>> RegisterEmailUser([FromBody] RegisterEmailUserRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.RegisterEmailUserAsync(request, userContext.VendorId, cancellationToken));

    [AllowAnonymous]
    [HttpPost("refreshToken")]
    public Task<ActionResult<CommonResponse<TokenResponseDto>>> RefreshToken([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.RefreshTokenAsync(request, cancellationToken));

    [Authorize]
    [HttpPost("revokeToken")]
    public Task<ActionResult<CommonResponse<object>>> RevokeToken([FromBody] RevokeTokenRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.RevokeTokenAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpPost("/api/auth/logout")]
    public Task<ActionResult<CommonResponse<object>>> Logout([FromBody] RevokeTokenRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.LogoutAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpGet("/api/auth/context")]
    public Task<ActionResult<CommonResponse<SessionContextResponse>>> GetSessionContext(CancellationToken cancellationToken)
    {
        var subject = User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var userId = long.TryParse(subject, out var parsedUserId) ? parsedUserId : (long?)null;

        return Execute(authenticationService.GetSessionContextAsync(userId, cancellationToken));
    }

    [Authorize]
    [HttpGet("userDetails")]
    public Task<ActionResult<CommonResponse<UserInfoDto>>> GetUserDetails([FromQuery] long? userId, [FromQuery] string? mobileNumber, CancellationToken cancellationToken)
    {
        var subject = User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var authenticatedUserId = long.TryParse(subject, out var parsedUserId) ? parsedUserId : (long?)null;

        return Execute(authenticationService.GetUserDetailsAsync(authenticatedUserId, userId, mobileNumber, cancellationToken));
    }

    [Authorize]
    [HttpPut("updateAccountSettings")]
    public Task<ActionResult<CommonResponse<UserInfoDto>>> UpdateAccountSettings([FromBody] UpdateAccountSettingsRequest request, CancellationToken cancellationToken)
    {
        var subject = User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var userId = long.TryParse(subject, out var parsedUserId) ? parsedUserId : (long?)null;
        request.VendorId = userContext.VendorId ?? 0;

        return Execute(authenticationService.UpdateAccountSettingsAsync(userId, request, cancellationToken));
    }

    [AllowAnonymous]
    [EnableRateLimiting("otp")]
    [HttpPost("sendGuestCancellationOTP")]
    public Task<ActionResult<CommonResponse<object>>> SendGuestCancellationOtp([FromBody] GuestCancellationOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.SendGuestCancellationOtpAsync(request, cancellationToken));

    // Registered users: step 1 of cancelling a booking. Sends the OTP to the account's mobile and returns it masked.
    // Step 2 is POST api/Booking/CancelBooking, which verifies the OTP before cancelling.
    [Authorize]
    [EnableRateLimiting("otp")]
    [HttpPost("sendCancellationOTP")]
    public Task<ActionResult<CommonResponse<object>>> SendCancellationOtp([FromBody] SendCancellationOtpRequest request, CancellationToken cancellationToken)
    {
        var userId = int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var id) ? id : 0;
        return Execute(bookingService.SendCancellationOtpAsync(request, userId, cancellationToken));
    }

    [AllowAnonymous]
    [HttpPost("verifyGuestCancellationOTP")]
    public Task<ActionResult<CommonResponse<object>>> VerifyGuestCancellationOtp([FromBody] VerifyGuestCancellationOtpRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.VerifyGuestCancellationOtpAsync(request, cancellationToken));

    [AllowAnonymous]
    [HttpPost("validateGuestBookingAccess")]
    public Task<ActionResult<CommonResponse<GuestBookingAccessDto>>> ValidateGuestBookingAccess([FromBody] ValidateGuestBookingAccessRequest request, CancellationToken cancellationToken) =>
        Execute(authenticationService.ValidateGuestBookingAccessAsync(request, cancellationToken));

    private async Task<ActionResult<CommonResponse<T>>> Execute<T>(Task<CommonResponse<T>> operation)
    {
        var response = await operation;
        return StatusCode(response.StatusCode, response);
    }
}
