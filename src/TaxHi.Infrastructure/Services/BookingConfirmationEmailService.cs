using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Template;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Sends the booking confirmation through the vendor's Gmail account. Everything it needs (vendor SMTP
/// credentials, user and vendor ids) is read from the database by booking id, so it works outside an HTTP
/// session. It never throws: failures go to the application log.
/// </summary>
public sealed class BookingConfirmationEmailService(
    IBookingEmailRepository repository,
    IBookingInvoiceService invoiceService,
    IBookingConfirmationSmsService smsService,
    IBookingConfirmationWhatsAppService whatsAppService,
    IVendorBookingWhatsAppService vendorWhatsAppService,
    IConfiguration configuration,
    ILogger<BookingConfirmationEmailService> logger,
    IBookingCancellationWhatsAppService? cancellationWhatsAppService = null,
    IBookingCancellationSmsService? cancellationSmsService = null,
    IEmailUserRepository? emailUsers = null) : IBookingConfirmationEmailService
{

    /// <summary>Same vendor Gmail identity, branding and CC rule as the confirmation; no invoice attachment.</summary>
    public async Task SendBookingCancellationAsync(
        long bookingId, long userId, BookingCancellationEmailInfo info, CancellationToken cancellationToken = default)
    {
        BookingConfirmationEmailDto? details = null;
        var whatsApp = Task.CompletedTask;
        var sms = Task.CompletedTask;
        try
        {
            details = await repository.GetConfirmationEmailDetailsAsync(bookingId, userId, cancellationToken);
            if (details is null)
            {
                logger.LogWarning("Cancellation email skipped: booking {BookingId} not found for user {UserId}.", bookingId, userId);
                return;
            }

            // Started before the email checks, so a missing email address or SMTP setup does not block the WhatsApp message or SMS.
            // Email-only users get neither.
            if (!await IsEmailOnlyAsync(userId, cancellationToken))
            {
                whatsApp = SendCancellationWhatsAppAsync(details, cancellationToken);
                sms = SendCancellationSmsAsync(details, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(details.CustomerEmail))
                throw new InvalidOperationException("The booking has no customer email address.");
            if (!HasCredentials(details))
                throw new InvalidOperationException("No SMTP credentials are configured (BookingEmail:SmtpServerUserName / SmtpServerPassword).");

            var branding = LoadBranding(details);
            // The assistance line shows this booking's vendor contact email; the configured helpline email is the fallback.
            if (SplitAddresses(details.ContactPersonEmail).FirstOrDefault() is { } vendorEmail)
                branding = branding with { HelplineEmail = vendorEmail };
            using var message = new MailMessage
            {
                From = new MailAddress(FromEmail(details), string.IsNullOrWhiteSpace(details.VendorName) ? branding.BrandName : details.VendorName.Trim()),
                Subject = BookingCancellationEmailTemplate.BuildSubject(details),
                SubjectEncoding = Encoding.UTF8,
                BodyEncoding = Encoding.UTF8,
                IsBodyHtml = true,
                Body = BookingCancellationEmailTemplate.BuildBody(details, info, branding)
            };
            message.To.Add(new MailAddress(details.CustomerEmail.Trim()));
            // Vendor staff plus the accounts team, who pay the refund manually. Duplicates are dropped.
            var accounts = AccountsTeamEmails();
            if (accounts.Count == 0 && info.RefundAmount > 0)
                logger.LogWarning("No accounts team email is configured (BookingEmail:AccountEmail); the manual refund for booking {BookingNo} will not reach accounts.", details.BookingNo);

            foreach (var cc in new[] { details.ReservationStaffEmail, details.ContactPersonEmail }
                         .SelectMany(SplitAddresses)
                         .Concat(accounts)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!string.Equals(cc, details.CustomerEmail.Trim(), StringComparison.OrdinalIgnoreCase))
                    message.CC.Add(new MailAddress(cc));
            }

            await SendAsync(message, details, cancellationToken);
            logger.LogInformation("Booking {BookingNo}: cancellation email sent to {Recipient}.", details.BookingNo, details.CustomerEmail);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking cancellation email failed for booking {BookingId}.", bookingId);
        }

        await Task.WhenAll(whatsApp, sms);
    }

    /// <summary>The "booking cancelled" SMS. It never throws, so it cannot affect the other notifications or the cancellation.</summary>
    private async Task SendCancellationSmsAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        if (cancellationSmsService is null) return;
        try
        {
            await cancellationSmsService.SendBookingCancelledAsync(d, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking cancellation SMS step failed for booking {BookingId}.", d.BookingId);
        }
    }

    /// <summary>The "booking cancelled" WhatsApp message. It never throws, so it cannot affect the email or the cancellation.</summary>
    private async Task SendCancellationWhatsAppAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        if (cancellationWhatsAppService is null) return;
        try
        {
            await cancellationWhatsAppService.SendBookingCancelledAsync(d, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking cancellation WhatsApp step failed for booking {BookingId}.", d.BookingId);
        }
    }

    /// <summary>
    /// Sends the customer and the vendor confirmation. The two sends are independent: each has its own
    /// try/catch and duplicate guard, so one failing never stops the other.
    /// </summary>
    public async Task SendBookingConfirmationAsync(long bookingId, long userId, CancellationToken cancellationToken = default)
    {
        BookingConfirmationEmailDto? details;
        try
        {
            details = await repository.GetConfirmationEmailDetailsAsync(bookingId, userId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking confirmation email failed for booking {BookingId}.", bookingId);
            return;
        }

        if (details is null)
        {
            logger.LogWarning("Confirmation email skipped: booking {BookingId} not found for user {UserId}.", bookingId, userId);
            return;
        }

        // Email-only users are contacted by email alone; the vendor's messages are unaffected.
        var emailOnly = await IsEmailOnlyAsync(userId, cancellationToken);

        await Task.WhenAll(
            SendOnceAsync(details, "customer", SendCustomerAsync, cancellationToken),
            SendOnceAsync(details, "vendor", SendVendorAsync, cancellationToken),
            emailOnly ? Task.CompletedTask : SendSmsOnceAsync(details, cancellationToken),
            emailOnly ? Task.CompletedTask : SendWhatsAppOnceAsync(details, cancellationToken),
            SendVendorWhatsAppOnceAsync(details, cancellationToken));
    }

    /// <summary>False when it cannot be determined, so mobile users keep their messages.</summary>
    private async Task<bool> IsEmailOnlyAsync(long userId, CancellationToken cancellationToken)
    {
        if (emailUsers is null) return false;
        try
        {
            return await emailUsers.IsEmailOnlyAsync(userId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read the communication channel of user {UserId}.", userId);
            return false;
        }
    }

    /// <summary>
    /// Runs one confirmation send at most once per booking: an in-process claim stops concurrent duplicates
    /// (webhook + verify racing; in memory only, so it resets on restart). A failed send releases the claim.
    /// </summary>
    private async Task SendOnceAsync(
        BookingConfirmationEmailDto d, string kind,
        Func<BookingConfirmationEmailDto, CancellationToken, Task<string>> send, CancellationToken cancellationToken)
    {
        var key = $"{d.BookingId}:{kind}";
        if (!ClaimedSends.TryAdd(key, 0))
        {
            logger.LogInformation("The {Kind} confirmation email for booking {BookingNo} is already sent or in progress; skipping.", kind, d.BookingNo);
            return;
        }

        var keep = false;
        try
        {
            var recipient = await send(d, cancellationToken);
            keep = true;
            logger.LogInformation("Booking {BookingNo}: {Kind} confirmation email sent to {Recipient}.", d.BookingNo, kind, recipient);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking {Kind} confirmation email failed for booking {BookingId}.", kind, d.BookingId);
        }
        finally
        {
            if (!keep) ClaimedSends.TryRemove(key, out _);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ClaimedSends = new();

    /// <summary>
    /// The "booking confirmed" SMS. This method only runs from SendBookingConfirmationAsync, i.e. after the payment moved the booking to Confirmed
    /// (never for draft, failed, cancelled or already-processed bookings). Same once-per-booking claim as the emails; a failed or skipped
    /// send releases it. It never throws, so it cannot affect the emails or the booking.
    /// </summary>
    private async Task SendSmsOnceAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        var key = $"{d.BookingId}:sms";
        if (!ClaimedSends.TryAdd(key, 0))
        {
            logger.LogInformation("The confirmation SMS for booking {BookingNo} is already sent or in progress; skipping.", d.BookingNo);
            return;
        }

        var sent = false;
        try
        {
            sent = await smsService.SendBookingConfirmedAsync(d, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking confirmation SMS step failed for booking {BookingId}.", d.BookingId);
        }
        finally
        {
            if (!sent) ClaimedSends.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The "booking confirmed" WhatsApp message. Like the SMS it only runs from SendBookingConfirmationAsync (after the booking became Confirmed),
    /// is claimed once per booking, releases the claim when it fails or is skipped, and never throws.
    /// </summary>
    private async Task SendWhatsAppOnceAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        var key = $"{d.BookingId}:whatsapp";
        if (!ClaimedSends.TryAdd(key, 0))
        {
            logger.LogInformation("The confirmation WhatsApp message for booking {BookingNo} is already sent or in progress; skipping.", d.BookingNo);
            return;
        }

        var sent = false;
        try
        {
            sent = await whatsAppService.SendBookingConfirmedAsync(d, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Booking confirmation WhatsApp step failed for booking {BookingId}.", d.BookingId);
        }
        finally
        {
            if (!sent) ClaimedSends.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The vendor's "new booking confirmed" WhatsApp message. Same rules as the customer one: it only runs from SendBookingConfirmationAsync
    /// (after the booking became Confirmed), is claimed once per booking so a retried confirmation cannot send it twice, releases the claim when
    /// it fails or is skipped, and never throws, so it cannot affect the booking or the other notifications.
    /// </summary>
    private async Task SendVendorWhatsAppOnceAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        var key = $"{d.BookingId}:vendorwhatsapp";
        if (!ClaimedSends.TryAdd(key, 0))
        {
            logger.LogInformation("The vendor WhatsApp message for booking {BookingNo} is already sent or in progress; skipping.", d.BookingNo);
            return;
        }

        var sent = false;
        try
        {
            sent = await vendorWhatsAppService.SendBookingConfirmedAsync(d, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Vendor booking WhatsApp step failed for booking {BookingId}.", d.BookingId);
        }
        finally
        {
            if (!sent) ClaimedSends.TryRemove(key, out _);
        }
    }

    private async Task<string> SendCustomerAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(d.CustomerEmail))
            throw new InvalidOperationException("The booking has no customer email address.");
        RequireCredentials(d);

        var branding = LoadBranding(d);
        using var message = BuildCustomerMessage(d, branding);
        await SendAsync(message, d, cancellationToken);
        return d.CustomerEmail.Trim();
    }

    private async Task<string> SendVendorAsync(BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        // The vendor's registered email; reservation staff is the fallback when no contact person is set.
        var to = SplitAddresses(d.ContactPersonEmail).ToList();
        if (to.Count == 0) to = SplitAddresses(d.ReservationStaffEmail).ToList();
        if (to.Count == 0)
            throw new InvalidOperationException($"Vendor {d.VendorId} has no registered email address.");
        RequireCredentials(d);

        var branding = LoadBranding(d);
        using var message = new MailMessage
        {
            From = new MailAddress(FromEmail(d), string.IsNullOrWhiteSpace(d.VendorName) ? branding.BrandName : d.VendorName.Trim()),
            Subject = BookingVendorConfirmationEmailTemplate.BuildSubject(d),
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = true,
            Body = BookingVendorConfirmationEmailTemplate.BuildBody(d, branding)
        };
        foreach (var address in to) message.To.Add(new MailAddress(address));
        AddAccountCc(message);

        var pdfPath = invoiceService.ResolveExistingInvoicePath(BookingInvoiceService.VendorInvoiceFileName(d.BookingNo));
        if (pdfPath is null)
        {
            // Invoices generated before the vendor statement existed: rebuild once, then re-check.
            await invoiceService.EnsureInvoiceAsync(d.BookingId, d.UserId, d.BookingNo, regenerate: true, cancellationToken: CancellationToken.None);
            pdfPath = invoiceService.ResolveExistingInvoicePath(BookingInvoiceService.VendorInvoiceFileName(d.BookingNo));
        }

        if (pdfPath is null)
            logger.LogWarning("Vendor invoice PDF not found for booking {BookingId}; sending the vendor email without it.", d.BookingId);
        else
            message.Attachments.Add(new Attachment(pdfPath, MediaTypeNames.Application.Pdf) { Name = $"{SafeFileName(d.BookingNo)}-vendor.pdf" });

        await SendAsync(message, d, cancellationToken);
        return string.Join(", ", to);
    }

    // SMTP account: BookingEmail:SmtpServerUserName / SmtpServerPassword / SmtpFromEmail from appsettings.json.
    // The vendor's own Gmail credentials (when stored) are only a fallback for keys left empty.
    private string? Cfg(string key) => configuration[$"BookingEmail:{key}"] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    private string SmtpUserName(BookingConfirmationEmailDto d) => Cfg("SmtpServerUserName") ?? d.GmailUserName!.Trim();

    private string SmtpPassword(BookingConfirmationEmailDto d) => Cfg("SmtpServerPassword") ?? d.GmailAppPassword!.Trim();

    /// <summary>The From address: SmtpFromEmail, else the SMTP user name (which falls back to the vendor Gmail address).</summary>
    private string FromEmail(BookingConfirmationEmailDto d) => Cfg("SmtpFromEmail") ?? SmtpUserName(d);

    private bool HasCredentials(BookingConfirmationEmailDto d) =>
        !string.IsNullOrWhiteSpace(Cfg("SmtpServerUserName") ?? d.GmailUserName)
        && !string.IsNullOrWhiteSpace(Cfg("SmtpServerPassword") ?? d.GmailAppPassword);

    private void RequireCredentials(BookingConfirmationEmailDto d)
    {
        if (!HasCredentials(d))
            throw new InvalidOperationException("No SMTP credentials are configured (BookingEmail:SmtpServerUserName / SmtpServerPassword).");
    }

    /// <summary>CC the account mailbox from BookingEmail:AccountEmail (never hardcoded), skipping addresses already on To.</summary>
    private void AddAccountCc(MailMessage message)
    {
        var existing = message.To.Select(a => a.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var cc in SplitAddresses(configuration["BookingEmail:AccountEmail"]).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!existing.Contains(cc))
                message.CC.Add(new MailAddress(cc));
    }

    private MailMessage BuildCustomerMessage(BookingConfirmationEmailDto d, BookingEmailBranding branding)
    {
        var message = new MailMessage
        {
            From = new MailAddress(FromEmail(d), string.IsNullOrWhiteSpace(d.VendorName) ? branding.BrandName : d.VendorName.Trim()),
            Subject = BookingConfirmationEmailTemplate.BuildSubject(d),
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = true,
            Body = BookingConfirmationEmailTemplate.BuildBody(d, branding)
        };

        message.To.Add(new MailAddress(d.CustomerEmail!.Trim()));
        AddAccountCc(message);

        // The invoice is generated before this runs; a missing PDF degrades to an email without attachment.
        var pdfPath = invoiceService.ResolveExistingInvoicePath(d.InvoiceFilePath);
        if (pdfPath is null)
            logger.LogWarning("Invoice PDF not found for booking {BookingId}; sending the confirmation without it.", d.BookingId);
        else
            message.Attachments.Add(new Attachment(pdfPath, MediaTypeNames.Application.Pdf) { Name = $"{SafeFileName(d.BookingNo)}.pdf" });

        return message;
    }

    private async Task SendAsync(MailMessage message, BookingConfirmationEmailDto d, CancellationToken cancellationToken)
    {
        using var client = new SmtpClient(configuration["BookingEmail:SmtpHost"] is { Length: > 0 } host ? host : "smtp.gmail.com",
            int.TryParse(configuration["BookingEmail:SmtpPort"], out var port) ? port : 587)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(SmtpUserName(d), SmtpPassword(d)),
            Timeout = (int)ApiSettings.HttpTimeout(configuration, "BookingEmail").TotalMilliseconds
        };
        await client.SendMailAsync(message, cancellationToken);
    }

    private BookingEmailBranding LoadBranding(BookingConfirmationEmailDto d)
    {
        string? Get(string key) => configuration[$"BookingEmail:{key}"] is { Length: > 0 } v ? v : null;
        var brand = Get("BrandName")
            ?? (string.IsNullOrWhiteSpace(d.VendorName) ? null : d.VendorName.Trim())
            ?? configuration["Invoice:CompanyName"]
            ?? "TaxHi";

        return new BookingEmailBranding(
            brand,
            Get("LogoUrl"),
            Get("HeaderBannerUrl"),
            Get("FooterBannerUrl"),
            Get("TermsUrl") ?? (d.VendorWebsite is { Length: > 0 } w ? w : configuration["Invoice:Website"]) ?? "",
            Get("HelplinePhone") ?? configuration["Invoice:SupportPhone"] ?? "",
            Get("HelplineEmail") ?? configuration["Invoice:SupportEmail"] ?? "");
    }

    /// <summary>
    /// BookingEmail:AccountsTeamEmails, either one string ("a@x.com" or "a@x.com;b@x.com", comma or semicolon separated)
    /// or a JSON array. Invalid addresses are ignored.
    /// </summary>
    private List<string> AccountsTeamEmails()
    {
        var section = configuration.GetSection("BookingEmail:AccountsTeamEmails");
        var raw = new List<string?> { section.Value };
        raw.AddRange(section.GetChildren().Select(c => c.Value));
        // BookingEmail:AccountEmail is the accounts mailbox that receives every cancellation (CC) to refund manually.
        raw.Add(configuration["BookingEmail:AccountEmail"]);
        return raw.SelectMany(SplitAddresses).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> SplitAddresses(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => MailAddress.TryCreate(a, out _));

    private static string SafeFileName(string bookingNo)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(bookingNo.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "booking" : cleaned;
    }

}
