namespace TaxHi.Application.Models.Authentication;

public class SendEmailOtpRequest
{
    public string Email { get; set; } = string.Empty;
}

public sealed class VerifyEmailOtpRequest : SendEmailOtpRequest
{
    public string Otp { get; set; } = string.Empty;
}

/// <summary>Completes a new user's registration after their email was verified.</summary>
public sealed class RegisterEmailUserRequest
{
    /// <summary>Returned by email/verifyOTP; it carries the verified email, so the client cannot choose another.</summary>
    public string RegistrationToken { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>Optional international number with country code. Never used for OTPs or messages.</summary>
    public string? PhoneNumber { get; set; }
}

public sealed class OtpSendCount
{
    public int SendCount { get; init; }
    public int RetryAfterSeconds { get; init; }
}
