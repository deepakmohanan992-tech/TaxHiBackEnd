using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Template;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// "Booking cancelled" SMS through the Chatico gateway, using its own DLT template (ChaticoSms:BookingCancellation* settings).
/// Gateway values fall back to the login ones when no BookingCancellation* value is set; the template id and message never do,
/// so nothing is sent while BookingCancellationTemplateId is empty. Failures are logged and swallowed. Secrets, the request URL
/// and the full mobile number are never logged.
/// </summary>
public sealed class BookingCancellationSmsService : IBookingCancellationSmsService
{
    private const string Section = ChaticoOtpNotifier.Section;
    private const string Prefix = "BookingCancellation";
    private const int MaxLoggedBodyLength = 300;

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BookingCancellationSmsService> _logger;

    public BookingCancellationSmsService(HttpClient client, IConfiguration configuration, ILogger<BookingCancellationSmsService> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, Section);
    }

    public async Task<bool> SendBookingCancelledAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default)
    {
        var masked = string.Empty;
        try
        {
            if (!_configuration.GetValue($"{Section}:Enabled", true) || Setting(_configuration, "TemplateId").Length == 0)
            {
                _logger.LogInformation("Cancellation SMS is off (ChaticoSms: Enabled, BookingCancellationTemplateId); booking {BookingNo} was not texted.", booking.BookingNo);
                return false;
            }
            if (new[] { "AccessToken", "Expire", "AuthSignature", "BaseUrl", "MessageTemplate", "RefundWorkingDays" }.Any(key => Setting(_configuration, key).Length == 0))
            {
                _logger.LogWarning("Cancellation SMS is not configured (ChaticoSms: BookingCancellationMessageTemplate, BookingCancellationRefundWorkingDays and the gateway credentials); booking {BookingNo} was not texted.", booking.BookingNo);
                return false;
            }
            var recipient = MobileNumberHelper.ToSmsRecipient(booking.CustomerPhone);
            masked = MobileNumberHelper.MaskMobile(recipient);
            if (recipient.Length == 0)
            {
                _logger.LogWarning("Cancellation SMS skipped for booking {BookingNo}: the customer has no mobile number.", booking.BookingNo);
                return false;
            }

            var uri = BuildRequestUri(_configuration, recipient, BuildMessage(_configuration, booking));
            using var response = await _client.GetAsync(uri, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode && !GatewayResponse.IndicatesFailure(body))
            {
                _logger.LogInformation("Chatico SMS accepted the cancellation SMS for booking {BookingNo} to {Mobile} (HTTP {StatusCode}), response {Body}.",
                    booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
                return true;
            }

            _logger.LogError("Chatico SMS rejected the cancellation SMS for booking {BookingNo} to {Mobile}: HTTP {StatusCode}, response {Body}.",
                booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
            return false;
        }
        catch (Exception ex)
        {
            // Only the type and message: HttpRequestException / timeout messages do not include the query string.
            _logger.LogError("Cancellation SMS failed for booking {BookingNo} to {Mobile}: {ErrorType}: {ErrorMessage}",
                booking.BookingNo, masked, ex.GetType().Name, Sanitize(ex.Message));
            return false;
        }
    }

    /// <summary>
    /// Fills {#GuestName}, {#BookingID}, {#TravelDate}, {#workingdays} and {#SupportMobile} in one pass, so a value that looks
    /// like a placeholder is left as typed. Every value is a single non-empty line.
    /// </summary>
    public static string BuildMessage(IConfiguration configuration, BookingConfirmationEmailDto d)
    {
        var travelDate = (MultiCityItinerary.IsMultiCity(d) ? MultiCityItinerary.TravelDates(d) : null)
            ?? d.PickupDateTime?.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        var values = new Dictionary<string, string>
        {
            ["GuestName"] = FirstOf(d.CustomerName) ?? "Customer",
            ["BookingID"] = FirstOf(d.BookingNo) ?? "Not available",
            ["TravelDate"] = FirstOf(travelDate) ?? "Not available",
            ["workingdays"] = Clean(Setting(configuration, "RefundWorkingDays")),
            // The configured number, else this booking's vendor, else the helpline.
            ["SupportMobile"] = FirstOf(
                configuration[$"{Section}:{Prefix}SupportMobile"],
                VendorBookingWhatsAppService.VendorRecipient(d),
                configuration["BookingEmail:HelplinePhone"],
                configuration["Invoice:SupportPhone"]) ?? "our support team",
        };

        return Regex.Replace(Setting(configuration, "MessageTemplate"), @"\{#(\w+)\}",
            match => values.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
    }

    /// <summary>Builds the send-sms GET URL. Every value, newlines included, is URL-encoded.</summary>
    public static Uri BuildRequestUri(IConfiguration configuration, string recipient, string message)
    {
        var query = new (string Key, string Value)[]
        {
            ("accessToken", Setting(configuration, "AccessToken")),
            ("expire", Setting(configuration, "Expire")),
            ("authSignature", Setting(configuration, "AuthSignature")),
            ("route", Setting(configuration, "Route")),
            ("smsHeader", Setting(configuration, "SmsHeader")),
            ("messageContent", message),
            ("recipients", recipient),
            ("contentType", Setting(configuration, "ContentType")),
            ("entityId", Setting(configuration, "EntityId")),
            ("templateId", Setting(configuration, "TemplateId")),
            ("removeDuplicateNumbers", Setting(configuration, "RemoveDuplicateNumbers")),
            ("flashSMS", Setting(configuration, "FlashSms")),
        };

        var baseUrl = Raw(configuration, "BaseUrl");
        var builder = new StringBuilder(baseUrl.TrimEnd('?', '&'));
        var separator = baseUrl.Contains('?') ? '&' : '?';
        foreach (var (key, value) in query)
        {
            builder.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return new Uri(builder.ToString(), UriKind.Absolute);
    }

    private static string Raw(IConfiguration configuration, string key) => (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();

    /// <summary>BookingCancellation{key} first; the template id, message and refund window never fall back to the shared value.</summary>
    private static string Setting(IConfiguration configuration, string key)
    {
        var own = Raw(configuration, Prefix + key);
        return own.Length > 0 || key is "TemplateId" or "MessageTemplate" or "RefundWorkingDays" ? own : Raw(configuration, key);
    }

    private static string? FirstOf(params string?[] values) => values.Select(Clean).FirstOrDefault(v => v.Length > 0);

    private static string Clean(string? value) => Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();

    private string Sanitize(string? text)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken"), Setting(_configuration, "AuthSignature") })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret, "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
