using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Services;

/// <summary>OTP email through the same BookingEmail:Smtp* account as the booking emails.</summary>
public sealed class SmtpEmailOtpSender(
    IConfiguration configuration,
    IOptions<AuthenticationOptions> options,
    ILogger<SmtpEmailOtpSender> logger) : IEmailOtpSender
{
    public async Task<bool> SendAsync(string email, string purpose, string otp, CancellationToken cancellationToken = default)
    {
        string? Cfg(string key) => configuration[$"BookingEmail:{key}"] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var user = Cfg("SmtpServerUserName");
        var password = Cfg("SmtpServerPassword");
        if (user is null || password is null)
        {
            logger.LogError("OTP email not sent: BookingEmail:SmtpServerUserName / SmtpServerPassword are not configured.");
            return false;
        }

        try
        {
            var brand = Cfg("BrandName") ?? "TaxHi";
            var action = purpose.StartsWith("BookingCancellation", StringComparison.Ordinal) ? "booking cancellation" : "sign-in";
            using var message = new MailMessage
            {
                From = new MailAddress(Cfg("SmtpFromEmail") ?? user, brand),
                Subject = $"Your {brand} {action} code",
                SubjectEncoding = Encoding.UTF8,
                BodyEncoding = Encoding.UTF8,
                IsBodyHtml = false,
                Body = $"Your {brand} {action} OTP is {otp}.\n\nIt is valid for {options.Value.OtpExpiryMinutes} minutes. " +
                       $"Please do not share it with anyone.\n\n{EmailOnlyAccount.Notice}"
            };
            message.To.Add(new MailAddress(email));
            using var client = new SmtpClient(Cfg("SmtpHost") ?? "smtp.gmail.com", int.TryParse(Cfg("SmtpPort"), out var port) ? port : 587)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(user, password),
                Timeout = (int)ApiSettings.HttpTimeout(configuration, "BookingEmail").TotalMilliseconds
            };
            await client.SendMailAsync(message, cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "OTP email could not be sent to {Recipient}.", EmailOnlyAccount.MaskEmail(email));
            return false;
        }
    }
}
