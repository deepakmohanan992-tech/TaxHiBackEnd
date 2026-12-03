namespace TaxHi.Application.Services;

public interface IOtpNotifier
{
    /// <summary>Submits the OTP to the SMS provider. Returns true when the provider accepted it (or SMS is deliberately disabled), false when submission failed.</summary>
    Task<bool> SendAsync(string mobileNumber, string purpose, string otp, CancellationToken cancellationToken = default);
}
