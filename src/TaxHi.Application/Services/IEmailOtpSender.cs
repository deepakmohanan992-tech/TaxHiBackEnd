namespace TaxHi.Application.Services;

public interface IEmailOtpSender
{
    /// <summary>True when the mail server accepted the message. Never throws for a delivery failure and never logs the code.</summary>
    Task<bool> SendAsync(string email, string purpose, string otp, CancellationToken cancellationToken = default);
}
